using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TinyPinyin;
using TypeMeridian.Windows;
using HB = HarfBuzzSharp;

namespace TypeMeridian.App;

internal static class FontReader
{
    public static IEnumerable<FontRecord> ReadFile(Fonts fonts, FileInfo file, CancellationToken cancellation)
    {
        using var blob = Fonts.OpenFont(file.FullName);
        int count = blob.FaceCount;
        if (count == 0)
            throw new InvalidDataException("没有可读字面");
        for (int index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            using var face = new HB.Face(blob, index);
            var original = fonts.OpenFace(file.FullName, index);
            yield return ReadFace(file, count, face, original);
        }
    }

    private static FontRecord ReadFace(FileInfo file, int count, HB.Face face, Face original)
    {
        string Name(uint id) => OpenTypeNames.Preferred(face, id);
        string English(uint id) => OpenTypeNames.Read(face, id, "en");

        // 排印家族允许多于四种样式；旧式家族名常直接带有字重，仍要能按它搜索。
        string typographic = Name(16);
        string family = First(typographic, Name(1), original.Family);
        string style = First(Name(17), Name(2), original.Style);
        string postScript = First(English(6), Name(6));
        using var table = face.ReferenceTable(HB.Tag.Parse("OS/2"));
        var os2 = table.AsSpan();
        int weight = os2.Length >= 6 ? BinaryPrimitives.ReadUInt16BigEndian(os2[4..]) :
            original.Typeface.Weight.ToOpenTypeWeight();
        string vendorCode = os2.Length >= 62 ? Encoding.ASCII.GetString(os2.Slice(58, 4)).Trim(' ', '\0') : "";
        string vendor = First(Name(8), vendorCode);
        // Regular 可能只有 ID 1，Light 使用 ID 16，同一套漫画字体还可能混用多个厂商码。
        // 统一按解析后的家族名组织列表，同名样式在选单内另列厂商与来源。
        string familyKey = family.ToUpperInvariant();
        string search = SearchTerms(family, style, original.Family, original.Style, Name(1), Name(4),
            English(16), English(17), English(1), English(2), English(4), postScript, file.Name);
        var (coverage, mapped) = ReadCoverage(face, original);
        return new FontRecord(file.FullName, original.Index, file.LastWriteTimeUtc.Ticks, file.Length, count,
            family, style, postScript, vendor, Name(5), familyKey, search, weight, face.GlyphCount, mapped)
            { Coverage = coverage };
    }

    private static string First(params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        return "";
    }

    private static string SearchTerms(params string[] names)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (name.Length == 0 || !terms.Add(name) || !name.Any(PinyinHelper.IsChinese))
                continue;
            // 搜索「工具箱宋体」时忽略名称中的方括号等装饰。
            var compact = string.Concat(name.Where(char.IsLetterOrDigit));
            terms.Add(compact);
            terms.Add(PinyinHelper.GetPinyin(compact, ""));
            terms.Add(PinyinHelper.GetPinyinInitials(compact));
        }
        return string.Join('\n', terms);
    }

    [DllImport("libHarfBuzzSharp")] private static extern nint hb_set_create();
    [DllImport("libHarfBuzzSharp")] private static extern void hb_set_destroy(nint set);
    [DllImport("libHarfBuzzSharp")] private static extern void hb_face_collect_unicodes(nint face, nint set);
    [DllImport("libHarfBuzzSharp")] private static extern uint hb_set_get_max(nint set);
    [DllImport("libHarfBuzzSharp")] private static extern int hb_set_next_range(nint set, ref uint first, ref uint last);

    private static (byte[] Bits, int Count) ReadCoverage(HB.Face face, Face original)
    {
        // HarfBuzz 按连续区间取回整个 Unicode 映射，包括补充平面的汉字。
        nint set = hb_set_create();
        try
        {
            hb_face_collect_unicodes(face.Handle, set);
            uint max = hb_set_get_max(set);
            if (max == uint.MaxValue)
                return LegacyCoverage(original);

            var bits = new byte[(max >> 3) + 1];
            uint first = uint.MaxValue, last = uint.MaxValue;
            int count = 0;
            while (hb_set_next_range(set, ref first, ref last) != 0)
            {
                count += (int)(last - first + 1);
                for (uint code = first; code <= last; code++)
                    bits[code >> 3] |= (byte)(1 << ((int)code & 7));
            }
            return (bits, count);
        }
        finally
        {
            hb_set_destroy(set);
        }
    }

    private static (byte[] Bits, int Count) LegacyCoverage(Face face)
    {
        // 旧 GB 字面没有 Unicode 子表，沿用渲染时同一字面的 Windows 字符映射。
        var bits = new byte[65536 / 8];
        int count = 0;
        foreach (var (code, glyph) in face.Typeface.CharacterToGlyphMap)
        {
            if (glyph == 0)
                continue;
            bits[code >> 3] |= (byte)(1 << (code & 7));
            count++;
        }
        return (bits, count);
    }
}
