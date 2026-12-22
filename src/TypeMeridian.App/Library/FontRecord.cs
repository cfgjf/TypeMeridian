using System.Text;
using System.Text.Json.Serialization;

namespace TypeMeridian.App;

// 目录缓存只保留可跨线程读取的数据。文件时间按 UTC ticks 存储，集合中各字面共享文件属性。
internal sealed record FontRecord(
    string Path, int Index, long LastWriteTicks, long Length, int FaceCount,
    string Family, string Style, string PostScript, string Vendor, string Version,
    string FamilyKey, string SearchText, int Weight, int GlyphCount, int MappedCount)
{
    [JsonIgnore] public string Key { get; } = $"{Path}#{Index}";
    [JsonIgnore] internal byte[] Coverage { get; init; } = [];

    // 每个 Unicode 码点占一位。索引只保存至该字面最后一个映射码点。
    public bool Supports(int codepoint) =>
        (codepoint >>> 3) < Coverage.Length && (Coverage[codepoint >> 3] & (1 << (codepoint & 7))) != 0;

    public string Missing(string text)
    {
        var missing = new StringBuilder();
        var seen = new HashSet<int>();
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is not ('\r' or '\n') && !Supports(rune.Value) && seen.Add(rune.Value))
                missing.Append(rune.ToString());
        return missing.ToString();
    }
}
