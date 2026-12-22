using System.Text;

namespace TypeMeridian.App;

internal sealed record CharacterSet(string Name, string Scope, int[] Codes)
{
    // 以字表中的区位顺序展开。只解码相应汉字区，避免把代码页中的扩展字符算进分母。
    public static readonly CharacterSet[] Standard =
    [
        new("GB 2312 一级汉字", "第 16–55 区的一级汉字", Decode(936, 0xB0A1, 0xD7F9)),
        new("GB 2312 二级汉字", "第 56–87 区的二级汉字", Decode(936, 0xD8A1, 0xF7FE)),
        new("Big5 常用汉字", "繁体常用字区 A440–C67E", Decode(950, 0xA440, 0xC67E)),
        new("JIS 一级汉字", "JIS X 0208 第 16–47 区", Decode(51932, 0xB0A1, 0xCFD3)),
        new("平假名", "U+3041–3096，含小假名", Range(0x3041, 0x3096)),
        new("片假名与长音符", "U+30A1–30FA 和 U+30FC", [.. Range(0x30A1, 0x30FA), 0x30FC]),
        new("英文字母与数字", "A–Z、a–z 和 0–9", [.. Range('A', 'Z'), .. Range('a', 'z'), .. Range('0', '9')]),
        new("常用标点", "墨衡选取的中日文标点", Unique("，。！？：；、…—～·「」『』“”‘’（）《》〈〉【】〔〕﹏‥・〜")),
        new("漫画符号", "墨衡选取的爱心、音符、星号与箭头等", Unique("♡♥❤❥♪♫♬♩★☆✦✧✩✪⚡※◎○●◯△▲▽▼□■◇◆×÷±∞←↑→↓↔⇒♂♀♠♣♦♤♧♢‼⁉")),
        new("CJK 基本区", "统一汉字 U+4E00–9FFF", Range(0x4E00, 0x9FFF)),
        new("CJK 扩展 A", "扩展汉字 U+3400–4DBF", Range(0x3400, 0x4DBF))
    ];

    private static int[] Range(int first, int last) => Enumerable.Range(first, last - first + 1).ToArray();

    private static int[] Decode(int codePage, int first, int last)
    {
        var bytes = new List<byte>();
        for (int high = first >> 8; high <= last >> 8; high++)
        {
            for (int low = first & 255; low <= 0xFE && ((high << 8) | low) <= last; low++)
            {
                // Big5 的尾字节分成 40–7E、A1–FE 两段。
                if (low is >= 0x7F and < 0xA1) continue;
                bytes.Add((byte)high);
                bytes.Add((byte)low);
            }
        }
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;
        return Unique(encoding.GetString(bytes.ToArray()));
    }

    // 译文中标点和空格都要检查。按 Unicode 码点去重，保留首次出现顺序。
    private static int[] Unique(string text) =>
        text.EnumerateRunes().Select(r => r.Value).Where(c => c is not ('\r' or '\n')).Distinct().ToArray();

    public static CharacterSet Translation(string text) => new("当前文字", "按不同码点统计，换行不计", Unique(text));

    public Coverage Measure(FontRecord face) => new(this, Codes.Where(c => !face.Supports(c)).ToArray());
}

internal sealed record Coverage(CharacterSet Set, int[] Missing)
{
    public int Total => Set.Codes.Length;
    public int Covered => Total - Missing.Length;
    public double Ratio => Total == 0 ? 0 : (double)Covered / Total;
    public bool Complete => Missing.Length == 0;
    // 未覆盖最后一个码点时，即使四舍五入也不能报 100%。
    public string Percentage => Ratio switch
    {
        0 => "0%", 1 => "100%", >= 0.9995 => ">99.9%", < 0.0005 => "<0.1%", _ => $"{Ratio * 100:0.0}%"
    };
}
