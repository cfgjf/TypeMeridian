using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal static class LetterSuggestions
{
    internal const char Missing = '□';

    internal static string Recognize(Letter[] letters, CancellationToken token)
    {
        if (letters.Length == 0) return "";
        token.ThrowIfCancellationRequested();
        using var chinese = WindowsOcr.TryCreate("zh-Hans-CN");
        using var japanese = WindowsOcr.TryCreate("ja");
        using var english = chinese == null && japanese == null ? WindowsOcr.TryCreate("en-US") : null;
        var engine = chinese ?? japanese ?? english;
        if (engine == null) return "";

        // 单字或短词常被系统当成噪点。前后各放一个已知字作为定位，两个边界
        // 和中间字数都核对成功才采纳，避免漏识一个字后整排错位。
        var marks = english == null ? Bookends.Value : null;
        Rune[]? Read(WindowsOcr reader, Letter[] input, int size)
        {
            var row = marks == null ? input : [marks.Value.Left, .. input, marks.Value.Right];
            var text = reader.Read(Compose(row, size), token);
            var chars = text.EnumerateRunes().Where(Rune.IsLetterOrDigit).ToArray();
            if (chars.Length != row.Length) return null;
            if (marks == null) return chars;
            return chars[0].Value == '文' && chars[^1].Value == '字' ? chars[1..^1] : null;
        }

        var guess = Read(engine, letters, 40);
        if (chinese != null && japanese != null)
        {
            var ja = Read(japanese, letters, 40);
            if (ja != null)
            {
                // 日文引擎补假名，保留中文引擎识别的简体正文。
                if (guess == null) guess = ja;
                else if (ja.Count(IsKana) >= 2 || letters.Length == 1)
                    for (int i = 0; i < ja.Length; i++)
                        if (IsKana(ja[i])) guess[i] = ja[i];
            }
        }
        if (guess != null) return string.Concat(guess);

        // 逐格重试，认不出的格子留占位符。即使只认出末尾几个字也能按原编号修改。
        var result = new StringBuilder();
        foreach (var letter in letters)
        {
            token.ThrowIfCancellationRequested();
            var single = Read(engine, [letter], 36);
            result.Append(single == null ? Missing.ToString() : single[0].ToString());
        }
        var suggestion = result.ToString();
        return suggestion.Trim(Missing).Length == 0 ? "" : suggestion;
    }

    private static bool IsKana(Rune value) => value.Value is >= 0x3041 and <= 0x30ff;

    private static readonly Lazy<(Letter Left, Letter Right)?> Bookends = new(() =>
    {
        var path = Path.Combine(Sources.SystemPath, "msyh.ttc");
        if (!File.Exists(path)) return null;
        try
        {
            using var fonts = new TypeMeridian.Windows.Fonts();
            var face = fonts.OpenFace(path, 0);
            return (new Letter(0, "", fonts.Preview(face, "文")), new Letter(0, "", fonts.Preview(face, "字")));
        }
        catch (Exception ex) when (ImageSearch.Unreadable(ex)) { return null; }
    });

    // 按用户选择的顺序在内存中排成一行。保留单字的宽高比，四周留白以免识字时截断笔画。
    internal static GrayImage Compose(IReadOnlyList<Letter> letters, int size)
    {
        int cell = size + size / 6;
        int width = cell * letters.Count + size / 2, height = size * 3 / 2;
        var pixels = new byte[width * height];
        Array.Fill(pixels, (byte)255);
        for (int i = 0; i < letters.Count; i++)
        {
            var src = letters[i].Picture;
            double scale = (double)size / Math.Max(src.PixelWidth, src.PixelHeight);
            var image = GrayImage.FromBitmap(new TransformedBitmap(src, new ScaleTransform(scale, scale)));
            image = ImageSearch.Contrast(image) ?? image;
            int w = image.Width, h = image.Height;
            // 笔画粗时全图可能以墨色为主，优先从框的外沿判断反白。
            long rim = 0;
            for (int x = 0; x < w; x++) rim += image.Pixels[x] + image.Pixels[(h - 1) * w + x];
            for (int y = 0; y < h; y++) rim += image.Pixels[y * w] + image.Pixels[(y + 1) * w - 1];
            if (rim < 2L * (w + h) * 128) image = image.Invert();
            int start = (height - h) / 2 * width + size / 4 + i * cell + (cell - w) / 2;
            for (int y = 0; y < h; y++)
                Array.Copy(image.Pixels, y * w, pixels, start + y * width, w);
        }
        return new GrayImage(width, height, pixels);
    }
}
