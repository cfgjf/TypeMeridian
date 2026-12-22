using System.IO;
using Microsoft.Data.Sqlite;
using TypeMeridian.App;

namespace TypeMeridian.Tests;

internal static class LibraryTests
{
    public static async Task Run(string work, string fonts)
    {
        CheckDamagedIndex(Path.Combine(work, "损坏.sqlite"));
        var sample = new DirectoryInfo(fonts).EnumerateFiles("*.ttc", SearchOption.AllDirectories)
            .MinBy(file => file.Length) ?? throw new InvalidOperationException("测试目录缺少双字面 TTC 样例");
        string root = Path.Combine(Path.GetFullPath(work), "字库");
        string branch = Path.Combine(root, "中文", "集合");
        Directory.CreateDirectory(branch);
        string path = Path.Combine(branch, sample.Name);
        // 移走、修改、删除只针对本次测试用的一个临时副本。
        sample.CopyTo(path);
        var faces = CheckIndex(root, branch, path, Path.Combine(work, "library.sqlite"));
        await CheckSession(root, branch, faces);
    }

    private static void CheckDamagedIndex(string path)
    {
        File.WriteAllText(path, "不是 SQLite 数据库");
        var index = new LibraryIndex(path);
        try
        {
            index.Load();
            throw new InvalidOperationException("不能把损坏的索引当作空字库");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 26) { } // SQLITE_NOTADB

        // 不等待垃圾回收，用户应能立即移走损坏文件并在原位置重建索引。
        File.Move(path, path + ".bad");
        Check(index.Load().Count == 0, "移走损坏索引后应能重新打开字库");
    }

    private static FontRecord[] CheckIndex(string root, string branch, string path, string database)
    {
        var index = new LibraryIndex(database);
        var progress = new Progress<IndexProgress>();
        var faces = index.Refresh([root, branch], progress, default).ToArray();
        Check(faces.Length == 2 && faces.All(f => f.FaceCount == 2 && f.Path == path)
            && faces[0].Index == 0 && faces[1].Index == 1 && faces[0].Key != faces[1].Key,
            "嵌套根目录下 TTC 应只收录一次，两个字面可独立定位");
        var tree = DirectoryNode.Build(root, faces);
        Check(tree.Faces == 2 && tree.Children["中文"].Children["集合"].Files.SetEquals([path]),
            "根目录没有直接文件时仍应包含子目录的字面与文件");
        Check(faces.All(f => f.Supports('墨') && !f.Supports('♡') && f.Missing("墨衡\r\n♡🦄♡") == "♡🦄"),
            "按字面检查汉字、换行、缺字及补充平面字符");

        index = new LibraryIndex(database);
        var cached = index.Load();
        Check(cached.Select(f => f.Key).SequenceEqual(faces.Select(f => f.Key))
            && cached[1].Missing("墨♡") == "♡", "重开 SQLite 应恢复字面身份和字符映射");
        Check(ReferenceEquals(index.Refresh([root], progress, default)[0], cached[0]),
            "未修改文件应复用现有记录");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        var updated = index.Refresh([root], progress, default);
        // WPF 已缓存的目录可能无法在进程内重建。此时必须明确提示重启且保留旧时间，
        // 否则下次启动会把尚未读取的文件误判为最新。
        var stamp = File.GetLastWriteTimeUtc(path).Ticks;
        Check(updated.Count == 2 && (index.Errors.TryGetValue(path, out var issue)
                ? issue.Contains("重启") && updated.All(f => f.LastWriteTicks == cached[0].LastWriteTicks)
                : updated.All(f => f.LastWriteTicks == stamp)),
            "集合更新后应刷新各字面，若系统缓存未更新则保留旧记录并提示");

        // 只向索引提供已经离线的子根。根恢复为空目录后，才能判定文件确实已被移走。
        File.Delete(path);
        Directory.Delete(branch);
        Check(index.Refresh([branch], progress, default).Count == 2 && index.UnavailableRoots.Contains(branch),
            "暂时不可用的根应保留字面并标记为离线");
        Directory.CreateDirectory(branch);
        Check(index.Refresh([branch], progress, default).Count == 0 && index.UnavailableRoots.Count == 0
            && new LibraryIndex(database).Load().Count == 0, "根恢复后应从内存和磁盘移除已删除文件");
        return faces;
    }

    private static async Task CheckSession(string root, string branch, FontRecord[] faces)
    {
        string path = faces[0].Path;
        var calls = new List<(string Path, bool Enable)>();
        bool succeed = true;
        var session = new SessionFonts((file, enable) =>
        {
            calls.Add((file, enable));
            return succeed;
        });
        // 集合的两个字面和第二个目录都指向同一文件。系统目录的条目不参与启停。
        var paths = faces.Select(face => face.Path).Append(Path.Combine(Sources.SystemPath, "installed.ttf"));
        await session.ApplyAsync(root, paths, true);
        await session.ApplyAsync(branch, [path], true);
        Check(calls.SequenceEqual([(path, true)]) && session.Enabled(path, root) && session.Enabled(path, branch),
            "同一个 TTC 只能加载一次，并保留两个目录的启用状态");
        await session.ApplyAsync(root, [path], false);
        Check(calls.Count == 1 && !session.Enabled(path, root) && session.Enabled(path),
            "仍被子目录使用的字体不能提前释放");

        succeed = false;
        var failed = await session.ReleaseAsync();
        Check(failed.SequenceEqual([path]) && session.Enabled(path, branch),
            "释放失败时应报告文件并保留该来源的请求");
        succeed = true;
        await session.ReleaseAsync();
        await session.ReleaseAsync();
        Check(!session.Enabled(path) && calls.SequenceEqual([(path, true), (path, false), (path, false)]),
            "重试成功后不能再次释放同一文件");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
