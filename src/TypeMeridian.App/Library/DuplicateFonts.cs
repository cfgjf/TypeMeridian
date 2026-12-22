using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TypeMeridian.App;

internal sealed record DuplicateGroup(FontRecord[] Faces, bool Identical, bool AcrossSources)
{
    // 目录联接下的同一文件只列一份。其他路径仍可能有临时启用请求或收藏。
    internal IReadOnlyDictionary<string, FontRecord[]>? Aliases { get; init; }
    internal FontRecord[] OtherPaths(FontRecord file) => Aliases?.GetValueOrDefault(file.Path) ?? [];
}
internal sealed record DuplicateResult(DuplicateGroup[] Groups, int Unreadable);

internal static class DuplicateFonts
{
    public static DuplicateResult Find(IReadOnlyList<FontRecord> faces, CancellationToken token)
    {
        var bySize = new Dictionary<long, List<List<FontRecord>>>();
        var readable = new List<FontRecord>();
        var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];
        int unreadable = 0;

        // 按路径合并重叠根与集合内字面。只有等长文件才打开并逐块比较，
        // 因此改名或修改时间不同的副本也能命中。
        foreach (var file in faces.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                long size = new FileInfo(file.Key).Length;
                if (!bySize.TryGetValue(size, out var candidates))
                    bySize[size] = candidates = [];
                var first = file.MinBy(f => f.Index)!;
                var same = candidates.FirstOrDefault(set => EqualBytes(file.Key, set[0].Path, left, right, token));
                if (same != null)
                {
                    same.Add(first);
                    originals[file.Key] = same[0].Path;
                }
                else candidates.Add([first]);
                readable.AddRange(file.DistinctBy(f => f.Index));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable++;
            }
        }

        var groups = new List<DuplicateGroup>();
        foreach (var set in bySize.Values.SelectMany(bucket => bucket))
        {
            if (set.Count < 2) continue;
            var files = new Dictionary<FileId, List<FontRecord>>();
            foreach (var face in set)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var handle = File.OpenHandle(face.Path);
                    var id = Identity(handle);
                    if (!files.TryGetValue(id, out var paths)) files[id] = paths = [];
                    paths.Add(face);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; }
            }
            if (files.Count < 2) continue;

            // 优先使用安装目录中的路径，不能因别名排在前面就把卸载变成普通回收。
            var copies = new List<FontRecord>();
            var aliases = new Dictionary<string, FontRecord[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var paths in files.Values)
            {
                var copy = paths.FirstOrDefault(f => Sources.Installed(f.Path)) ?? paths[0];
                copies.Add(copy);
                if (paths.Count > 1) aliases[copy.Path] = paths.Where(f => f != copy).ToArray();
            }
            groups.Add(Group(copies.ToArray(), true) with { Aliases = aliases });
        }

        // 同家族、同样式有时使用不同 PS 名。反过来，PS 名一致的别名也值得对照。
        // 两个条件都满足时只列一次，避免把同一 TTC 内不同字面互相当成副本。
        foreach (var set in readable.GroupBy(FamilyStyle))
        {
            token.ThrowIfCancellationRequested();
            var items = Versions(set);
            if (items.Length > 1)
                groups.Add(Group(items, false));
        }
        foreach (var set in readable.Where(HasName).GroupBy(f => f.PostScript, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var items = Versions(set);
            if (items.Select(FamilyStyle).Distinct().Skip(1).Any())
                groups.Add(Group(items, false));
        }

        return new DuplicateResult(groups.ToArray(), unreadable);

        FontRecord[] Versions(IEnumerable<FontRecord> set)
        {
            // 两个版本都在同一目录，但其中一个在其他目录还有副本时，优先展示跨目录的对照。
            if (!set.Skip(1).Any()) return [];
            var versions = set.GroupBy(f => originals.GetValueOrDefault(f.Path, f.Path), StringComparer.OrdinalIgnoreCase).ToArray();
            var items = versions.Select(v => v.First()).ToArray();
            string folder = Source(items[0]);
            if (items.Length < 2 || items.Any(f => !Sources.Same(folder, Source(f)))) return items;
            for (int i = 0; i < versions.Length; i++)
            {
                var other = versions[i].FirstOrDefault(f => !Sources.Same(folder, Source(f)));
                if (other == null) continue;
                items[i] = other;
                break;
            }
            return items;
        }
    }

    // FILE_ID_INFO 的文件编号为 128 位，只有在同一卷中才可比较。
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileId(ulong Volume, Guid Number);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out FileId id, int size);

    private static FileId Identity(SafeFileHandle handle)
    {
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(handle, fileIdInfo, out var id, Marshal.SizeOf<FileId>()))
            throw new IOException("无法确认两条路径是否指向独立文件。");
        return id;
    }

    internal static bool EqualBytes(string path, string other, byte[] left, byte[] right, CancellationToken token,
        bool requireDistinct = false)
    {
        using var input = File.OpenRead(path);
        using var reference = File.OpenRead(other);
        if (requireDistinct && Identity(input.SafeFileHandle) == Identity(reference.SafeFileHandle))
            throw new IOException("此路径与保留项指向同一文件，已跳过。");
        if (input.Length != reference.Length) return false;
        while (input.Position < input.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(left.Length, input.Length - input.Position);
            input.ReadExactly(left.AsSpan(0, count));
            reference.ReadExactly(right.AsSpan(0, count));
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
                return false;
        }
        return true;
    }

    private static bool HasName(FontRecord face) =>
        face.PostScript != "未定义" && face.PostScript.Any(char.IsLetter);

    private static (string, string) FamilyStyle(FontRecord face) =>
        (face.FamilyKey, face.Style.ToUpperInvariant());

    private static string Source(FontRecord face) => Sources.Installed(face.Path)
        ? Sources.Origin(face) : Path.GetDirectoryName(face.Path)!;

    private static DuplicateGroup Group(FontRecord[] items, bool identical)
    {
        var first = Source(items[0]);
        return new DuplicateGroup(items, identical, items.Any(f => !Sources.Same(first, Source(f))));
    }
}
