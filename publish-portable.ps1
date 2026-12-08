# Builds the portable release (no installer, no .NET runtime needed):
#   dist\WebDownloader-<version>-portable.zip  =  WebDownloader.exe + com.webdownloader.host.json + extension\
# This is the asset WTU installs (see wtu-addon.json). The app registers the browser-extension host per-user on start.
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
[xml]$proj = Get-Content "$root\src\WebDownloader\WebDownloader.csproj"
$version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

if (-not $SkipTests) {
    dotnet test "$root\tests\WebDownloader.Core.Tests" -c Release --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
}

$stage = "$root\publish\portable"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
dotnet publish "$root\src\WebDownloader\WebDownloader.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $stage --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }
Remove-Item "$stage\app.ico" -ErrorAction SilentlyContinue   # folded into the exe; the tray falls back to it
Copy-Item "$root\extension" "$stage\extension" -Recurse

New-Item -ItemType Directory -Force "$root\dist" | Out-Null
$zip = "$root\dist\WebDownloader-$version-portable.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path "$stage\*" -DestinationPath $zip
Get-Item $zip | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
