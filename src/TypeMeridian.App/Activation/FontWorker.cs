using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace TypeMeridian.App;

// 只为一批操作启动同一个应用的无窗口工作进程。路径和结果经匿名管道传递，不写任务清单。
internal static class FontWorker
{
    private const string Load = "--load-session-fonts";
    private const string Unload = "--unload-session-fonts";

    internal static bool IsWorker(string[] args) => args is [Load or Unload];

    internal static void Serve(string[] args)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return;
        bool enable = args[0] == Load;
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        try
        {
            using var markers = new SessionState(Environment.CurrentDirectory).OpenMarkers();
            output.Write(true);
            output.Flush();
            while (true)
            {
                string path = input.ReadString();
                if (path.Length == 0) return;
                bool ok = Path.IsPathFullyQualified(path) && markers?.Change(path, enable) == true;
                output.Write(ok);
                output.Flush();
            }
        }
        catch (IOException) { /* 主进程已关闭管道。 */ }
    }

    internal static Process? Start(bool enable, string? folder = null) => Start(enable ? Load : Unload, folder);

    internal static Process? Start(string command, string? folder)
    {
        var assembly = typeof(FontWorker).Assembly.Location;
        string exe = Path.ChangeExtension(assembly, ".exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            Environment = { ["DOTNET_DISABLE_GUI_ERRORS"] = "1" },
        };
        if (!File.Exists(exe) && Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.FileName = Environment.ProcessPath!;
            start.ArgumentList.Add(assembly);
        }
        if (folder != null) start.WorkingDirectory = folder;
        start.ArgumentList.Add(command);
        try { return Process.Start(start); }
        catch (Win32Exception) { return null; }
    }

    internal static void Apply(string[] paths, bool enable, Action<string, bool> report, CancellationToken token,
        string folder, SessionState.Markers? markers, Func<string, bool, bool> local)
    {
        // 本机连续注册会在 DirectWrite 等待，单进程内增加线程不能消除等待。
        // 两端完成一份才领下一份，不固定平分，避免较慢的一端拖住半批文件。
        int next = -1;
        var sync = new object();
        void Complete(string path, bool ok)
        {
            lock (sync) report(path, ok);
        }

        using var process = Start(enable, folder);
        Task remote = process == null ? Task.CompletedTask : Task.Run(() =>
        {
            string? inFlight = null;
            try
            {
                using var input = new BinaryReader(process.StandardOutput.BaseStream);
                using var output = new BinaryWriter(process.StandardInput.BaseStream);
                if (!input.ReadBoolean()) return;
                while (!token.IsCancellationRequested)
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= paths.Length) break;
                    inFlight = paths[i];
                    output.Write(inFlight);
                    output.Flush();
                    bool ok = input.ReadBoolean();
                    Complete(inFlight, ok);
                    inFlight = null;
                }
                output.Write("");
                output.Flush();
            }
            catch (IOException)
            {
                // 回执丢失时以已写回的状态为准，再次调用 GDI 会改变引用次数。
                if (inFlight != null) Complete(inFlight, markers?.Matches(inFlight, enable) == true);
            }
        });

        while (!token.IsCancellationRequested)
        {
            int i = Interlocked.Increment(ref next);
            if (i >= paths.Length) break;
            var ok = local(paths[i], enable);
            Complete(paths[i], ok);
        }
        // 两端都提交已完成项后，调用方才能广播、回滚取消操作或释放整个会话。
        remote.GetAwaiter().GetResult();
        process?.WaitForExit();
    }
}
