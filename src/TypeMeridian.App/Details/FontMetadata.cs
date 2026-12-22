using System.Buffers.Binary;
using System.IO;
using System.Text;
using HB = HarfBuzzSharp;
using Fonts = TypeMeridian.Windows.Fonts;

namespace TypeMeridian.App;

internal sealed record FontField(string Label, string Key, string Value)
{
    public bool Missing => string.IsNullOrWhiteSpace(Value);

    public bool Contains(string query) =>
        Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Value.Contains(query, StringComparison.OrdinalIgnoreCase);
}

internal sealed record FieldGroup(string Title, List<FontField> Fields);

internal static class FontMetadata
{
    public static FieldGroup[] Read(FontRecord record, string origin)
    {
        // 文件大小属于整个集合。HarfBuzz 则按从零开始的字面序号定位表目录。
        var file = new FileInfo(record.Path);
        using var blob = Fonts.OpenFont(file.FullName);
        using var face = new HB.Face(blob, record.Index);
        var tables = new List<FontField>();
        foreach (var tag in face.Tables.OrderBy(t => t.ToString(), StringComparer.Ordinal))
        {
            using var table = face.ReferenceTable(tag);
            string key = tag.ToString();
            tables.Add(new(TableName(key.TrimEnd()), key, $"{table.Length:N0} B"));
        }

        return [
            new("文件与字面", [
                new("文件名", "file.name", file.Name),
                new("文件格式", "file.extension", file.Extension.TrimStart('.').ToUpperInvariant()),
                new("来源", "file.origin", origin),
                new("文件路径", "file.path", file.FullName),
                new("字面序号", "fontNumber", record.Index.ToString()),
                new("文件内字面数", "faceCount", record.FaceCount.ToString()),
                new("文件大小", "file.size", $"{file.Length:N0} B"),
                new("字形总数", "maxp.numGlyphs", record.GlyphCount.ToString()),
                new("已映射字符", "cmap", record.MappedCount.ToString()),
                new("字体表数量", "numTables", tables.Count.ToString())
            ]),
            new("命名与许可", Names(face)),
            new("度量与排版", Metrics(face)),
            new("OpenType 表", tables)
        ];
    }

    private static List<FontField> Names(HB.Face face)
    {
        var rows = new List<FontField>();
        (uint, string)[] names = [(4, "完整名称"), (1, "家族"), (2, "样式"), (16, "排印家族"), (17, "排印样式")];
        foreach (var (id, field) in names)
        {
            rows.Add(new("中文" + field, $"name[{id}].zh-CN", OpenTypeNames.Read(face, id, "zh-CN")));
            rows.Add(new("英文" + field, $"name[{id}].en-US", OpenTypeNames.Read(face, id, "en")));
        }
        (uint, string)[] credits = [
            (6, "PostScript 名"), (5, "版本"), (8, "制造商"), (9, "设计师"), (11, "厂商网址"),
            (12, "设计师网址"), (7, "商标"), (0, "版权"), (13, "许可原文"), (14, "许可网址")
        ];
        foreach (var (id, field) in credits)
            rows.Add(new(field, $"name[{id}]", OpenTypeNames.Preferred(face, id)));
        return rows;
    }

