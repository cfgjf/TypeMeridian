using System.IO;

namespace TypeMeridian.App;

// 只在会话内合并 Windows 的加载请求。字库索引、收藏、启用来源仍按原路径定位。
internal sealed class FontBatches
{
    private sealed record Batch(string File, string[] Originals, long Bytes, bool Compress);
    private readonly Dictionary<string, Batch> active = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingDelete = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingUnload = new(StringComparer.OrdinalIgnoreCase);
    private readonly string directory;
    private readonly Func<string, int> add;
    private readonly Func<string, bool> remove;

    // 限制一次调用的文件体积，也限制单独停用一款时需要重写的范围。
    private const long ByteLimit = 240L * 1024 * 1024;
    private const int FileLimit = 32;

    internal FontBatches(string directory, Func<string, int> add, Func<string, bool> remove)
    {
        this.directory = directory;
        this.add = add;
        this.remove = remove;
        // 非正常退出可能没来得及撤销会话加载。只接管专用目录内由本应用命名的临时文件。
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "tm-*.ttc", new EnumerationOptions { IgnoreInaccessible = true }))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path)[3..], "N", out _)) continue;
            // 重启过系统时会话资源已经消失，此时只需删除遗留文件。
            RemovedOnStartup |= remove(path);
            DeleteTemporary(path);
        }
    }

    internal bool CleanupPending => pendingDelete.Count != 0 || pendingUnload.Count != 0;
    internal bool RemovedOnStartup { get; }
    internal bool IsPacked(string path) => active.ContainsKey(path);
    internal long ActiveBytes => active.Values.Distinct().Sum(batch => batch.Bytes);

    internal void RetryCleanup()
    {
        // 本会话中已知仍被 GDI 使用的文件必须等卸载成功后才能删除。
        foreach (string path in pendingUnload.ToArray())
        {
            if (!remove(path)) continue;
            pendingUnload.Remove(path);
            DeleteTemporary(path);
        }
        foreach (string path in pendingDelete.ToArray()) DeleteTemporary(path);
    }

    private void DeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
            pendingDelete.Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            pendingDelete.Add(path);
        }
    }

    private Batch? Load(string[] originals, bool compress, Action<Stream> write, CancellationToken token = default)
    {
        string path = Path.Combine(directory, $"tm-{Guid.NewGuid():N}.ttc");
        bool created = false, loaded = false;
        try
        {
            Directory.CreateDirectory(directory);
            long length;
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                created = true;
                File.SetAttributes(path, FileAttributes.Temporary);
                write(output);
                length = output.Length;
            }
            var bytes = CollectionStorage.Prepare(path, length, compress);
            token.ThrowIfCancellationRequested();
            // GDI 按路径卸载，不能持有 DeleteOnClose 句柄，也不能提前删除集合。
            int count = add(path);
            // GDI 会把同一中文字体的横排和 @ 竖排资源分别计数，返回值可能超过集合成员数。
            if (count >= originals.Length)
            {
                loaded = true;
                return new Batch(path, originals, bytes, compress);
            }
            if (count > 0 && !remove(path))
            {
                pendingUnload.Add(path);
                loaded = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // 空间不足、文件不适合集合时由调用方走单文件加载，原文件从不改写。
        }
        finally
        {
            if (created && !loaded) DeleteTemporary(path);
        }
        return null;
    }

    private static IEnumerable<string[]> Partition(string[] paths, CancellationToken token)
    {
        var files = new List<(string Path, uint Format, long Length)>();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            uint format = 0;
            long bytes = 0;
            try { (format, bytes) = TemporaryCollection.Inspect(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 原文件交给系统处理，由真实加载结果决定是否标记失败。
            }
            if (bytes <= 0 || bytes > ByteLimit) yield return [path];
            else files.Add((path, format, bytes));
        }
        foreach (var format in files.GroupBy(file => file.Format))
        {
            var chunk = new List<string>(FileLimit);
            long size = 0;
            foreach (var file in format)
            {
                if (chunk.Count == FileLimit || size + file.Length > ByteLimit)
                {
                    yield return chunk.ToArray();
                    chunk.Clear();
                    size = 0;
                }
                chunk.Add(file.Path);
                size += file.Length;
            }
            if (chunk.Count > 0) yield return chunk.ToArray();
        }
    }

    internal void Enable(string[] paths, Action<string, bool> report, CancellationToken token, bool compress,
        Func<string, bool> addOriginal)
    {
        foreach (var chunk in Partition(paths, token))
        {
            token.ThrowIfCancellationRequested();
            // 保留足够重写一个集合的余量，避免空间紧张时无法单独停用成员。
            var batch = chunk.Length >= 3 && HasSpace()
                ? Load(chunk, compress, s => TemporaryCollection.Write(s, chunk, token), token) : null;
            foreach (string path in chunk)
            {
                if (batch != null)
                {
                    active.Add(path, batch);
                    report(path, true);
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    report(path, addOriginal(path));
                }
            }
        }
    }

    private bool HasSpace()
    {
        try { return new DriveInfo(directory).AvailableFreeSpace >= 2 * ByteLimit; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal void Disable(string[] paths, Action<string, bool> report, Action<string[]> disableOriginals)
    {
        foreach (var group in paths.GroupBy(path => active.GetValueOrDefault(path)))
        {
            if (group.Key is not { } batch)
            {
                disableOriginals(group.ToArray());
                continue;
            }
            bool ok = Release(batch, group.ToHashSet(StringComparer.OrdinalIgnoreCase));
            foreach (string path in group) report(path, ok);
        }
    }

    private bool Release(Batch batch, HashSet<string> targets)
    {
        // 局部停用先从已加载的文件提取保留项。即使原目录离线，也不改变其他字体的版本。
        Batch? replacement = null;
        if (targets.Count < batch.Originals.Length)
        {
            var keep = Enumerable.Range(0, batch.Originals.Length)
                .Where(i => !targets.Contains(batch.Originals[i])).ToArray();
            replacement = Load(keep.Select(i => batch.Originals[i]).ToArray(), batch.Compress,
                s => TemporaryCollection.WriteSubset(s, batch.File, keep));
            if (replacement == null) return false;
        }

        if (!remove(batch.File))
        {
            if (replacement != null)
            {
                if (remove(replacement.File)) DeleteTemporary(replacement.File);
                else pendingUnload.Add(replacement.File);
            }
            return false;
        }
        DeleteTemporary(batch.File);
        foreach (string path in batch.Originals) active.Remove(path);
        if (replacement != null)
            foreach (string path in replacement.Originals) active.Add(path, replacement);
        return true;
    }
}
