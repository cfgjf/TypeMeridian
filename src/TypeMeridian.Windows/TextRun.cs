using System.IO;
using System.Text;

namespace TypeMeridian.Windows;

// 每段只含连续的正文。标点影响分段位置，不参与字符覆盖和相似度计算。
internal sealed record TextRun(string Text, int Count, Matching.Line[] References)
{
    internal static double[] Advances(Rune[] characters, bool vertical)
    {
        var advance = new double[characters.Length + 1];
        for (int i = 0; i < characters.Length; i++)
        {
            // 竖排中单个半角问号通常独占一格，连续的「!?」「！！」「~~」常合排一格。
            // 只估计分隔符的占位，不比较它们的字形。
            if (vertical && i + 1 < characters.Length &&
                PairedMark(characters[i]) && PairedMark(characters[i + 1]))
            {
                advance[i + 1] = advance[i] + 0.5;
                advance[i + 2] = advance[i] + 1;
                i++;
                continue;
            }
            // 按墨迹在裁图中的占宽估计分界。横排行尾的全角标点通常没有右侧留白。
            var c = characters[i];
            bool narrow = c.IsAscii && (!vertical || char.IsAsciiLetter((char)c.Value))
                || c.Value is '「' or '」' or '『' or '』' or '“' or '”' or '‘' or '’'
                || (i == characters.Length - 1 && NarrowEnd(c, vertical));
            advance[i + 1] = advance[i] + (narrow ? 0.5 : 1);
        }

        return advance;
    }

    public static List<TextRun> Extract(string text, GrayImage image, bool vertical)
    {
        var characters = text.EnumerateRunes().ToArray();
        var advance = Advances(characters, vertical);
        var variants = Lettering.Variants(image, vertical);
        var runs = new List<TextRun>();
        for (int i = 0; i < characters.Length;)
        {
            if (!Rune.IsLetterOrDigit(characters[i]))
            {
                i++;
                continue;
            }
            int start = i;
            var body = new StringBuilder();
            while (i < characters.Length && Rune.IsLetterOrDigit(characters[i]))
                body.Append(characters[i++].ToString());

            var references = variants.Select(input => Matching.Prepare(input, vertical,
                    advance[start] / advance[^1], advance[i] / advance[^1]))
                .OfType<Matching.Line>().ToArray();
            if (references.Length == 0)
                throw new ArgumentException("未能分离正文，请缩小裁图范围或核对原文。");
            runs.Add(new TextRun(body.ToString(), i - start, references));
        }
        if (runs.Count == 0)
            throw new ArgumentException("请框选至少一个汉字、假名、字母或数字。");
        return runs;
    }

    private static bool PairedMark(Rune c) => c.Value is '!' or '?' or '~' or '！' or '？' or '～';

    // 裁图末尾的小圆点、逗号只剩半格，省略号和破折号的墨迹则横跨整格。
    private static bool NarrowEnd(Rune c, bool vertical) =>
        c.Value is '。' or '，' or '、' ||
        (!vertical && Rune.IsPunctuation(c) && c.Value is not ('…' or '—'));

    public double Distance(Matching.Line? candidate)
    {
        if (candidate is null)
            throw new InvalidDataException("字面未绘制出可见文字");
        return References.Min(reference => Matching.Distance(reference, candidate));
    }
}
