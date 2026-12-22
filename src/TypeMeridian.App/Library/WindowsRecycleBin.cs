using System.IO;
using System.Runtime.InteropServices;

namespace TypeMeridian.App;

internal static class WindowsRecycleBin
{
    private static readonly Guid Transfer = new("D5E346A1-F753-4932-B403-4574800E2498");
    private static readonly Guid Bin = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");

    // 直接请求 Windows 回收一个文件。目标卷不支持回收时报告失败，不能转为普通删除。
    public static void Move(string path)
    {
        if (Sources.Installed(path)) throw new IOException("已安装字体需要单独卸载。");
        var itemId = typeof(IShellItem).GUID;
        var transferId = typeof(ITransferSource).GUID;
        SHCreateItemFromParsingName(path, 0, itemId, out var file);
        file.GetParent(out var folder);
        folder.BindToHandler(0, Transfer, transferId, out var source);
        SHGetKnownFolderItem(Bin, 0, 0, itemId, out var bin);
        source.RecycleItem(file, bin, 0, out var recycled);
        if (recycled == null)
            throw new IOException("Windows 未确认文件已移入回收站，请检查文件所在目录。");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, in Guid iid, out IShellItem item);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetKnownFolderItem(in Guid id, uint flags, nint token, in Guid iid, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out ITransferSource source);
        void GetParent(out IShellItem folder);
    }

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        // IUnknown 之后按 Windows SDK 的槽位顺序声明到 RecycleItem。
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetProperties(nint properties);
        void OpenItem(IShellItem source, uint flags, in Guid iid, out nint item);
        void MoveItem(IShellItem source, IShellItem target, [MarshalAs(UnmanagedType.LPWStr)] string name,
            uint flags, out IShellItem moved);
        void RecycleItem(IShellItem source, IShellItem bin, uint flags, out IShellItem recycled);
    }
}
