using System.Buffers.Binary;
using System.IO;
using System.Windows.Controls;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class ActivationTests
{
    public static async Task Run(string output)
    {
        CheckWorker(true);
        CheckWorker(false);
        var directory = Directory.CreateDirectory(Path.Combine(output, "batch-samples")).FullName;
        var cache = SessionFonts.TemporaryDirectory(output);
        // 仅构造一个 4 字节的表，用它的内容验证集合目录重定位。测试不会调用系统启停。
        var paths = Enumerable.Range(1, 5).Select(i =>
        {
            string path = Path.Combine(directory, $"{i}.ttf");
            var bytes = new byte[32];
            bytes[1] = 1;
            bytes[5] = 1;
            "test"u8.CopyTo(bytes.AsSpan(12));
            bytes[23] = 28;
            bytes[27] = 4;
            bytes[31] = (byte)i;
            File.WriteAllBytes(path, bytes);
            return path;
        }).ToArray();
        CheckSessionState(output, directory, paths);
        await CheckInterruptedState(output, directory, paths);
        await CheckLockedCommit(output, directory, paths[..3]);
        var active = new HashSet<string>();
        bool accept = true, locked = false;
        int vertical = 0;
        int Add(string file)
        {
            active.Add(file);
            if (!file.EndsWith(".ttc")) return 1;
            var count = Members(file).Length;
            return accept ? count + Math.Min(count, vertical) : count - 1;
        }
        bool Remove(string file) => !locked && active.Remove(file);
        var packs = new FontBatches(cache, Add, Remove);
        var session = new SessionFonts((file, enable) => enable ? Add(file) > 0 : Remove(file), packs);
        bool Clean() => !active.Any() && !session.CleanupPending && !Directory.EnumerateFiles(cache).Any();
        await session.ApplyAsync(directory, paths, true, mode: ActivationMode.Balanced);
        Check(Members(active.Single()).SequenceEqual([1, 2, 3, 4, 5]), "集合内容或字面顺序错误");
        await session.ApplyAsync(output, [paths[0]], true);
        File.Move(paths[0], paths[0] + ".offline");
        await session.ApplyAsync(directory, [paths[0], paths[1], paths[3]], false);
        Check(Members(active.Single()).SequenceEqual([1, 3, 5]), "部分停用应保留其他根和离线来源对应的字面");
        await session.ApplyAsync(directory, [paths[2], paths[4]], false);
        Check(Members(active.Single()).SequenceEqual([1]), "重复缩减集合后表偏移错误");
        File.Move(paths[0] + ".offline", paths[0]);
        await session.ReleaseAsync();
        Check(Clean(), "退出后有临时文件残留");

        // 中文字面可能额外登记竖排资源。混排和纯竖排资源批次都不能退回逐文件加载。
        foreach (int extra in new[] { 2, paths.Length })
        {
            vertical = extra;
            await session.ApplyAsync(directory, paths, true, mode: ActivationMode.Balanced);
            Check(active.Count == 1 && Members(active.Single()).Length == paths.Length && session.TemporaryBytes > 0,
                "额外的竖排资源不应导致重复加载");
            await session.ApplyAsync(directory, [paths[1]], false);
            Check(active.Count == 1 && Members(active.Single()).Length == paths.Length - 1,
                "竖排集合部分停用后应保留其他成员");
            await session.ReleaseAsync();
            Check(Clean() && session.TemporaryBytes == 0, "释放后集合占用应归零");
        }
        vertical = 0;

        // 大于压缩阈值，验证压缩后的读取、局部停用与空间统计。文件系统不支持 WOF 时也要能用。
        var large = paths.Take(3).Select(path =>
        {
            var copy = path + ".large.ttf";
            File.Copy(path, copy);
            using var stream = File.OpenWrite(copy);
            stream.SetLength(1024 * 1024);
            return copy;
        }).ToArray();
        await session.ApplyAsync(directory, large, true, mode: ActivationMode.Balanced);
        Check(Members(active.Single()).SequenceEqual([1, 2, 3]) && session.TemporaryBytes > 0, "压缩模式集合成员或占用统计有误");
        await session.ApplyAsync(directory, [large[1]], false);
        Check(Members(active.Single()).SequenceEqual([1, 3]), "压缩集合的部分停用改变了字面");
        await session.ReleaseAsync();
        Check(Clean() && session.TemporaryBytes == 0, "压缩集合未清理");
        await session.ApplyAsync(directory, large, true, mode: ActivationMode.Fast);
        Check(Members(active.Single()).Length == 3, "速度优先模式应保留集合");
        await session.ReleaseAsync();
        Check(Clean(), "普通集合未清理");

        // 后缀不能决定轮廓格式。TTF 与 CFF 分开打包，已有集合始终按原文件启用。
        var cff = paths.Take(3).Select(path =>
        {
            var copy = path + ".other.ttf";
            var bytes = File.ReadAllBytes(path);
            "OTTO"u8.CopyTo(bytes);
            File.WriteAllBytes(copy, bytes);
            return copy;
        }).ToArray();
        var collection = Path.Combine(directory, "原生集合.ttf");
        using (var outputFile = File.Create(collection)) TemporaryCollection.Write(outputFile, paths, default);
        await session.ApplyAsync(directory, paths.Concat(cff).Append(collection), true, mode: ActivationMode.Balanced);
        Check(active.Count == 3 && active.Contains(collection) &&
            active.Where(f => f != collection).Select(f => Members(f).Length).Order().SequenceEqual([3, 5]),
            "不同轮廓不能合为一批，已有集合不能再次打包");
        await session.ReleaseAsync();
        Check(Clean() && File.Exists(collection), "停用只清理应用自己生成的集合");

        accept = false;
        await session.ApplyAsync(directory, paths, true, mode: ActivationMode.Balanced);
        Check(active.SetEquals(paths) && !Directory.EnumerateFiles(cache).Any(), "Windows 只接受部分成员时应退回原文件");
        await session.ReleaseAsync();
        accept = true;
        await session.ApplyAsync(directory, paths, true);
        Check(active.SetEquals(paths) && session.TemporaryBytes == 0, "原文件模式仍然生成了集合");
        await session.ReleaseAsync();

        using var cancel = new CancellationTokenSource();
        var cancellable = new FontBatches(cache, file => { cancel.Cancel(); return Add(file); }, Remove);
        var test = new SessionFonts((_, _) => false, cancellable);
        await test.ApplyAsync(directory, paths, true, cancel.Token, ActivationMode.Balanced);
        Check(test.Cancelled && !test.ActiveIn(directory).Any() && Clean(), "取消时应撤回本批加载的字体并清除临时文件");

        await session.ApplyAsync(directory, paths, true, mode: ActivationMode.Balanced);
        locked = true;
        var failure = await session.ApplyAsync(directory, [paths[0]], false);
        Check(failure.SequenceEqual([paths[0]]) && session.Enabled(paths[0]) && session.CleanupPending,
            "卸载失败应保留原状态并记录待撤销集合");
        locked = false;
        await session.ReleaseAsync();
        Check(Clean(), "重试卸载未完整清除本次临时集合");

        string stray = Path.Combine(cache, $"tm-{Guid.NewGuid():N}.ttc");
        File.WriteAllBytes(stray, [1, 2]);
        string unrelated = Path.Combine(cache, "other.ttc");
        File.WriteAllBytes(unrelated, [1, 2]);
        _ = new FontBatches(cache, Add, Remove);
        Check(!File.Exists(stray) && File.Exists(unrelated), "启动清理必须只处理本程序的遗留集合");
    }

    private static void CheckSessionState(string output, string directory, string[] paths)
    {
        string root = Path.GetFullPath(output);
        string file = Path.Combine(root, "tmp", "active-session.bin");
        var state = new SessionState(root);
        var requests = new Dictionary<string, HashSet<string>>
        {
            [root] = [paths[0]],
            [directory] = [paths[0], paths[1]]
        };

        // 第三份文件只排入了本次启用队列，还没有收到加载成功的回执。
        state.Save(requests, null, directory, [paths[2]]);
        var restored = new Dictionary<string, HashSet<string>>();
        Check(new SessionState(root).Restore(restored) == 2 && restored.Count == 2 &&
              requests.All(pair => restored.TryGetValue(pair.Key, out var files) && files.SetEquals(pair.Value)),
            "重启应只接管成功项，保留全部根目录归属并按物理文件计数");
        restored.Clear();
        state.Save(restored, null);
        Check(!File.Exists(file), "最后一个请求撤销后应删除会话记录");

        state.Save(requests, null);
        using (var writer = new BinaryWriter(File.OpenWrite(file))) writer.Write(0L);
        Check(state.Restore(restored) == 0 && restored.Count == 0 && !File.Exists(file),
            "Windows 登录会话更换后应丢弃旧记录");
    }

    private static async Task CheckInterruptedState(string output, string directory, string[] paths)
    {
        string folder = Path.Combine(output, "截断的会话");
        var state = new SessionState(folder);
        state.Save(new() { [directory] = [paths[0], paths[1]] }, null);
        var data = File.ReadAllBytes(state.FilePath);
        File.WriteAllBytes(state.FilePath, data[..^1]);
        try
        {
            using var markers = state.OpenMarkers();
            throw new InvalidOperationException("截断的会话记录不能用于写回标记");
        }
        catch (EndOfStreamException) { }
        using (var file = File.Open(state.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(file.Length == data.Length - 1, "标记解析失败后应能立即独占读取原记录");

        // 第二份记录截断时连第一份也不能认领。仅剩登录时间或文件头不全同样保留现场。
        foreach (int length in new[] { data.Length - 1, sizeof(long), 0 })
        {
            var truncated = data[..length];
            File.WriteAllBytes(state.FilePath, truncated);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // 使用守护进程的恢复入口，跳过全局互斥与子进程，不触发系统字体操作。
                var session = new SessionFonts(folder, cleanup: true);
                session.Recover();
                Check(session.RecoveryProblem?.Contains(state.FilePath) == true &&
                      session.RecoveredCount == 0 && !session.HasRequests, "不得接管截断记录中的部分请求");
                if (attempt == 0)
                {
                    var window = new MainWindow(folder, new UserSettings(), session);
                    var paused = window.Navigation.Children.OfType<Button>()
                        .Single(b => Equals(b.ToolTip, session.RecoveryProblem));
                    Click(paused);
                    Check(window.IsEnabled && window.Status.Text.Contains(state.FilePath),
                        "记录截断应保留浏览能力并提示如何恢复");
                }
                try
                {
                    await session.ApplyAsync(directory, [], false);
                    throw new InvalidOperationException("恢复失败后仍允许变更字体会话");
                }
                catch (IOException error) when (error.Message == session.RecoveryProblem) { }
                await session.ReleaseAsync();
                Check(File.ReadAllBytes(state.FilePath).SequenceEqual(truncated), "恢复失败后退出不应覆盖或删除原记录");
            }
        }
    }

    private static async Task CheckLockedCommit(string output, string directory, string[] paths)
    {
        string folder = Path.Combine(output, "会话记录占用");
        var state = new SessionState(folder);
        FileStream? reader = null;
        // 集合启用后要删去原文件的待定记录。在模拟加载时占用它，只阻止最后的删除。
        var packs = new FontBatches(SessionFonts.TemporaryDirectory(folder), file =>
        {
            reader = File.Open(state.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Members(file).Length;
        }, _ => true);
        var session = new SessionFonts((_, _) => false, packs, state);
        var settings = new UserSettings { Roots = [directory], Activation = ActivationMode.Fast };
        var window = new MainWindow(folder, settings, session);
        window.Display(paths.Select((path, i) => new FontRecord(path, 0, 0, 32, 1,
            "测试", $"字重{i}", $"Sample{i}", "", "", "测试", "测试", 400, 1, 1)).ToArray());
        Button Active() => Children<Button>(window.Navigation).Single(b => b.Content is DockPanel panel &&
            panel.Children.OfType<TextBlock>().Any(t => t.Text == "已启用"));
        try
        {
            Click(Children<Button>(window.Navigation).Single(b => b.Name == "FolderPower"));
            await WaitFor("恢复记录未保存");
            Check(session.ActiveIn(directory).Length == paths.Length && window.Status.Text.Contains("已启用")
                && ((DockPanel)Active().Content).Children.OfType<TextBlock>().Any(t => t.Text == "3")
                && window.SummaryPower.Content.ToString() == "临时停用",
                "记录保存失败时导航计数和停用按钮应反映已加载的字体");
        }
        finally { reader?.Dispose(); }

        Click(Active());
        Click(Children<Button>(window.Navigation).Single(b => b.Name == "ReleaseAllFonts"));
        await WaitFor("已停用全部");
        Check(!session.HasRequests && session.SaveProblem == null && !File.Exists(state.FilePath)
            && window.Rows.Items.Count == 0 && session.TemporaryBytes == 0,
            "解除记录占用后应能全停并清除会话记录");

        async Task WaitFor(string message)
        {
            for (int i = 0; i < 200 && !window.Status.Text.Contains(message); i++) await Task.Delay(20);
            Check(window.Status.Text.Contains(message), $"未显示「{message}」，实际为「{window.Status.Text}」");
        }
    }

    private static void CheckWorker(bool enable)
    {
        // 使用实际发布入口验证子进程握手、中文路径传递和退出。相对路径在调用 GDI 前被拒绝。
        using var worker = FontWorker.Start(enable) ?? throw new InvalidOperationException("无法启动字体工作进程");
        using var input = new BinaryReader(worker.StandardOutput.BaseStream);
        using var output = new BinaryWriter(worker.StandardInput.BaseStream);
        Check(input.ReadBoolean(), "字体工作进程没有就绪");
        output.Write("测试目录\\未加载.ttf");
        output.Flush();
        Check(!input.ReadBoolean(), "字体工作进程不应接受相对路径");
        output.Write(string.Empty);
        output.Flush();
        Check(worker.WaitForExit(5000) && worker.ExitCode == 0, "批次完成后字体工作进程未退出");
    }

    private static int[] Members(string path)
    {
        var data = File.ReadAllBytes(path);
        int Read(int position) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position));
        Check(data.AsSpan(0, 4).SequenceEqual("ttcf"u8), "应使用临时集合");
        return Enumerable.Range(0, Read(8)).Select(i => Read(Read(Read(12 + 4 * i) + 20))).ToArray();
    }
}
