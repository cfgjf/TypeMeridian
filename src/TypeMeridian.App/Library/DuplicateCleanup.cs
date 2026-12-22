using System.IO;
using System.Runtime.InteropServices;

namespace TypeMeridian.App;

internal sealed record CleanupResult(FontRecord[] Removed, FontRecord[] MissingAliases, string[] Errors)
{
    public string Summary
    {
        get
        {
            int installed = Removed.Count(f => Sources.Installed(f.Path));
            var parts = new List<string>();
            if (Removed.Length > installed) parts.Add($"已移入回收站 {Removed.Length - installed} 份");
            if (installed > 0) parts.Add($"已永久卸载 {installed} 份");
            if (Errors.Length > 0) parts.Add($"{Errors.Length} 份未完成");
            return string.Join("  ·  ", parts);
        }
    }
}

internal static class DuplicateCleanup
{
    // 只处理当前确认页勾选的物理文件。任何一步失败都不能把普通回收升级成永久卸载。
    internal static CleanupResult Apply(DuplicateGroup group, FontRecord keep, FontRecord[] selected,
        Action<string> recycle, Action<string> uninstall)
    {
        if (!group.Identical || !group.Faces.Contains(keep) || selected.Length == 0 ||
            selected.Any(f => !group.Faces.Contains(f) || Sources.Same(keep.Path, f.Path)))
            throw new InvalidOperationException("请选择内容相同的文件，并至少保留一份。");

        var removed = new List<FontRecord>();
        var missingAliases = new List<FontRecord>();
        var errors = new List<string>();
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];
        foreach (var target in selected.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // 确认页可能停留很久。保留项和目标在此期间都可能被移走或换成另一版。
                if (!Unchanged(keep) || !Unchanged(target) ||
                    !DuplicateFonts.EqualBytes(keep.Path, target.Path, left, right, default, requireDistinct: true))
                    throw new IOException("文件已移动或内容已改变，请重新核对。");

                if (Sources.Installed(target.Path)) uninstall(target.Path);
                else recycle(target.Path);
                removed.Add(target);
                // 联接下的别名会一起消失，仍可访问的硬链接则保留自己的偏好。
                missingAliases.AddRange(group.OtherPaths(target).Where(f => !File.Exists(f.Path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException
                                       or NotSupportedException or ArgumentException or InvalidCastException
                                       or OperationCanceledException)
            {
                string action = Sources.Installed(target.Path) ? "卸载" : "移入回收站";
                errors.Add($"{target.Path}\n{action}未完成  {ex.Message}");
            }
        }
        return new CleanupResult(removed.ToArray(), missingAliases.ToArray(), errors.ToArray());
    }

    private static bool Unchanged(FontRecord face)
    {
        var file = new FileInfo(face.Path);
        return file.Exists && file.Length == face.Length && file.LastWriteTimeUtc.Ticks == face.LastWriteTicks;
    }

    // 集合按文件清理，收藏和家族样式按字面序号逐一迁移。
    internal static void TransferPreferences(UserSettings settings, FontRecord keep, CleanupResult result)
    {
        foreach (var file in result.Removed.Concat(result.MissingAliases))
        {
            for (int i = 0; i < file.FaceCount; i++)
            {
                string from = $"{file.Path}#{i}", to = $"{keep.Path}#{i}";
                if (settings.Stars.Remove(from)) settings.Stars.Add(to);
                foreach (var family in settings.Styles.Where(pair => pair.Value == from).Select(pair => pair.Key).ToArray())
                    settings.Styles[family] = to;
            }
        }
    }
}
