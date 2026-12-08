# Builds WebDownloader and its installer.
#   .\build.ps1              test, publish, build installer -> dist\WebDownloader-Setup-<version>.exe
#   .\build.ps1 -SkipTests
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
[xml]$proj = Get-Content "$root\src\WebDownloader\WebDownloader.csproj"
$version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

if (-not $SkipTests) {
    dotnet test "$root\tests\WebDownloader.Core.Tests" -c Release --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
}

$publish = "$root\publish"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish "$root\src\WebDownloader\WebDownloader.csproj" -c Release -r win-x64 --self-contained false `
    -p:PublishReadyToRun=true -p:DebugType=none -o $publish --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup' }

& $iscc "/DAppVersion=$version" "$root\installer\WebDownloader.iss"
if ($LASTEXITCODE) { throw 'Installer build failed' }
Get-ChildItem "$root\dist\*.exe" | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } }
