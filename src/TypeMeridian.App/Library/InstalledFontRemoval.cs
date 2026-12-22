using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace TypeMeridian.App;

internal static class InstalledFontRemoval
{
    internal sealed record Registration(string Name, string Value, RegistryValueKind Kind);

    internal interface IInstallation
    {
        bool Protected(string path);
        IEnumerable<Registration> Open(bool system, string path);
        void Unregister(string name);
        void Restore(Registration entry);
        bool Unload(string path);
        bool Reload(string path);
        void Delete(string path);
        void Notify();
    }

    public static void Uninstall(string fullPath)
    {
        using var windows = new WindowsInstallation();
        Remove(fullPath, Sources.SystemPath, Sources.UserPath, windows);
    }

    internal static void Remove(string fullPath, string systemFolder, string userFolder, IInstallation installation)
    {
        var removed = new List<Registration>();
        int unloaded = 0;
        try
        {
            fullPath = Path.GetFullPath(fullPath);
            bool system = Sources.Contains(systemFolder, fullPath);
            if (!system && !Sources.Contains(userFolder, fullPath))
                throw new IOException("只能卸载 Windows 系统或个人安装目录中的字体。");
            if (system && installation.Protected(fullPath))
                throw new IOException("此字体受 Windows 保护，不能卸载。");

            // 先以可写方式打开对应安装范围的注册表。按值指向的文件匹配，集合可能对应多个名称。
            string folder = system ? systemFolder : userFolder;
            var entries = installation.Open(system, fullPath).Where(e => Matches(e, folder, fullPath)).ToArray();
            if (entries.Length == 0)
                throw new IOException("未找到指向此文件的字体注册项，请刷新字库后核对。");

            // GDI 按资源加载次数计数。回滚时按卸载成功的次数重载，与集合中的字面数无关。
            while (installation.Unload(fullPath)) unloaded++;
            if (unloaded == 0)
                throw new IOException("Windows 未能卸载该字体，请关闭使用它的应用后重试。");
            foreach (var entry in entries)
            {
                installation.Unregister(entry.Name);
                removed.Add(entry);
            }
            installation.Delete(fullPath);
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            bool restored = true;
            foreach (var entry in removed)
            {
                try { installation.Restore(entry); }
                catch (Exception failure) when (IsFailure(failure)) { restored = false; }
            }
            for (int i = 0; i < unloaded; i++)
                restored &= installation.Reload(fullPath);

            string reason = ex switch
            {
                UnauthorizedAccessException or SecurityException => "权限不足，无法卸载字体。",
                FileNotFoundException or DirectoryNotFoundException => "找不到字体文件，请刷新字库。",
                IOException when (ex.HResult & 0xffff) is 32 or 33 => "字体文件正在使用，请关闭占用它的应用后重试。",
                _ => $"卸载失败。{ex.Message}"
            };
            if (!restored) reason += "注册或加载状态未完全恢复，请在 Windows 字体设置中核对。";
            throw new IOException(reason, ex);
        }
        finally
        {
            if (unloaded > 0) installation.Notify();
        }
    }

    private static bool IsFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or SecurityException or ArgumentException or NotSupportedException;

    private static bool Matches(Registration entry, string folder, string fullPath)
    {
        string target = entry.Kind == RegistryValueKind.ExpandString
            ? Environment.ExpandEnvironmentVariables(entry.Value) : entry.Value;
        // 裸文件名只指向当前安装目录的直属文件，不能匹配另一个目录下的同名文件。
        if (Path.GetFileName(target) == target)
            return Sources.Same(Path.Combine(folder, target), fullPath);
        return Path.IsPathFullyQualified(target) && Sources.Same(Path.GetFullPath(target), fullPath);
    }

    private sealed class WindowsInstallation : IInstallation, IDisposable
    {
        private const string FontKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";
        private RegistryKey? key;

        [DllImport("sfc.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool SfcIsFileProtected(nint reserved, string fileName);

        public bool Protected(string path) => SfcIsFileProtected(0, path);

        public IEnumerable<Registration> Open(bool system, string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException();
            var hive = system ? Registry.LocalMachine : Registry.CurrentUser;
            key = hive.OpenSubKey(FontKey, writable: true) ?? throw new IOException("无法打开 Windows 字体注册表。");
            foreach (string name in key.GetValueNames())
            {
                // 备份未经展开的原值和类型，恢复时保留环境变量。
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value)
                    yield return new Registration(name, value, key.GetValueKind(name));
            }
        }

        public void Unregister(string name) => key!.DeleteValue(name);
        public void Restore(Registration entry) => key!.SetValue(entry.Name, entry.Value, entry.Kind);
        public bool Unload(string path) => SessionFonts.RemoveFontResourceW(path);
        public bool Reload(string path) => SessionFonts.AddFontResourceW(path) > 0;
        public void Delete(string path) => File.Delete(path);
        public void Notify() => SessionFonts.Broadcast();
        public void Dispose() => key?.Dispose();
    }
}
