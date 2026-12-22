using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TypeMeridian.App;

// 更新进程从解压目录运行，原路径的 EXE 和 DLL 可在旧进程退出后替换。
internal sealed class UpdateInstaller(string root)
{
    internal const string ApplyArgument = "--apply-update";
    internal const string RestartArgument = "--after-update";
    private const string App = "TypeMeridian.App.exe";
    internal string Work => Path.Combine(root, "UserData", "tmp", "update");
    private string Marker => Path.Combine(Work, "TypeMeridian.update");
    internal string Stage => Path.Combine(Work, "next");
    internal string Download => Path.Combine(Work, "release.zip");
    private string Backup => Path.Combine(Work, "previous");
    internal bool RecoveryPending => File.Exists(Marker) && Directory.Exists(Backup);

    internal void Prepare()
    {
        if (RecoveryPending) throw new IOException($"上次更新未完成。请先运行 {Path.Combine(Stage, App)} 恢复。");
        if (!File.Exists(Path.Combine(root, "TypeMeridian.files")))
            throw new IOException("当前目录缺少程序清单，请使用完整便携版。");
        Clean();
        if (Directory.Exists(Work))
            throw new IOException($"更新目录已被占用，请检查 {Work}");
        Directory.CreateDirectory(Stage);
        File.WriteAllText(Marker, "");
    }

    internal void Clean()
    {
        // 用户可以自选索引位置。同名目录不等于更新缓存，只移除本次更新创建的内容。
        if (!File.Exists(Marker) || RecoveryPending) return;
        try
        {
            File.Delete(Download);
            if (Directory.Exists(Stage)) Directory.Delete(Stage, true);
            var completed = Path.Combine(Work, "completed");
            if (Directory.Exists(completed)) Directory.Delete(completed, true);
            File.Delete(Marker);
            Directory.Delete(Work);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Process Launch(string directory, string mode, string message = "")
    {
        var start = new ProcessStartInfo(Path.Combine(directory, App))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardInput = true,
            // 更新时由原窗口报告失败，后台宿主不能停在运行时下载提示上。
            Environment = { ["DOTNET_DISABLE_GUI_ERRORS"] = "1" },
            ArgumentList = { mode, Environment.ProcessId.ToString(), message }
        };
        return Process.Start(start) ?? throw new IOException("无法启动墨衡。");
    }

    // 两端都准备好后才允许退出。用户缺少新版所需运行时等情况不会触发替换。
    internal async Task HandOffAsync()
    {
        using var worker = Launch(Stage, ApplyArgument);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var reply = new byte[1];
        if (await worker.StandardOutput.BaseStream.ReadAsync(reply).AsTask().WaitAsync(timeout.Token) != 1 || reply[0] != 1)
            throw new IOException("更新进程未就绪，请检查运行环境。");
        worker.StandardInput.BaseStream.WriteByte(1);
        worker.StandardInput.BaseStream.Flush();
    }

    private static void Ready()
    {
        using var output = Console.OpenStandardOutput();
        output.WriteByte(1);
        output.Flush();
    }

    internal static bool RunStaged(string[] args)
    {
        var stage = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var root = stage.Parent?.Parent?.Parent?.Parent;
        var update = root == null ? null : new UpdateInstaller(root.FullName);
        if (update == null || !Sources.Same(stage.FullName, update.Stage) || !File.Exists(update.Marker))
            return args is [ApplyArgument, ..];

        if (args is [ApplyArgument, var id, _] && int.TryParse(id, out int pid))
        {
            using var parent = Process.GetProcessById(pid);
            // 索引和找字在显窗后才加载原生库。交接前按暂存目录的绝对路径试载，
            // 避免 PATH 中其他程序的同名 DLL 掩盖缺件。失败时关闭管道，旧版仍可用。
            foreach (string name in new[] { "e_sqlite3.dll", "freetype.dll", "libHarfBuzzSharp.dll" })
            {
                if (!NativeLibrary.TryLoad(Path.Combine(stage.FullName, name), out var handle)) return true;
                NativeLibrary.Free(handle);
            }
            Ready();
            if (Console.OpenStandardInput().ReadByte() != 1 || !parent.WaitForExit(30000)) return true;
            update.Install();
        }
        else if (update.RecoveryPending)
        {
            // 复制过程中意外断电时，仍可直接双击 next 下的完整程序恢复旧版。
            PortablePackage.Rollback(root!.FullName, update.Stage, update.Backup);
            update.Restart("已恢复上次更新前的版本。");
        }
        return true;
    }

    private void Install()
    {
        try { PortablePackage.Apply(root, Stage, Backup); }
        catch (Exception ex) when (!RecoveryPending && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Restart("更新失败，已保留原版本。\n" + ex.Message);
            return;
        }

        try { Restart(""); }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            PortablePackage.Rollback(root, Stage, Backup);
            Restart("新版启动失败，已回滚。\n" + ex.Message);
        }
    }

    private void Restart(string message)
    {
        using var app = Launch(root, RestartArgument, message);
        // 创建进程不等于启动成功。只有新主窗口已打开，才能放弃旧文件。
        var reply = new byte[1];
        try
        {
            var opened = app.StandardOutput.BaseStream.ReadAsync(reply).AsTask();
            if (opened.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult() == 1 && reply[0] == 1) return;
        }
        catch (TimeoutException) { }
        if (!app.WaitForExit(10000)) throw new InvalidOperationException("新版未响应，请关闭后恢复。");
        throw new IOException("程序在主窗口打开前退出。");
    }

    internal async Task FinishAsync(int workerId)
    {
        using var worker = Process.GetProcessById(workerId);
        Ready();
        if (RecoveryPending) Directory.Move(Backup, Path.Combine(Work, "completed"));
        await worker.WaitForExitAsync();
        // Windows 报告进程已退出时，暂存目录里的 EXE 和程序集仍可能短暂被占用。
        for (int attempt = 0; attempt < 5 && File.Exists(Marker); attempt++)
        {
            if (attempt > 0) await Task.Delay(50 << attempt);
            await Task.Run(Clean);
        }
    }
}
