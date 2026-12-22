using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class PortableUpdateTests
{
    private const string Manifest = "TypeMeridian.files";

    internal static void Run(string output, string oldPublish, string newZip)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "便携更新")).FullName;
        var app = Path.Combine(root, "墨衡 便携版");
        var stage = Path.Combine(root, "新版");
        var backup = Path.Combine(root, "备份");
        var current = Version.Parse(FileVersionInfo.GetVersionInfo(Path.Combine(oldPublish, "TypeMeridian.App.exe")).ProductVersion!);
        var next = PortablePackage.Extract(newZip, stage, current, default);
        Check(next > current, "测试包版本须高于旧版");
        CheckRuntimeFiles(stage);
        CheckDamagedEntries(root, stage, current);
        CheckInvalidPackages(root, newZip, current, next);

        // 让两版各有一个独有文件，验证升级和回滚都会清除已淘汰的文件。
        const string added = "Licenses/ThirdParty.txt";
        var paths = File.ReadLines(Path.Combine(oldPublish, Manifest))
            .Where(path => path.Replace('\\', '/') != added).ToArray();
        foreach (var path in paths)
        {
            string target = Path.Combine(app, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(oldPublish, path), target);
        }
        File.WriteAllText(Path.Combine(app, "Retired.dll"), "旧组件");
        File.WriteAllLines(Path.Combine(app, Manifest), paths.Append("Retired.dll"));
        var previous = Snapshot(app);
        var updated = Snapshot(stage);
        var data = SeedData(root, app);

        void Verify(Dictionary<string, byte[]> expected)
        {
            foreach (var (name, bytes) in expected)
                Check(File.ReadAllBytes(Path.Combine(app, name)).AsSpan().SequenceEqual(bytes), $"程序文件不符 {name}");
            foreach (var (name, bytes) in data)
                Check(File.ReadAllBytes(name).AsSpan().SequenceEqual(bytes), $"更新改动了用户文件 {name}");
            foreach (var name in previous.Keys.Concat(updated.Keys).Except(expected.Keys))
                Check(!File.Exists(Path.Combine(app, name)), $"遗留不属于该版本的文件 {name}");
        }

        string conflict = Path.Combine(app, added);
        File.WriteAllText(conflict, "用户自存文件");
        Reject(() => PortablePackage.Apply(app, stage, backup), "新增文件与用户文件重名");
        Check(File.ReadAllText(conflict) == "用户自存文件", "更新覆盖了同名用户文件");
        File.Delete(conflict);

        // 独占旧文件可打断备份。独占新版清单末项则会在前面的文件已复制后触发失败。
        string last = File.ReadLines(Path.Combine(stage, Manifest)).Last();
        foreach (var busy in new[] { Path.Combine(app, "Retired.dll"), Path.Combine(stage, last) })
        {
            using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
                Reject(() => PortablePackage.Apply(app, stage, backup), "文件占用");
            Verify(previous);
            Check(!Directory.Exists(backup), "已回滚仍残留备份目录");
            Console.WriteLine($"占用 {Path.GetRelativePath(root, busy)} 后回滚通过，{previous.Count} 个旧版文件逐字节一致");
        }

        PortablePackage.Apply(app, stage, backup);
        Verify(updated);
        Console.WriteLine($"升级 {current} → {next}，{updated.Count} 个程序文件匹配，设置、收藏、内外索引及附加文件保持原样");
        PortablePackage.Rollback(app, stage, backup);
        Verify(previous);
        Check(!Directory.Exists(backup), "启动失败回滚后仍残留备份目录");
        Console.WriteLine($"模拟新版启动失败，已还原 {current} 及全部 {data.Count} 个用户文件");
    }

    private static void CheckRuntimeFiles(string folder)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "TypeMeridian.App.runtimeconfig.json")));
        var frameworks = config.RootElement.GetProperty("runtimeOptions").GetProperty("frameworks");
        Check(frameworks.EnumerateArray().Any(f => f.GetProperty("name").GetString() == "Microsoft.WindowsDesktop.App"
            && Version.Parse(f.GetProperty("version").GetString()!).Major == 10),
            "启动器应声明 .NET 10 桌面运行时依赖");
        foreach (string file in new[] { "coreclr.dll", "hostfxr.dll", "VCRUNTIME140.dll" })
            Check(!File.Exists(Path.Combine(folder, file)), $"便携版不应捆绑运行时文件 {file}");
    }

    private static Dictionary<string, byte[]> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(folder, path), File.ReadAllBytes);

    private static Dictionary<string, byte[]> SeedData(string root, string app)
    {
        string data = Directory.CreateDirectory(Path.Combine(app, "UserData")).FullName;
        string external = Directory.CreateDirectory(Path.Combine(root, "外置索引")).FullName;
        string fonts = Directory.CreateDirectory(Path.Combine(app, "自选字体")).FullName;
        string font = Path.Combine(fonts, "测试.ttf");
        var settings = new UserSettings { IndexDirectory = external, Roots = [fonts], Stars = [font + "#0"], Dark = true };
        settings.Styles["测试"] = font + "#0";
        settings.Save(data);
        string[] files = [font, Path.Combine(data, "catalog.sqlite"), settings.IndexPath(data),
            Path.Combine(app, "自存说明.txt"), Path.Combine(app, "Licenses", "其他许可.txt")];
        // 不解析或启用字体。索引和字体只需互不相同的内容即可发现覆盖或丢失。
        foreach (var path in files) File.WriteAllText(path, path);
        return files.Append(Path.Combine(data, "settings.json")).ToDictionary(path => path, File.ReadAllBytes);
    }

    private static void CheckDamagedEntries(string root, string stage, Version current)
    {
        // 用存储模式直接改动条目正文，保持 ZIP 结构、文件长度和应用版本有效。
        string zip = Path.Combine(root, "正文损坏.zip");
        ZipFile.CreateFromDirectory(stage, zip, CompressionLevel.NoCompression, false);
        byte[] package = File.ReadAllBytes(zip);
        foreach (var name in new[] { "e_sqlite3.dll", Manifest })
        {
            var bytes = File.ReadAllBytes(Path.Combine(stage, name));
            int offset = package.AsSpan().IndexOf(bytes);
            Check(offset >= 0, $"未找到未压缩的条目 {name}");
            // 清单只改变路径中的大小写，仍可匹配 Windows 文件名。
            int position = offset + (name == Manifest ? bytes.AsSpan().IndexOf("TypeMeridian"u8) : bytes.Length / 2);
            package[position] ^= 0x20;
            File.WriteAllBytes(zip, package);
            package[position] ^= 0x20;
            try { PortablePackage.Extract(zip, Path.Combine(root, "损坏-" + name), current, default); }
            catch (InvalidDataException ex) when (ex.Message.Contains(name)) { continue; }
            throw new InvalidOperationException($"未识别损坏的条目 {name}");
        }
        Console.WriteLine("已拒绝等长损坏的程序组件和文件清单");
    }

    private static void CheckInvalidPackages(string root, string zip, Version current, Version next)
    {
        string broken = Path.Combine(root, "残缺.zip");
        File.WriteAllBytes(broken, [0x50, 0x4B]);
        Reject(() => PortablePackage.Extract(broken, Path.Combine(root, "损坏"), current, default), "损坏包");
        Reject(() => PortablePackage.Extract(zip, Path.Combine(root, "同版"), next, default), "同版本");

        foreach (string name in new[] { "../越界.dll", "UserData/settings.json" })
        {
            File.Copy(zip, broken, true);
            using (var archive = ZipFile.Open(broken, ZipArchiveMode.Update))
            {
                archive.CreateEntry(name);
                using var list = archive.GetEntry(Manifest)!.Open();
                list.Seek(0, SeekOrigin.End);
                using var writer = new StreamWriter(list);
                writer.WriteLine(name);
            }
            string target = Path.Combine(root, Path.GetFileNameWithoutExtension(name));
            Reject(() => PortablePackage.Extract(broken, target, current, default), name);
            Check(!File.Exists(Path.Combine(target, name)), $"违规文件已解压 {name}");
        }
        Console.WriteLine("损坏包、同版本、目录越界、覆盖 UserData 均已拒绝");
    }

    private static void Reject(Action action, string scenario)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        throw new InvalidOperationException($"应阻止更新的情况未被拒绝 {scenario}");
    }
}
