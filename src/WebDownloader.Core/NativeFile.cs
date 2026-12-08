using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WebDownloader.Core;

/// <summary>
/// NTFS zero-fills everything between the current end of valid data and a write offset. With several
/// connections writing far into a large file that means multi-GB synchronous stalls, so the part file
/// is marked sparse while downloading and un-sparsed once it is complete.
/// </summary>
internal static class NativeFile
{
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileSetSparseBuffer
    {
        [MarshalAs(UnmanagedType.U1)] public bool SetSparse;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint ioControlCode,
        ref FileSetSparseBuffer inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);

    public static bool TrySetSparse(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var buf = new FileSetSparseBuffer { SetSparse = sparse };
            return DeviceIoControl(handle, FSCTL_SET_SPARSE, ref buf, Marshal.SizeOf<FileSetSparseBuffer>(),
                IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            return false; // FAT32/exFAT/network shares: just run without it.
        }
    }
}
