namespace TypeMeridian.Windows;

// 仅对输入裁图处理一次。候选始终使用字体自身的排版和字形。
internal static class Lettering
{
    public static List<GrayImage> Variants(GrayImage image, bool vertical)
    {
        var variants = new List<GrayImage> { image };
        var clean = image.WithoutBorderInk();
        if (clean != null && !ReferenceEquals(clean, image))
            variants.Add(clean);
        if (ClearMargins(image, vertical) is { } trimmed)
            variants.Add(trimmed);

        // 黑底白字或深色描边包围浅色笔画时，反相后从边界去掉亮背景。
        // 普通黑字里也有封闭的字腔，只有剩余笔画占据足够面积才参与比较。
        var light = image.Invert().WithoutBorderInk();
        if (light != null && light.Pixels.Count(v => v < 128) > light.Pixels.Length * 0.15)
            variants.Add(light);
        else
            light = null;

        var source = clean ?? image;
        double angle = AlignmentAngle(source);
        if (angle != 0)
        {
            variants.Add(Rotate(source, angle));
            if (light != null)
                variants.Add(Rotate(light, angle));
        }
        return variants;
    }

    // 分镜框线可能与笔画相连，直接按连通区域去背景会连字一起擦掉。
    // 在阅读方向的两端查找横跨裁图的线，并抑制边缘浅色网点对字距的影响。
    private static GrayImage? ClearMargins(GrayImage image, bool vertical)
    {
        int length = vertical ? image.Height : image.Width;
        int width = vertical ? image.Width : image.Height;
        int Index(int x, int y) => vertical ? x * width + y : y * length + x;
        int left = 0, right = length, pale = 0;
        int depth = Math.Min(length / 4, width / 4);
        for (int i = 0; i < depth; i++)
        {
            foreach (int x in new[] { i, length - 1 - i })
            {
                int dark = 0;
                for (int y = 0; y < width; y++)
                {
                    byte v = image.Pixels[Index(x, y)];
                    if (v < 160) dark++;
                    else if (v < 224) pale++;
                }
                if (dark < width * 0.95) continue;
                if (x == i) left = i + 1;
                else right = x;
            }
        }
        bool screen = pale > width * depth / 5;
        if (left == 0 && right == length && !screen)
            return null;
        var pixels = (byte[])image.Pixels.Clone();
        for (int x = 0; x < length; x++)
        for (int y = 0; y < width; y++)
        {
            int index = Index(x, y);
            if (x < left || x >= right || screen && pixels[index] >= 160)
                pixels[index] = 255;
        }
        return new GrayImage(image.Width, image.Height, pixels);
    }

    // 横竖笔画摆正后，墨迹在水平和垂直投影上更集中。两轴一起看，
    // 单个拟声字也能估计倾角，不依赖整条对白的基线。
    internal static double AlignmentAngle(GrayImage image, bool wholeImage = false, CancellationToken token = default)
    {
        int size = image.Width + image.Height;
        var horizontal = new double[2 * size + 2];
        var vertical = new double[2 * size + 2];
        // 整图先在缩略图上找主要行列方向。相邻投影的差分强调笔画边界，减弱大块底色。
        double Score(double[] bins)
        {
            if (!wholeImage) return bins.Sum(v => v * v);
            double sum = 0;
            for (int i = 2; i < bins.Length; i++)
            {
                double delta = bins[i] - bins[i - 2];
                sum += delta * delta;
            }
            return sum;
        }

        double Concentration(double radians)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(horizontal);
            Array.Clear(vertical);
            var (sin, cos) = Math.SinCos(radians);
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                double ink = 224 - image.Pixels[y * image.Width + x];
                if (ink <= 0) continue;
                Project(horizontal, size + cos * x - sin * y, ink);
                Project(vertical, size + sin * x + cos * y, ink);
            }
            return Score(horizontal) + Score(vertical);
        }

        // 近似直立时保留原图，避免为轻微的抗锯齿差异再采样。
        double baseline = Concentration(0);
        double best = wholeImage ? baseline : baseline * 1.02;
        double angle = 0;
        // 整行覆盖手动微调的范围，超过 45° 时横排和竖排的投影会相互混淆。
        int limit = wholeImage ? 45 : 15;
        for (int degrees = -limit; degrees <= limit; degrees++)
        {
            if (Math.Abs(degrees) < 2) continue;
            double radians = degrees * Math.PI / 180;
            double value = Concentration(radians);
            if (value <= best) continue;
            best = value;
            angle = radians;
        }
        if (wholeImage && angle != 0)
        {
            double center = angle;
            for (int i = -3; i <= 3; i++)
            {
                double radians = center + i * Math.PI / 720;
                double value = Concentration(radians);
                if (value <= best) continue;
                best = value;
                angle = radians;
            }
            if (best < baseline * 1.15 || Math.Abs(angle) >= limit * Math.PI / 180) return 0;
        }
        return angle;
    }

    private static void Project(double[] bins, double position, double ink)
    {
        int i = (int)position;
        double fraction = position - i;
        bins[i] += ink * (1 - fraction);
        bins[i + 1] += ink * fraction;
    }

    internal static GrayImage Rotate(GrayImage image, double radians, byte fill = 255, CancellationToken token = default)
    {
        var (sin, cos) = Math.SinCos(radians);
        int w = (int)Math.Ceiling(image.Width * Math.Abs(cos) + image.Height * Math.Abs(sin) - 1e-8);
        int h = (int)Math.Ceiling(image.Height * Math.Abs(cos) + image.Width * Math.Abs(sin) - 1e-8);
        var pixels = new byte[w * h];
        int Sample(int x, int y) => x >= 0 && x < image.Width && y >= 0 && y < image.Height
            ? image.Pixels[y * image.Width + x] : fill;

        // 以像素中心反向映射，双线性插值保留细笔画。
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (x == 0) token.ThrowIfCancellationRequested();
            double dx = x - (w - 1) / 2.0, dy = y - (h - 1) / 2.0;
            double u = dx * cos + dy * sin + (image.Width - 1) / 2.0;
            double v = dy * cos - dx * sin + (image.Height - 1) / 2.0;
            int i = (int)Math.Floor(u), j = (int)Math.Floor(v);
            double a = u - i, b = v - j;
            double top = Sample(i, j) * (1 - a) + Sample(i + 1, j) * a;
            double bottom = Sample(i, j + 1) * (1 - a) + Sample(i + 1, j + 1) * a;
            pixels[y * w + x] = (byte)Math.Round(top * (1 - b) + bottom * b);
        }
        return new GrayImage(w, h, pixels);
    }
}
