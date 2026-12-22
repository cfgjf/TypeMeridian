using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HB = HarfBuzzSharp;

namespace TypeMeridian.Windows;

internal sealed record Face(string Path, int Index, string Family, string Style)
{
    internal required GlyphTypeface Typeface { get; init; }
}

internal sealed class Fonts : IDisposable
{
    internal const double EmSize = 64;
    private static readonly Regex LatinWord = new("([A-Za-z]{2,})");
    private readonly HB.Buffer buffer = new();
    private readonly HB.Language language = new("zh-Hans");

    internal static HB.Blob OpenFont(string path)
    {
        // 中文字体常有数十 MB。按需读取原文件中的表，避免每次塑形都把整份字体读入内存。
        using var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0,
            MemoryMappedFileAccess.Read);
        var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        // 视图从文件的第 0 字节开始。HarfBuzz 释放最后一个引用时再解除映射，
        // 构造函数接收的回调会在此之前保持 view 存活。
        return new HB.Blob(view.SafeMemoryMappedViewHandle.DangerousGetHandle(),
            checked((int)view.Capacity), HB.MemoryMode.ReadOnly, view.Dispose);
    }

    public IEnumerable<Face> ReadFile(string path)
    {
        path = Path.GetFullPath(path);
        using var blob = OpenFont(path);
        int count = blob.FaceCount;
        if (count == 0)
            throw new InvalidDataException($"无法读取字体文件 {path}");

        for (int index = 0; index < count; index++)
            yield return OpenFace(path, index);
    }

    public Face OpenFace(string path, int index, string? family = null, string? style = null)
    {
        // WPF 用文件 URI 的片段指定集合中的字面，序号与 HarfBuzz 同为从 0 开始。
        string fileUri = new Uri(path).AbsoluteUri;
        GlyphTypeface typeface;
        try
        {
            typeface = new GlyphTypeface(new Uri($"{fileUri}#{index}"));
        }
        catch (NullReferenceException ex)
        {
            // 系统目录内的部分未注册文件会让 WPF 在 FontFaceLayoutInfo 内部抛空引用。
            throw new InvalidDataException($"WPF 无法加载字面 #{index} 的字符映射", ex);
        }
        family ??= Name(typeface.FamilyNames, Path.GetFileNameWithoutExtension(path));
        style ??= Name(typeface.FaceNames, typeface.Weight.ToString());
        return new Face(path, index, family, style) { Typeface = typeface };
    }

    private static string Name(IDictionary<CultureInfo, string> names, string fallback)
    {
        foreach (string locale in new[] { "zh-CN", "zh-TW", "en-US" })
            if (names.TryGetValue(CultureInfo.GetCultureInfo(locale), out string? name) &&
                !string.IsNullOrWhiteSpace(name))
                return name;

        return names.Values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? fallback;
    }

    public string Missing(Face face, string text)
    {
        // 按码点检查该字面自身的映射。字形 0 是 .notdef，不能算覆盖。
        var map = face.Typeface.CharacterToGlyphMap;
        var missing = new StringBuilder();
        foreach (var rune in text.EnumerateRunes().Distinct())
            if (!map.TryGetValue(rune.Value, out ushort id) || id == 0)
                missing.Append(rune.ToString());
        return missing.ToString();
    }

    internal static bool HasLatinWord(string text) => LatinWord.IsMatch(text);

    // 缓冲区由当前工作线程复用，返回的字形和位置只在下一次塑形前有效。
    internal HB.Buffer Shape(HB.Font font, string text, bool vertical)
    {
        buffer.Reset();
        buffer.AddUtf16(text);
        buffer.Direction = vertical ? HB.Direction.TopToBottom : HB.Direction.LeftToRight;
        buffer.Language = language;
        buffer.GuessSegmentProperties();
        font.Shape(buffer);
        return buffer;
    }

    private static bool WindowsGlyph(HB.Font font, object data, uint codepoint, out uint glyph)
    {
        var map = (IDictionary<int, ushort>)data;
        map.TryGetValue((int)codepoint, out ushort id);
        glyph = id;
        return id != 0;
    }

    public GrayImage Render(Face face, string text, bool vertical)
    {
        using var blob = OpenFont(face.Path);
        using var hbFace = new HB.Face(blob, face.Index);
        using var font = new HB.Font(hbFace);
        font.SetFunctionsOpenType();

        // 竖排中的连续西文按一个横排单词塑形，整词顺时针转 90°。
        // 单个字母和漫画标点仍交给字体本身的竖排特性。
        double scale = EmSize / hbFace.UnitsPerEm;
        if (!vertical || !HasLatinWord(text))
        {
            var run = ShapeRun(face, font, text, vertical, scale, out _);
            return Rasterize(run.ComputeInkBoundingBox(), context => context.DrawGlyphRun(Brushes.Black, run));
        }

        var mixed = new DrawingGroup();
        using (var context = mixed.Open())
        {
            double y = 0;
            var parts = LatinWord.Split(text);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                bool sideways = i % 2 == 1;
                var run = ShapeRun(face, font, parts[i], !sideways, scale, out double length);
                var bounds = run.ComputeInkBoundingBox();
                double center = bounds.IsEmpty ? 0 : bounds.Y + bounds.Height / 2;
                var transform = sideways ? new Matrix(0, 1, -1, 0, center, y) : new Matrix(1, 0, 0, 1, 0, y);
                context.PushTransform(new MatrixTransform(transform));
                context.DrawGlyphRun(Brushes.Black, run);
                context.Pop();
                y += length;
            }
        }
        return Rasterize(mixed.Bounds, context => context.DrawDrawing(mixed));
    }

    // 列表预览仍展示有字形的部分。用轮廓方框标出缺字，不改变检索时的严格过滤。
    public BitmapSource Preview(Face face, string text, double em = EmSize)
    {
        using var blob = OpenFont(face.Path);
        using var hbFace = new HB.Face(blob, face.Index);
        using var font = new HB.Font(hbFace);
        font.SetFunctionsOpenType();
        var gaps = new List<Rect>();
        var run = ShapeRun(face, font, text, false, em / hbFace.UnitsPerEm, out _, gaps, em);
        Rect bounds = run.ComputeInkBoundingBox();
        foreach (var gap in gaps)
            bounds.Union(gap);
        var pixels = Draw(bounds, dc =>
        {
            dc.DrawGlyphRun(Brushes.Black, run);
            foreach (var gap in gaps)
                dc.DrawRectangle(null, new Pen(Brushes.Black, 2), gap);
        });
        pixels.Freeze();
        return pixels;
    }

    private GlyphRun ShapeRun(Face face, HB.Font font, string text, bool vertical, double scale,
        out double length, List<Rect>? gaps = null, double em = EmSize)
    {
        Shape(font, text, vertical);
        foreach (var glyph in buffer.GetGlyphInfoSpan())
        {
            if (glyph.Codepoint != 0)
                continue;

            // 部分华康、文鼎字体仅有旧式 GB 字符映射。只改用 WPF 从同一字面
            // 解析的字形序号，字距、竖排替换等仍由原字体提供，不借用系统字体。
            using var mapping = new HB.FontFunctions();
            mapping.SetNominalGlyphDelegate(WindowsGlyph);
            using var mapped = new HB.Font(font);
            mapped.SetFontFunctions(mapping, face.Typeface.CharacterToGlyphMap);
            Shape(mapped, text, vertical);
            break;
        }

        var glyphs = buffer.GetGlyphInfoSpan();
        var positions = buffer.GetGlyphPositionSpan();
        var indices = new ushort[glyphs.Length];
        var advances = new double[glyphs.Length];
        var offsets = new Point[glyphs.Length];

        // HarfBuzz 的位置以字体设计单位表示。GlyphRun 只累计水平进距，
        // 竖排需手动累计 Y 进距，两者的字形偏移均以向上为正。
        double x = 0, y = 0;
        for (int i = 0; i < glyphs.Length; i++)
        {
            indices[i] = checked((ushort)glyphs[i].Codepoint);
            if (indices[i] == 0 && gaps == null)
                throw new InvalidDataException($"排版后出现缺字 {face.Family} {face.Style}");
            var p = positions[i];
            advances[i] = p.XAdvance * scale;
            if (indices[i] == 0 && gaps != null)
            {
                face.Typeface.CharacterToGlyphMap.TryGetValue(' ', out indices[i]);
                advances[i] = em;
                gaps.Add(new Rect(x + em * .14, -em * .72, em * .72, em * .72));
            }
            offsets[i] = new Point(p.XOffset * scale, y + p.YOffset * scale);
            y += p.YAdvance * scale;
            x += advances[i];
        }

        length = vertical ? -y : x;
        return new GlyphRun(face.Typeface, 0, false, em, 1, indices, new Point(),
            advances, offsets, null, null, null, null, null);
    }

    private static RenderTargetBitmap Draw(Rect bounds, Action<DrawingContext> draw)
    {
        if (bounds.IsEmpty)
            throw new InvalidDataException("字面未绘制出可见文字");
        bounds.Inflate(2, 2);
        int width = (int)Math.Ceiling(bounds.Width);
        int height = (int)Math.Ceiling(bounds.Height);
        var visual = new DrawingVisual();
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new TranslateTransform(-bounds.X, -bounds.Y));
            draw(context);
            context.Pop();
        }

        // 96 DPI 下一个 WPF 逻辑单位对应一个像素，透明底的 Alpha 表示笔画覆盖率。
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static GrayImage Rasterize(Rect bounds, Action<DrawingContext> draw)
    {
        var bitmap = Draw(bounds, draw);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        var pixels = new byte[width * height];
        var bgra = new byte[pixels.Length * 4];
        bitmap.CopyPixels(bgra, width * 4, 0);
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(255 - bgra[i * 4 + 3]);
        return new GrayImage(width, height, pixels);
    }

    public void Dispose()
    {
        buffer.Dispose();
        language.Dispose();
    }
}
