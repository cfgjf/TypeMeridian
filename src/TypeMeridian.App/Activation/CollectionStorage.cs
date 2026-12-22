using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TypeMeridian.App;

// 只对墨衡已写完的临时集合做透明压缩。GDI 和设计软件仍按标准 TTC 读取。
internal static class CollectionStorage
{
    private const uint FileProvider = 2;
    private const uint Xpress16K = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct CompressionInfo
    {
        public uint Algorithm;
        public uint Flags;
    }

    [DllImport("wofutil.dll", ExactSpelling = true)]
    private static extern int WofSetFileDataLocation(SafeFileHandle file, uint provider, in CompressionInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    internal static long Prepare(string path, long length, bool compress)
    {
        if (compress && length >= 1024 * 1024)
        {
            try
            {
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                var info = new CompressionInfo { Algorithm = Xpress16K };
                // 文件系统不支持或压缩无收益时，Windows 保留普通文件，照常交给 GDI。
                WofSetFileDataLocation(file, FileProvider, info, (uint)Marshal.SizeOf<CompressionInfo>());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
                                            or EntryPointNotFoundException)
            {
                return length;
            }
        }
        uint low = GetCompressedFileSizeW(path, out uint high);
        return low == uint.MaxValue ? length : ((long)high << 32) | low;
    }
}
