using System.IO;

namespace TypeMeridian.App;

internal static class Sources
{
    public static readonly string SystemPath = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
    public static readonly string UserPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");

    public static bool Same(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    public static bool Contains(string root, string path) =>
        Same(root, path) || path.StartsWith(Path.EndsInDirectorySeparator(root)
            ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool Installed(string path) => Contains(SystemPath, path) || Contains(UserPath, path);

    public static string Origin(FontRecord face) =>
        Contains(SystemPath, face.Path) ? "系统安装" : Contains(UserPath, face.Path) ? "个人安装" : "用户字体";

    public static string Label(FontRecord face) =>
        Installed(face.Path) ? Origin(face) : Path.GetFileName(Path.GetDirectoryName(face.Path)) ?? "用户字体";

    public static IEnumerable<string> IncludeWindows(IEnumerable<string> roots)
    {
        yield return SystemPath;
        if (Directory.Exists(UserPath)) yield return UserPath;
        foreach (string root in roots) yield return root;
    }
}

internal sealed class DirectoryNode(string root, string path)
{
    public string Root { get; } = root;
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } name ? name : Path;
    public string Key => Root + "|" + Path;
    public bool IsRoot => Sources.Same(Root, Path);
    public SortedDictionary<string, DirectoryNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Faces { get; private set; }

    // 从同一次扫描的字面构建层级。集合计多个字面，但临时加载时始终只计一个文件。
    public static DirectoryNode Build(string root, IEnumerable<FontRecord> faces)
    {
        var top = new DirectoryNode(root, root);
        foreach (var face in faces)
        {
            if (Sources.Installed(face.Path) || !Sources.Contains(root, face.Path)) continue;
            string relative = System.IO.Path.GetRelativePath(root, face.Path);
            var node = top;
            node.Files.Add(face.Path);
            node.Faces++;
            foreach (var part in relative.Split(System.IO.Path.DirectorySeparatorChar).SkipLast(1))
            {
                if (!node.Children.TryGetValue(part, out var child))
                {
                    child = new DirectoryNode(root, System.IO.Path.Combine(node.Path, part));
                    node.Children.Add(part, child);
                }
                node = child;
                node.Files.Add(face.Path);
                node.Faces++;
            }
        }
        return top;
    }
}
