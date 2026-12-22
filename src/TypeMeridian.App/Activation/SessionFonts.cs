using System.IO;
using System.Runtime.InteropServices;

namespace TypeMeridian.App;

internal enum ActivationMode { Original, Balanced, Fast }

// 每个导入根目录保存自己的启用请求。多个根目录重叠时，只有最后一个请求
// 撤销才释放文件；同一路径下 TTC 中各字面共用一次 Windows 会话加载。
internal sealed class SessionFonts
{
    private readonly Dictionary<string, HashSet<string>> requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool, bool> change = ChangeWindowsFont;
    private FontBatches? batches;
    private readonly string? folder;
    private readonly SessionState? state;
    private readonly SessionGuard? guard;
    internal bool HasRequests => requests.Values.Any(paths => paths.Count > 0);
    internal int RecoveredCount { get; private set; }
    internal string? RecoveryProblem { get; private set; }
    internal string? SaveProblem { get; private set; }
    internal bool GuardRunning => guard?.Running ?? true;
    private int completed;
    internal int Completed => Volatile.Read(ref completed);
    internal int Total { get; private set; }
    internal long TemporaryBytes { get; private set; }
    internal bool Cancelled { get; private set; }
    internal bool CleanupPending => batches?.CleanupPending == true;
    internal static string TemporaryDirectory(string folder) => Path.Combine(folder, "tmp", "active-fonts");

    internal SessionFonts(string folder, bool cleanup = false)
    {
        this.folder = folder;
        state = new SessionState(folder);
        if (!cleanup) guard = new SessionGuard(folder);
    }

