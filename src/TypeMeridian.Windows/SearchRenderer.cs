using System.Buffers;
using FreeTypeSharp;
using static FreeTypeSharp.FT;
using static FreeTypeSharp.FT_LOAD;
using HB = HarfBuzzSharp;

namespace TypeMeridian.Windows;

// 每个检索线程独占排版和绘制缓冲，只在计算当前候选时持有字体映射。
internal sealed unsafe class SearchRenderer : IDisposable
{
    private readonly Fonts fonts = new();
    private FT_LibraryRec_* library;
    private readonly ArrayBufferWriter<byte> masks = new();
    private readonly List<Glyph> glyphs = [];
    private readonly record struct Glyph(int X, int Y, int Width, int Height, int Offset);

    public SearchRenderer()
    {
        FT_LibraryRec_* instance;
        if (FT_Init_FreeType(&instance) == 0) library = instance;
    }

    // 匹配按原排向绘制连续正文，结果页按列绘制单字。两者共用字面与光栅化方式。
    public GrayImage[] RenderBatch(string path, int index, string[] texts, bool vertical, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (library != null && !(vertical && texts.Any(Fonts.HasLatinWord)) &&
            TryRender(path, index, texts, vertical, token) is { } images)
            return images;

        // 竖排西文整词旋转、旧式中文字符映射和不支持的位图仍由原有路径处理。
        var face = fonts.OpenFace(path, index);
        var fallback = new GrayImage[texts.Length];
        for (int i = 0; i < texts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            fallback[i] = fonts.Render(face, texts[i], vertical);
        }
        return fallback;
    }

    private GrayImage[]? TryRender(string path, int index, string[] texts, bool vertical, CancellationToken token)
    {
        // HarfBuzz 和 FreeType 读取同一份只读映射、同一集合序号，所有正文段共用这个字面。
        using var blob = Fonts.OpenFont(path);
        fixed (byte* data = blob.AsSpan())
        {
            FT_FaceRec_* face;
            if (FT_New_Memory_Face(library, data, blob.Length, index, &face) != 0) return null;
            try
            {
                if (FT_Set_Pixel_Sizes(face, 0, (uint)Fonts.EmSize) != 0) return null;
                using var hbFace = new HB.Face(blob, index);
                using var font = new HB.Font(hbFace);
                font.SetFunctionsOpenType();
                double scale = Fonts.EmSize / hbFace.UnitsPerEm;
                var images = new GrayImage[texts.Length];
                for (int i = 0; i < texts.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var image = Render(face, fonts.Shape(font, texts[i], vertical), scale);
                    if (image == null) return null;
                    images[i] = image;
                }
                return images;
            }
            finally { FT_Done_Face(face); }
        }
    }

    private GrayImage? Render(FT_FaceRec_* face, HB.Buffer buffer, double scale)
    {
        masks.ResetWrittenCount();
        glyphs.Clear();
        var indices = buffer.GetGlyphInfoSpan();
        var positions = buffer.GetGlyphPositionSpan();
        int penX = 0, penY = 0;
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        for (int i = 0; i < indices.Length; i++)
        {
            uint glyph = indices[i].Codepoint;
            if (glyph == 0) return null;
            var p = positions[i];
            // 笔尖累计使用字体设计单位。交给 FreeType 的平移只含小数部分，单位为 1/64 像素。
            int x = (int)Math.Round((penX + p.XOffset) * scale * 64);
            int y = (int)Math.Round((penY + p.YOffset) * scale * 64);
            penX += p.XAdvance;
            penY += p.YAdvance;
            var delta = new FT_Vector_ { x = x & 63, y = y & 63 };
            FT_Set_Transform(face, null, &delta);
            if (FT_Load_Glyph(face, glyph, FT_LOAD_RENDER | FT_LOAD_NO_HINTING | FT_LOAD_NO_BITMAP) != 0)
                return null;

            var slot = face->glyph;
            var bitmap = slot->bitmap;
            if (bitmap.width == 0 || bitmap.rows == 0) continue;
            if (bitmap.pixel_mode != FT_Pixel_Mode_.FT_PIXEL_MODE_GRAY || bitmap.num_grays != 256)
                return null;
            int width = (int)bitmap.width, height = (int)bitmap.rows;
            // 字形坐标向上为正，灰度图行号向下递增。下次加载会覆盖当前字形槽。
            int x0 = (x >> 6) + slot->bitmap_left;
            int y0 = -(y >> 6) - slot->bitmap_top;
            left = Math.Min(left, x0);
            top = Math.Min(top, y0);
            right = Math.Max(right, x0 + width);
            bottom = Math.Max(bottom, y0 + height);
            glyphs.Add(new Glyph(x0, y0, width, height, masks.WrittenCount));
            var target = masks.GetSpan(width * height);
            for (int row = 0; row < height; row++)
                new ReadOnlySpan<byte>(bitmap.buffer + row * bitmap.pitch, width).CopyTo(target[(row * width)..]);
            masks.Advance(width * height);
        }
        if (glyphs.Count == 0) return null;

        int stride = right - left;
        var pixels = new byte[stride * (bottom - top)];
        Array.Fill(pixels, (byte)255);
        // 逐字形覆盖白底，重叠处保留已经绘制的笔画。
        foreach (var glyph in glyphs)
        {
            var mask = masks.WrittenSpan[glyph.Offset..];
            for (int row = 0; row < glyph.Height; row++)
            {
                int start = (glyph.Y - top + row) * stride + glyph.X - left;
                for (int col = 0; col < glyph.Width; col++)
                {
                    int alpha = mask[row * glyph.Width + col];
                    pixels[start + col] = (byte)((pixels[start + col] * (255 - alpha) + 127) / 255);
                }
            }
        }
        return new GrayImage(stride, bottom - top, pixels);
    }

    public void Dispose()
    {
        if (library != null) FT_Done_FreeType(library);
        library = null;
        fonts.Dispose();
    }
}
