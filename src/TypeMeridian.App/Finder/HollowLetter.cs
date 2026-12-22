using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal static class HollowLetter
{
    internal static GrayImage? TryExtract(GrayImage image)
    {
        // 原图的浅色区域包含字芯、字腔和外部底色。先取反并二值化，
        // 防止抗锯齿令极细的黑色描边在连通分析中断开。
        var pixels = new byte[image.Pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = image.Pixels[i] >= 128 ? (byte)0 : (byte)255;
        var interior = new GrayImage(image.Width, image.Height, pixels).WithoutBorderInk();
        if (interior == null) return null;
        int left = image.Width, top = image.Height, right = -1, bottom = -1, count = 0;
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            if (interior.Pixels[y * image.Width + x] != 0) continue;
            count++;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        // 普通字内部的留白通常只占局部。命中时新增参考，保留原参考。
        return count >= pixels.Length * .25 && right - left + 1 >= image.Width * .75
            && bottom - top + 1 >= image.Height * .75 ? interior : null;
    }
}
