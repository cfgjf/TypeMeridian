using System.Diagnostics;
using System.IO;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class UpdateProcessTests
{
    private const string App = "TypeMeridian.App.exe";
    private const string Start = "--test-handoff";

    // 两份便携副本都用测试宿主作为入口。工作进程照常替换文件，主进程只模拟窗口就绪信号。
    internal static bool TryRun(string[] args, out int result)
    {
        result = 0;
        if (Path.GetFileName(Environment.ProcessPath) != App) return false;
        string dir = AppContext.BaseDirectory;
        try
        {
            var installer = new UpdateInstaller(dir);
            switch (args)
            {
                case [Start]:
                    installer.HandOffAsync().GetAwaiter().GetResult();
                    break;
                case []:
                case [UpdateInstaller.ApplyArgument, ..]:
                    Check(UpdateInstaller.RunStaged(args), "未执行替换进程");
                    break;
                case [UpdateInstaller.RestartArgument, var pid, var message]:
                    string version = AppVersion(dir).ToString();
                    if (message.Length == 0 && File.Exists(Path.Combine(dir, "模拟启动失败")))
                    {
                        File.WriteAllText(Path.Combine(dir, "提前退出"), version);
                        result = 1;
                        break;
                    }
                    installer.FinishAsync(int.Parse(pid)).GetAwaiter().GetResult();
                    string report = Path.Combine(dir, "更新结果");
                    File.WriteAllText(report + ".tmp", version + "\n" + message);
                    File.Move(report + ".tmp", report);
                    break;
                default:
                    throw new InvalidOperationException("未知的更新进程参数");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            result = 1;
        }
        return true;
    }

    internal static async Task RunAsync(string output, string oldPublish, string newZip)
    {
        foreach (string scenario in new[] { "跨进程升级", "跨进程回滚", "中断恢复" })
        {
            bool fail = scenario == "跨进程回滚";
            bool recover = scenario == "中断恢复";
            string root = Path.Combine(output, scenario);
            const string manifest = "TypeMeridian.files";
            foreach (var name in File.ReadLines(Path.Combine(oldPublish, manifest)).Append(manifest))
            {
                if (name == App) continue;
                var target = Path.Combine(root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(oldPublish, name), target);
            }
            var installer = new UpdateInstaller(root);
            installer.Prepare();
            var old = AppVersion(root);
            var next = PortablePackage.Extract(newZip, installer.Stage, old, default);
            foreach (var dir in new[] { root, installer.Stage })
            {
                // apphost 内嵌的入口是 TypeMeridian.Tests.dll。替换前、替换后和回滚时都不会启动 WPF。
                File.Copy(Path.Combine(AppContext.BaseDirectory, "TypeMeridian.Tests.exe"), Path.Combine(dir, App), true);
                foreach (var file in new[] { "TypeMeridian.Tests.dll", "TypeMeridian.Tests.deps.json", "TypeMeridian.Tests.runtimeconfig.json" })
                    File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(dir, file));
            }

            string settings = Path.Combine(root, "UserData", "settings.json");
            const string sample = """{"Dark":true,"Stars":["测试#0"]}""";
            File.WriteAllText(settings, sample);
            if (!fail && !recover)
            {
                foreach (string name in new[] { "e_sqlite3.dll", "freetype.dll", "libHarfBuzzSharp.dll" })
                {
                    string component = Path.Combine(installer.Stage, name);
                    File.Move(component, component + ".missing");
                    using var worker = Process.Start(new ProcessStartInfo(Path.Combine(installer.Stage, App))
                    {
                        WorkingDirectory = installer.Stage, UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true,
                        ArgumentList = { UpdateInstaller.ApplyArgument, Environment.ProcessId.ToString(), "" }
                    })!;
                    // 不回传接管许可，即使测试失败也不应替换文件。
                    worker.StandardInput.Close();
                    await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    Check(worker.ExitCode == 0 && worker.StandardOutput.BaseStream.ReadByte() == -1 &&
                        !installer.RecoveryPending && AppVersion(root) == old && File.ReadAllText(settings) == sample,
                        $"缺少 {name} 时不能向旧版报告就绪");
                    File.Move(component + ".missing", component);
                }
                Console.WriteLine("新版缺少 SQLite、FreeType 或 HarfBuzz 时保留旧版和用户数据");
            }
            if (fail) File.WriteAllText(Path.Combine(root, "模拟启动失败"), "");
            if (recover)
            {
                // 模拟文件替换尚未完成的磁盘状态，主入口缺失时要能从暂存目录恢复。
                PortablePackage.Apply(root, installer.Stage, Path.Combine(installer.Work, "previous"));
                File.Delete(Path.Combine(root, App));
                installer.Clean();
                Check(installer.RecoveryPending, "不能提前清理未完成的备份");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string entry = recover ? installer.Stage : root;
            using var parent = Process.Start(new ProcessStartInfo(Path.Combine(entry, App), recover ? "" : Start)
            {
                WorkingDirectory = entry, UseShellExecute = false, CreateNoWindow = true
            })!;
            await parent.WaitForExitAsync(timeout.Token);
            Check(parent.ExitCode == 0, "旧版未完成更新交接");
            string report = Path.Combine(root, "更新结果");
            while (!File.Exists(report)) await Task.Delay(50, timeout.Token);
            var fields = File.ReadAllText(report).Split('\n', 2);
            Version expected = fail || recover ? old : next;
            Check(fields[0] == expected.ToString() && AppVersion(root) == expected && (fields[1].Length > 0) == (fail || recover),
                $"重启版本或返回提示有误 {string.Join(" ", fields)}");
            if (fail) Check(File.ReadAllText(Path.Combine(root, "提前退出")) == next.ToString(), "未触发新版提前退出");
            Check(File.ReadAllText(settings) == sample && !Directory.Exists(Path.GetDirectoryName(installer.Stage)),
                "重启后用户设置变动或更新目录仍有残留");
            Console.WriteLine($"{scenario} {old} → {next}，最终 {expected}，设置保留、临时目录已清理");
        }
    }

    private static Version AppVersion(string directory) =>
        Version.Parse(FileVersionInfo.GetVersionInfo(Path.Combine(directory, "TypeMeridian.App.dll")).ProductVersion!);
}