    internal void Recover()
    {
        if (state == null || folder == null) return;
        // 守护进程清理时已持有该锁。主窗口在后台等待，交接完成前不开放启停。
        Mutex? gate = null;
        try
        {
            if (guard != null) gate = SessionGuard.Enter();
            // 只恢复本次登录中尚未撤销的请求，不能再次向 Windows 添加同一引用。
            RecoveredCount = state.Restore(requests);
            if (!Sources.Same(Path.GetPathRoot(folder)!, @"C:\"))
            {
                batches = new FontBatches(TemporaryDirectory(folder), AddFontResourceW, RemoveFontResourceW);
                if (batches.RemovedOnStartup) Broadcast();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            RecoveryProblem = ex is EndOfStreamException or FormatException
                ? $"上次的临时字体记录已损坏。请注销 Windows 后重新登录。若仍提示损坏，请退出墨衡后移走记录文件。\n{state.FilePath}"
                : "未能接管上次的临时字体，请稍后重启墨衡。\n" + ex.Message;
            return;
        }
        finally
        {
            gate?.ReleaseMutex();
            gate?.Dispose();
        }
        if (HasRequests) guard?.Start();
    }

    internal SessionFonts(Func<string, bool, bool> change, FontBatches? batches = null, SessionState? state = null)
    {
        this.change = change;
        this.batches = batches;
        this.state = state;
    }

    public bool Enabled(string path, string? root = null) =>
        root == null ? requests.Values.Any(files => files.Contains(path)) :
        requests.TryGetValue(root, out var set) && set.Contains(path);

    public string[] ActiveIn(string root) =>
        requests.TryGetValue(root, out var paths) ? paths.ToArray() : [];

    // 由窗口串行发起，只有系统操作完成后才在 UI 线程提交请求状态。
    public async Task<List<string>> ApplyAsync(string root, IEnumerable<string> paths, bool enable,
        CancellationToken token = default, ActivationMode mode = ActivationMode.Original)
    {
        if (RecoveryProblem != null) throw new IOException(RecoveryProblem);
        if (!requests.TryGetValue(root, out var current))
            requests[root] = current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !Sources.Installed(p) && current.Contains(p) != enable).ToArray();
        var physical = changed.Where(p => !requests.Any(r => !Sources.Same(r.Key, root) && r.Value.Contains(p))).ToArray();
        var failed = await ApplyFiles(physical, enable, enable ? token : default, mode, root);
        foreach (var path in changed)
        {
            // 取消时只登记未能回滚的文件，使用户仍能在之后停用它们。
            if (Cancelled)
            {
                if (failed.Contains(path)) current.Add(path);
                continue;
            }
            if (failed.Contains(path)) continue;
            if (enable) current.Add(path);
            else current.Remove(path);
        }
        if (current.Count == 0) requests.Remove(root);
        Commit();
        return failed.ToList();
    }

    private void Commit()
    {
        // 系统调用已经结束。记录写入失败时保留实际请求，下一次启停或退出再保存。
        try
        {
            state?.Save(requests, batches);
            SaveProblem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveProblem = "恢复记录未保存 · " + ex.Message;
        }
        if (!HasRequests && !CleanupPending) guard?.Finish();
    }

    public async Task<List<string>> ReleaseAsync()
    {
        // 记录未读完整时，空请求不能证明已经全部停用。退出或守护进程接管时保留原文件。
        if (RecoveryProblem != null) return [];
        // 退出时一次撤销所有根的物理加载，避免按根依次缩减同一个集合。
        var all = requests.Values.SelectMany(paths => paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var failed = await ApplyFiles(all, false, default);
        foreach (var root in requests.Keys.ToArray())
        {
            requests[root].IntersectWith(failed);
            if (requests[root].Count == 0) requests.Remove(root);
        }
        Commit();
        return failed.ToList();
    }

    private async Task<HashSet<string>> ApplyFiles(string[] files, bool enable, CancellationToken token,
        ActivationMode mode = ActivationMode.Original, string? root = null)
    {
        Total = files.Length;
        completed = 0;
        Cancelled = false;
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (files.Length == 0 && !CleanupPending) return failed;
        await Task.Run(async () =>
        {
            // 在第一份请求交给 Windows 前准备恢复信息，启动进程时让界面继续绘制进度。
            if (enable && files.Length > 0)
            {
                state?.Save(requests, batches, root, files);
                guard?.Start();
            }
            using var markers = change == ChangeWindowsFont ? state?.OpenMarkers() : null;
            bool ChangeOriginal(string path, bool load)
            {
                if (guard?.Running == true)
                    return guard.Change(path, load) ?? (markers?.Matches(path, load) == true);
                return markers?.Change(path, load) ?? change(path, load);
            }
            var added = new List<string>();
            void Report(string path, bool success)
            {
                if (!success) failed.Add(path);
                else if (enable) added.Add(path);
                Interlocked.Increment(ref completed);
            }
            void Direct(string[] paths, bool load, Action<string, bool> report)
            {
                var cancellation = load ? token : CancellationToken.None;
                if (paths.Length >= 4 && change == ChangeWindowsFont)
                {
                    FontWorker.Apply(paths, load, report, cancellation, folder!, markers, ChangeOriginal);
                    return;
                }
                foreach (var path in paths)
                {
                    cancellation.ThrowIfCancellationRequested();
                    report(path, ChangeOriginal(path, load));
                }
            }
            void Disable(string[] paths, Action<string, bool> report)
            {
                if (batches == null) Direct(paths, false, report);
                else batches.Disable(paths, report, originals => Direct(originals, false, report));
            }
            try
            {
                if (!enable) Disable(files, Report);
                else if (batches != null && mode != ActivationMode.Original && files.Length >= 3)
                    batches.Enable(files, Report, token, mode == ActivationMode.Balanced, path => ChangeOriginal(path, true));
                else Direct(files, true, Report);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && enable)
            {
                Cancelled = true;
                failed.Clear();
                Disable(added.ToArray(), (path, ok) => { if (!ok) failed.Add(path); });
            }
            finally { guard?.EndChanges(); }
            if (completed > 0 && change == ChangeWindowsFont) Broadcast();
            // 其他应用收到 WM_FONTCHANGE 后可能稍晚才放开文件句柄。
            for (int retry = 0; CleanupPending && retry < 3; retry++)
            {
                await Task.Delay(100 << retry);
                batches!.RetryCleanup();
            }
        });
        TemporaryBytes = batches?.ActiveBytes ?? 0;
        return failed;
    }

    internal static bool ChangeWindowsFont(string file, bool enable) =>
        enable ? AddFontResourceW(file) > 0 : RemoveFontResourceW(file);

    // 通知设计软件刷新字体列表，不等待其他窗口的消息循环。
    internal static void Broadcast() => SendNotifyMessageW(new IntPtr(0xffff), 0x001D, IntPtr.Zero, IntPtr.Zero);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int AddFontResourceW(string file);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool RemoveFontResourceW(string file);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SendNotifyMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
