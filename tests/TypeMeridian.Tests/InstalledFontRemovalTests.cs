using System.IO;
using Microsoft.Win32;
using static TypeMeridian.App.InstalledFontRemoval;

namespace TypeMeridian.Tests;

internal static class InstalledFontRemovalTests
{
    public static void Run(string output)
    {
        // 路径只作注册映射的输入，所有系统操作均由内存中的安装记录模拟。
        string system = Path.GetFullPath(Path.Combine(output, "系统安装"));
        string user = Path.GetFullPath(Path.Combine(output, "个人安装"));
        string path = Path.Combine(system, "字体.ttc");
        string other = Path.Combine(user, "字体.ttc");
        var fileName = new Registration("常规与粗体 (TrueType)", "字体.TTC", RegistryValueKind.String);
        var absolute = new Registration("别名", path, RegistryValueKind.ExpandString);
        var unrelated = new Registration("其他来源", other, RegistryValueKind.String);

        foreach (bool machine in new[] { true, false })
        {
            var target = machine ? path : other;
            var keep = machine ? unrelated : absolute;
            var fonts = new Installation(fileName, machine ? absolute : unrelated, keep);
            Remove(target, system, user, fonts);
            Check(fonts.System == machine && fonts.Entries.SequenceEqual([keep]), "卸载误删了其他目录的同名注册项");
            Check(fonts.Deleted == target && fonts.Loads == 0 && fonts.Notifications == 1, "字体集合未完整卸载");
        }

        void Refused(string target, Installation fonts, string reason)
        {
            var before = fonts.Entries.ToArray();
            int loads = fonts.Loads;
            try { Remove(target, system, user, fonts); }
            catch (IOException error)
            {
                Check(error.Message.Contains(reason), $"卸载失败原因不正确 · {error.Message}");
                Check(fonts.Deleted == null && fonts.Loads == loads && fonts.Entries.ToHashSet().SetEquals(before),
                    "卸载失败后文件、字体注册或加载状态未还原");
                return;
            }
            throw new InvalidOperationException($"意外允许卸载 · {reason}");
        }

        Refused(Path.Combine(output, "普通目录", "字体.ttc"), new Installation(fileName), "只能卸载");
        Refused(path, new Installation(fileName) { IsProtected = true }, "保护");
        Refused(path, new Installation(unrelated), "未找到");
        Refused(Path.Combine(user, "子目录", "字体.ttc"), new Installation(fileName), "未找到");
        Refused(path, new Installation(absolute) { Loads = 0 }, "未能卸载");
        Refused(path, new Installation(absolute, fileName) { Denied = fileName.Name }, "权限不足");
        var locked = new Installation(absolute, fileName) { Locked = true };
        Refused(path, locked, "正在使用");
        Check(locked.Notifications == 1, "恢复加载状态后未通知字体变化");
    }

    private sealed class Installation(params Registration[] entries) : IInstallation
    {
        public List<Registration> Entries { get; } = [.. entries];
        public bool? System { get; private set; }
        public int Loads { get; set; } = 3;
        public int Notifications { get; private set; }
        public string? Deleted { get; private set; }
        public string? Denied { get; init; }
        public bool IsProtected { get; init; }
        public bool Locked { get; init; }

        public bool Protected(string path) => IsProtected;
        public IEnumerable<Registration> Open(bool system, string path)
        {
            System = system;
            return Entries;
        }
        public void Unregister(string name)
        {
            if (name == Denied) throw new UnauthorizedAccessException();
            Entries.RemoveAll(e => e.Name == name);
        }
        public void Restore(Registration entry) => Entries.Add(entry);
        public bool Unload(string path)
        {
            if (Loads == 0) return false;
            Loads--;
            return true;
        }
        public bool Reload(string path) { Loads++; return true; }
        public void Delete(string path)
        {
            if (Locked) throw new IOException("共享冲突", unchecked((int)0x80070020));
            Deleted = path;
        }
        public void Notify() => Notifications++;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
