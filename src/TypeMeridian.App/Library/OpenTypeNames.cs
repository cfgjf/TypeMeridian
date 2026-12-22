using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using HB = HarfBuzzSharp;

namespace TypeMeridian.App;

internal static class OpenTypeNames
{
    // HarfBuzzSharp 的托管 Face 只公开了原始表。读取名称时复用同一个原生库的
    // 解码和语言匹配，避免假定所有字体都采用 Windows 的英文名称记录。
    [DllImport("libHarfBuzzSharp", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint hb_ot_name_get_utf16(nint face, uint id, nint language,
        ref uint size, [Out] char[]? text);

    [DllImport("libHarfBuzzSharp")]
    private static extern nint hb_ot_name_list_names(nint face, out uint count);

    public static string Read(HB.Face face, uint id, string language)
    {
        using var lang = new HB.Language(language);
        return Read(face, id, lang.Handle);
    }

    private static string Read(HB.Face face, uint id, nint language)
    {
        uint size = 0;
        uint length = hb_ot_name_get_utf16(face.Handle, id, language, ref size, null);
        if (length == 0)
            return "";
        size = length + 1; // HarfBuzz 按 UTF-16 码元计数，末尾另留一个终止符。
        var text = new char[size];
        hb_ot_name_get_utf16(face.Handle, id, language, ref size, text);
        return new string(text, 0, (int)size).Trim();
    }

    public static string Preferred(HB.Face face, uint id)
    {
        foreach (var language in new[] { "zh-CN", "zh-TW", "en" })
        {
            var name = Read(face, id, language);
            if (name.Length != 0)
                return name;
        }

        // hb_ot_name_entry_t 包含一个 32 位 ID、32 位保留字段和语言指针。
        var entries = hb_ot_name_list_names(face.Handle, out uint count);
        if (count == 0)
            return LegacyName(face, id);
        for (int i = 0; i < count; i++)
        {
            nint entry = entries + i * (8 + IntPtr.Size);
            if (Marshal.ReadInt32(entry) == id)
                return Read(face, id, Marshal.ReadIntPtr(entry, 8));
        }
        return "";
    }

    private static string LegacyName(HB.Face face, uint id)
    {
        // 老华康 GB 字体把每个 GB 字节写成两个字节的 00 xx，
        // name 表没有 Unicode 记录。此时按原字节还原名称和 PostScript 名。
        using var table = face.ReferenceTable(HB.Tag.Parse("name"));
        var data = table.AsSpan();
        if (data.Length < 6)
            return "";
        int count = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        int start = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        for (int i = 0; i < count && 6 + (i + 1) * 12 <= data.Length; i++)
        {
            var record = data.Slice(6 + i * 12, 12);
            if (BinaryPrimitives.ReadUInt32BigEndian(record) != 0x00030003 ||
                BinaryPrimitives.ReadUInt16BigEndian(record[6..]) != id)
                continue;
            int length = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
            int offset = start + BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
            if (offset + length > data.Length)
                break;
            var bytes = data.Slice(offset, length).ToArray().Where(b => b != 0).ToArray();
            return CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetString(bytes).Trim();
        }
        return "";
    }
}
