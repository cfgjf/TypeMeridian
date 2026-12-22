using System.IO;
using TypeMeridian.App;

namespace TypeMeridian.Tests;

internal static class DuplicateTests
{
    public static void Run(string output)
    {
        var root = Path.Combine(output, "duplicates");
        string Sample(string file, params byte[] bytes)
        {
            var path = Path.GetFullPath(Path.Combine(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        // 大于一个读取块，只有最后一个字节不同，以免只比较文件头。
        byte[] data = new byte[65537];
        var original = Sample("甲/常用/字体.ttc", data);
        var copy = Sample("乙/常用/改名.ttc", data);
        data[^1] = 1;
        var revision = Sample("丙/字体.ttf", data);
        var regular = Face(original, "雅黑", "YaHei", index: 0);
        var bold = Face(original, "雅黑", "YaHei-Bold", index: 1, bold: true);
        var newer = Face(revision, "雅黑", "YaHei", version: "2.0");
        var result = DuplicateFonts.Find([
            bold, regular, regular, Face(copy, "雅黑", "YaHei"),
            Face(copy, "雅黑", "YaHei-Bold", 1, true), newer
        ], default);
        Check(result.Groups.Length == 2, "重叠根目录和集合字面不应重复计数");
        var identical = result.Groups.Single(g => g.Identical);
        Check(identical.AcrossSources && identical.Faces.Length == 2 &&
              identical.Faces.All(f => f.Index == 0 && f.FaceCount == 2),
            "不同父目录下的改名副本应按整个 TTC 展示一次");
        var conflict = result.Groups.Single(g => !g.Identical);
        Check(conflict.Faces.Length == 2 && conflict.Faces.Contains(newer) && !conflict.Faces.Contains(bold),
            "保留同名、同大小、字节不同的版本，排除其他字重");
        var localVersion = Face(Sample("甲/常用/新版.ttf", 1, 2), "雅黑", "YaHei");
        var versions = DuplicateFonts.Find([regular, localVersion, Face(copy, "雅黑", "YaHei")], default);
        Check(versions.Groups.Single(g => !g.Identical).AcrossSources,
            "同一目录中的旧版在其他目录还有副本时，不能漏掉跨目录的同名提示");

        var separate = DuplicateFonts.Find([
            regular, bold, Face(Sample("甲/常用/粗体.ttf", 2), "改名黑", "YaHei-Bold", bold: true),
            Face(Sample("乙/常用/另一款.ttf", 3), "雅黑", "YaHei-GB")
        ], default);
        Check(separate.Groups.Length == 2 && separate.Groups.All(g => !g.Identical) &&
              separate.Groups.Single(g => !g.AcrossSources).Faces.Contains(bold) &&
              separate.Groups.Single(g => g.AcrossSources).Faces.Contains(regular),
            "PS 名或家族与样式相同均应提示，区分目录内和跨目录");

        var missing = Sample("丙/已移走.ttc", 4);
        var absent = Face(missing, "同名", "-");
        var absentSecond = Face(missing, "同名", "-", index: 1);
        File.Delete(missing);
        var unrelated = DuplicateFonts.Find([
            Face(original, "甲", "-"), Face(original, "甲", "-", index: 1),
            Face(Sample("丙/乙.ttf", 5), "乙", "-"),
            Face(Sample("丙/丙.ttf", 6), "丙", "未定义"),
            Face(Sample("丙/丁.ttf", 7), "丁", "未定义"), absent, absentSecond
        ], default);
        Check(unrelated.Groups.Length == 0 && unrelated.Unreadable == 1,
            "同一文件内的字面和占位名称不应误报，缺失的集合文件仅计一次");
    }

    private static FontRecord Face(string path, string family, string ps, int index = 0, bool bold = false,
        string version = "1.0") => new(path, index, 0, new FileInfo(path).Length,
        path.EndsWith(".ttc") ? 2 : 1, family, bold ? "Bold" : "Regular", ps, "", version,
        family.ToUpperInvariant(), "", bold ? 700 : 400, 0, 0);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
