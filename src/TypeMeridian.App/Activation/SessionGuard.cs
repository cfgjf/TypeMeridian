using System.Diagnostics;
using System.IO;

namespace TypeMeridian.App;

// 只在有临时字体时运行。由守护进程执行原文件加载，主窗口被关闭时仍能完成在途调用。
internal sealed class SessionGuard(string folder)
{
    internal const string Argument = "--guard-session-fonts";
    private const string Gate = @"Local\TypeMeridian.FontCleanup";
    private Process? process;
    private BinaryWriter? output;
    private const byte FinishSession = 1, EndBatch = 2, Enable = 3, Disable = 4;

    internal bool Running => process is { HasExited: false };

    internal static Mutex Enter()
    {
        var gate = new Mutex(false, Gate);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(30)))
            {
                gate.Dispose();
                throw new IOException("上次的字体清理仍在进行，请稍后重试");
            }
        }
        catch (AbandonedMutexException) { /* 上一守护进程也被结束，当前进程接管。 */ }
        return gate;
    }

    internal void Start()
    {
        if (Running) return;
        process?.Dispose();
        process = FontWorker.Start(Argument, folder);
        if (process == null) return;
        try
        {
            if (process.StandardOutput.BaseStream.ReadByte() == 1)
            {
                output = new BinaryWriter(process.StandardInput.BaseStream);
                return;
            }
        }
        catch (IOException) { }
        process.Dispose();
        process = null;
    }

    internal bool? Change(string path, bool enable)
    {
        try
        {
            output!.Write(enable ? Enable : Disable);
            output.Write(path);
            output.Flush();
            return process!.StandardOutput.BaseStream.ReadByte() switch { 1 => true, 0 => false, _ => null };
        }
        catch (IOException) { return null; }
    }

    internal void EndChanges()
    {
        if (!Running) return;
        try
        {
            output!.Write(EndBatch);
            output.Flush();
            process!.StandardOutput.BaseStream.ReadByte();
        }
        catch (IOException) { }
    }

    internal void Finish()
    {
        if (process == null) return;
        try
        {
            output!.Write(FinishSession);
            output.Flush();
            process.StandardInput.Close();
        }
        catch (IOException) { }
        process.WaitForExit();
        process.Dispose();
        output = null;
        process = null;
    }

    internal static void Watch()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return;
        try
        {
            using var gate = Enter();
            try
            {
                if (FinishedNormally()) return;
                // 即刻重开时新窗口先等这里交接完，避免两个进程释放同一份资源。
                var session = new SessionFonts(Environment.CurrentDirectory, cleanup: true);
                session.Recover();
                session.ReleaseAsync().GetAwaiter().GetResult();
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // 无法接管时保留恢复信息，交给下次启动。
        }
    }

    private static bool FinishedNormally()
    {
        using var signal = new BinaryReader(Console.OpenStandardInput());
        using var reply = Console.OpenStandardOutput();
        var state = new SessionState(Environment.CurrentDirectory);
        SessionState.Markers? markers = null;
        try
        {
            reply.WriteByte(1);
            reply.Flush();
            while (true)
            {
                byte command = signal.ReadByte();
                if (command == FinishSession) return true;
                bool ok = true;
                if (command == EndBatch)
                {
                    markers?.Dispose();
                    markers = null;
                }
                else
                {
                    var path = signal.ReadString();
                    try
                    {
                        markers ??= state.OpenMarkers();
                        ok = markers?.Change(path, command == Enable) == true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 文件访问出错时主窗口仍在运行，不能触发断管清理。
                        ok = false;
                    }
                }
                reply.WriteByte(ok ? (byte)1 : (byte)0);
                reply.Flush();
            }
        }
        catch (IOException) { return false; } // EOF 或回传时断管，主进程已退出。
        finally { markers?.Dispose(); }
    }
}
