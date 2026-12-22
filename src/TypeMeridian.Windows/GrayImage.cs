using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TypeMeridian.Windows;

// 灰度按行存放，0 为黑，255 为白。透明区域合成到白底。
internal sealed record GrayImage(int Width, int Height, byte[] Pixels)
{
    public static GrayImage Load(string path)
    {
        using var file = File.OpenRead(path);
        var frame = BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return FromBitmap(frame);
    }

    public static GrayImage FromBitmap(BitmapSource frame)
    {
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        var pixels = new byte[width * height];
        var bgra = new byte[pixels.Length * 4];
        bitmap.CopyPixels(bgra, width * 4, 0);
        for (int i = 0; i < pixels.Length; i++)
        {
            int p = i * 4;
            int gray = (29 * bgra[p] + 150 * bgra[p + 1] + 77 * bgra[p + 2]) >> 8;
            pixels[i] = (byte)(gray + 255 - bgra[p + 3]);
        }
        return new GrayImage(width, height, pixels);
    }

    public BitmapSource Bitmap() => BitmapSource.Create(Width, Height, 96, 96,
        PixelFormats.Gray8, null, Pixels, Width);

    public GrayImage Invert()
    {
        var pixels = new byte[Pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(255 - Pixels[i]);
        return new GrayImage(Width, Height, pixels);
    }

    // 框外对白的白色描边会隔开文字和画面。从裁图四边向内清除连通背景，
    // 原图仍参与匹配，避免紧贴裁剪边界的笔画被当成背景。
    public GrayImage? WithoutBorderInk()
    {
        var stack = new Stack<int>();
        var copy = (byte[])Pixels.Clone();
        void Visit(int i)
        {
            if (copy[i] >= 224)
                return;
            copy[i] = 255;
            stack.Push(i);
        }

        for (int x = 0; x < Width; x++)
        {
            Visit(x);
            Visit(copy.Length - Width + x);
        }
        for (int y = 0; y < Height; y++)
        {
            Visit(y * Width);
            Visit((y + 1) * Width - 1);
        }
        if (stack.Count == 0)
            return this;
        while (stack.TryPop(out int i))
        {
            if (i % Width != 0) Visit(i - 1);
            if (i % Width != Width - 1) Visit(i + 1);
            if (i >= Width) Visit(i - Width);
            if (i < copy.Length - Width) Visit(i + Width);
        }
        return copy.Any(v => v < 224) ? new GrayImage(Width, Height, copy) : null;
    }
}
