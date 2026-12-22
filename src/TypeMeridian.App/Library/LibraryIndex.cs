using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal readonly record struct IndexProgress(string Message, int Current = 0, int Total = 0);

internal sealed class LibraryIndex(string databasePath, string? temporaryFonts = null)
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private IReadOnlyList<FontRecord>? snapshot;

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyList<string> UnavailableRoots { get; private set; } = [];

    // 调用方先等待扫描完成。已有索引只移动文件，保留内存快照和当前检索结果。
    public void MoveTo(string path)
    {
        if (File.Exists(path))
            throw new IOException("所选目录已有 catalog.sqlite，请选用其他目录，避免覆盖已有数据。");
        if (File.Exists(databasePath)) File.Move(databasePath, path);
        else
        {
            using var db = new LibraryIndex(path).Open();
            snapshot = null;
        }
        databasePath = path;
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        // 扫描结束就释放文件句柄，设置中可以立即移动索引。
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = databasePath, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS faces(
                    path TEXT NOT NULL,
                    face_index INTEGER NOT NULL,
                    metadata TEXT NOT NULL,
                    coverage BLOB NOT NULL,
                    PRIMARY KEY(path, face_index)
                ) WITHOUT ROWID;
                """;
            command.ExecuteNonQuery();
            return db;
        }
        catch
        {
            // 损坏的索引可能在建表时才报错，此时调用方还没有接管连接。
            db.Dispose();
            throw;
        }
    }

    public IReadOnlyList<FontRecord> Load()
    {
        if (snapshot != null)
            return snapshot;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT metadata, coverage FROM faces ORDER BY path, face_index";
        using var reader = command.ExecuteReader();
        var records = new List<FontRecord>();
        while (reader.Read())
        {
            var record = JsonSerializer.Deserialize<FontRecord>(reader.GetString(0))!;
            records.Add(record with { Coverage = reader.GetFieldValue<byte[]>(1) });
        }
        return snapshot = records;
    }

    public IReadOnlyList<FontRecord> Refresh(IReadOnlyList<string> roots, IProgress<IndexProgress> progress,
        CancellationToken cancellation)
    {
        progress.Report(new("正在读取字体目录…"));
        var previous = Load().ToLookup(item => item.Path, Paths);
        var files = new Dictionary<string, FileInfo>(Paths);
        var errors = new Dictionary<string, string>(Paths);
        var offline = new HashSet<string>(Paths);
        var directories = roots.Select(root => new DirectoryInfo(root).FullName).Distinct(Paths).ToArray();
        Scan(directories, files, errors, offline, cancellation);

        var records = new List<FontRecord>();
        var added = new List<FontRecord>();
        var remove = new List<string>();
        using var fonts = new Fonts();
        var clock = Stopwatch.StartNew();
        int scanned = 0, pendingRestart = 0;
        foreach (var (path, file) in files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++scanned == 1 || clock.ElapsedMilliseconds >= 100)
            {
                progress.Report(new($"正在索引字体  {scanned:N0} / {files.Count:N0}", scanned, files.Count));
                clock.Restart();
            }

            var cached = previous[path];
            var first = cached.FirstOrDefault();
            if (first != null && first.Length == file.Length && first.LastWriteTicks == file.LastWriteTimeUtc.Ticks)
            {
                records.AddRange(cached);
                continue;
            }

            // 集合中任一字面发生变化都按整个文件替换，防止缩减后的集合残留旧字面。
            try
            {
                added.AddRange(FontReader.ReadFile(fonts, file, cancellation).ToArray());
            }
            catch (InvalidDataException ex) when (ex.InnerException is NullReferenceException &&
                (first != null || (!Sources.Contains(Sources.SystemPath, path) &&
                 previous.Any(group => Paths.Equals(Path.GetDirectoryName(group.Key), file.DirectoryName)))))
            {
                // 新增或替换文件后，WPF 可能仍持有旧目录集合。保留旧时间戳，
                // 让下一进程重读新文件。系统目录未注册的字体也可能抛同一种异常。
                records.AddRange(cached);
                errors[path] = "Windows 字体缓存尚未更新，请重启墨衡后刷新";
                pendingRestart++;
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileFormatException
                                        or InvalidDataException or ArgumentException or NotSupportedException)
            {
                errors[path] = ex.Message;
            }
            if (first != null)
                remove.Add(first.Path);
        }

        foreach (var old in previous)
        {
            if (files.ContainsKey(old.Key))
                continue;
            // 暂时离线的分支继续提供上次的元数据。主动移除的根和实际删除的文件则清出索引。
            if (offline.Any(folder => old.Key.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                records.AddRange(old);
            else
                remove.Add(old.Key);
        }

        cancellation.ThrowIfCancellationRequested();
        if (added.Count > 0 || remove.Count > 0)
        {
            progress.Report(new("正在保存字体索引…", scanned, files.Count));
            SaveChanges(added, remove, cancellation);
        }
        records.AddRange(added);
        snapshot = records.OrderBy(record => record.Path, Paths).ThenBy(record => record.Index).ToArray();
        Errors = errors;
        UnavailableRoots = directories.Where(errors.ContainsKey).ToArray();
        string issues = errors.Count > 0 ? $"，{errors.Count:N0} 项无法读取" : "";
        if (pendingRestart > 0)
            issues += $"，{pendingRestart} 个字体文件需重启墨衡后刷新";
        progress.Report(new($"已收录 {records.Count:N0} 个字面{issues}", scanned, files.Count));
        return snapshot;
    }

    private void Scan(string[] roots, Dictionary<string, FileInfo> files,
        Dictionary<string, string> errors, HashSet<string> offline, CancellationToken cancellation)
    {
        var pending = new Stack<string>(roots);
        var visited = new HashSet<string>(Paths);
        while (pending.TryPop(out var path))
        {
            cancellation.ThrowIfCancellationRequested();
            // 用户可以导入包含程序目录的上级文件夹，不能把当前会话的集合再当成用户字体。
            if (!visited.Add(path) || (temporaryFonts != null && Sources.Contains(temporaryFonts, path)))
                continue;
            try
            {
                foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo child)
                        pending.Push(child.FullName);
                    else if (entry is FileInfo file &&
                             file.Extension.ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".otc")
                        files.TryAdd(file.FullName, file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors[path] = ex.Message;
                offline.Add(Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar);
            }
        }
    }

    private void SaveChanges(List<FontRecord> added, List<string> remove, CancellationToken cancellation)
    {
        // 等扫描结束才开事务。取消或写入失败时，下一次启动仍能读到完整的上一份目录。
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var delete = db.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM faces WHERE path = $path";
        var path = delete.Parameters.Add("$path", SqliteType.Text);
        foreach (string old in remove)
        {
            cancellation.ThrowIfCancellationRequested();
            path.Value = old;
            delete.ExecuteNonQuery();
        }

        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO faces(path, face_index, metadata, coverage)
            VALUES($path, $index, $metadata, $coverage)
            """;
        var file = insert.Parameters.Add("$path", SqliteType.Text);
        var index = insert.Parameters.Add("$index", SqliteType.Integer);
        var metadata = insert.Parameters.Add("$metadata", SqliteType.Text);
        var coverage = insert.Parameters.Add("$coverage", SqliteType.Blob);
        foreach (var item in added)
        {
            cancellation.ThrowIfCancellationRequested();
            file.Value = item.Path;
            index.Value = item.Index;
            metadata.Value = JsonSerializer.Serialize(item);
            coverage.Value = item.Coverage;
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