    private static List<FontField> Metrics(HB.Face face)
    {
        using var os = face.ReferenceTable(HB.Tag.Parse("OS/2"));
        using var head = face.ReferenceTable(HB.Tag.Parse("head"));
        using var hhea = face.ReferenceTable(HB.Tag.Parse("hhea"));
        using var vhea = face.ReferenceTable(HB.Tag.Parse("vhea"));
        using var post = face.ReferenceTable(HB.Tag.Parse("post"));
        var vendor = os.Length >= 62 ? Encoding.ASCII.GetString(os.AsSpan().Slice(58, 4)) : "";
        var angle = post.Length >= 8 ? (BinaryPrimitives.ReadInt32BigEndian(post.AsSpan()[4..]) / 65536d).ToString() : "";
        var fixedPitch = post.Length >= 16 ? BinaryPrimitives.ReadUInt32BigEndian(post.AsSpan()[12..]).ToString() : "";

        // OpenType 偏移均相对表首，度量值以字体设计单位存储，旧版 OS/2 可能没有末尾字段。
        return [
            new("字重", "OS/2.usWeightClass", U16(os, 4)),
            new("宽度等级", "OS/2.usWidthClass", U16(os, 6)),
            new("厂商代码", "OS/2.achVendID", vendor),
            new("嵌入标志", "OS/2.fsType", U16(os, 8)),
            new("每 em 单位数", "head.unitsPerEm", U16(head, 18)),
            new("建议最小 ppem", "head.lowestRecPPEM", U16(head, 46)),
            new("上升部", "hhea.ascent", I16(hhea, 4)),
            new("下降部", "hhea.descent", I16(hhea, 6)),
            new("行间距", "hhea.lineGap", I16(hhea, 8)),
            new("排印上升部", "OS/2.sTypoAscender", I16(os, 68)),
            new("排印下降部", "OS/2.sTypoDescender", I16(os, 70)),
            new("排印行间距", "OS/2.sTypoLineGap", I16(os, 72)),
            new("大写字高", "OS/2.sCapHeight", I16(os, 88)),
            new("小写 x 高度", "OS/2.sxHeight", I16(os, 86)),
            new("平均字宽", "OS/2.xAvgCharWidth", I16(os, 2)),
            new("最大水平进距", "hhea.advanceWidthMax", U16(hhea, 10)),
            new("最大垂直进距", "vhea.advanceHeightMax", U16(vhea, 10)),
            new("倾斜角度", "post.italicAngle", angle),
            new("等宽标志", "post.isFixedPitch", fixedPitch),
            new("下划线位置", "post.underlinePosition", I16(post, 8)),
            new("下划线厚度", "post.underlineThickness", I16(post, 10)),
            new("字形替换特性", "GSUB.FeatureList", Features(face, "GSUB")),
            new("字形定位特性", "GPOS.FeatureList", Features(face, "GPOS"))
        ];
    }

    private static string U16(HB.Blob blob, int offset) => blob.Length < offset + 2
        ? "" : BinaryPrimitives.ReadUInt16BigEndian(blob.AsSpan()[offset..]).ToString();

    private static string I16(HB.Blob blob, int offset) => blob.Length < offset + 2
        ? "" : BinaryPrimitives.ReadInt16BigEndian(blob.AsSpan()[offset..]).ToString();

    private static string Features(HB.Face face, string tag)
    {
        using var table = face.ReferenceTable(HB.Tag.Parse(tag));
        if (table.Length < 8) return "";
        // GSUB 和 GPOS 使用相同的 FeatureList 结构，记录由四字节标签和两字节偏移组成。
        var bytes = table.AsSpan();
        int start = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]);
        if (start == 0 || start + 2 > bytes.Length) return "";
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes[start..]);
        var tags = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0, offset = start + 2; i < count && offset + 6 <= bytes.Length; i++, offset += 6)
            tags.Add(Encoding.ASCII.GetString(bytes.Slice(offset, 4)));
        return string.Join(" ", tags);
    }

    private static string TableName(string key) => key switch
    {
        "BASE" => "基线", "CFF" => "CFF 轮廓", "CFF2" => "CFF2 轮廓", "DSIG" => "数字签名",
        "GDEF" => "字形定义", "GPOS" => "字形定位", "GSUB" => "字形替换", "LTSH" => "线性阈值",
        "MERG" => "合并信息", "OS/2" => "字重与度量", "VDMX" => "垂直设备度量", "VORG" => "垂直原点",
        "cmap" => "字符映射", "cvt" => "控制值", "fpgm" => "字体程序", "gasp" => "网格与抗锯齿",
        "glyf" => "TrueType 轮廓", "hdmx" => "水平设备度量", "head" => "字体头",
        "hhea" => "水平度量头", "hmtx" => "水平度量", "kern" => "字偶距", "loca" => "轮廓位置",
        "ltag" => "语言标签", "maxp" => "最大参数", "meta" => "元数据", "mort" => "字形变换",
        "name" => "命名", "post" => "PostScript 信息", "prep" => "预处理程序",
        "vhea" => "垂直度量头", "vmtx" => "垂直度量", "fvar" => "可变轴", "gvar" => "字形变化",
        "COLR" => "彩色字形", "CPAL" => "调色板", "STAT" => "样式属性", _ => "扩展表"
    };
}
