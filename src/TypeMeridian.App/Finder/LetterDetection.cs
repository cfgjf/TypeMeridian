using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal static class LetterDetection
{
    private const int Limit = 256;

    internal static (Int32Rect[] Boxes, BitmapSource? Overlay) Detect(BitmapSource image, bool vertical, bool fine, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var gray = GrayImage.FromBitmap(image);
        int width = vertical ? gray.Height : gray.Width;
        int height = vertical ? gray.Width : gray.Height;
        var ink = Mask(gray, vertical, width, height, fine, token, out bool reverse);
        var rows = new int[height];
        for (int y = 0; y < height; y++)
        {
            rows[y] = ink.AsSpan(y * width, width).Count((byte)1);
            // 横贯整行的细线常来自底纹。仅保留上下都有笔画的交叉处。
            if (width > 2 * height && rows[y] > width * .96 && y > 0 && y + 1 < height)
                for (int x = 0; x < width; x++)
                    ink[y * width + x] = (byte)(ink[(y - 1) * width + x] & ink[(y + 1) * width + x]);
        }

        var boxes = new List<Int32Rect>();
        foreach (var line in Runs(rows, 1))
        {
            token.ThrowIfCancellationRequested();
            if (fine)
                Components(ink, width, line, boxes, token);
            else
                Letters(ink, width, line, boxes, token);
            if (boxes.Count >= Limit) break;
        }
        if (boxes.Count == 0) return ([], null);
        // 复用拆分的墨迹，不再猜测哪个像素是笔画。索引色覆盖层每像素只占 1 字节，
        // 0 压低框外对比度，1 提亮框内纸面，2 加深笔画。反白图交换明暗。
        var indices = new byte[ink.Length];
        foreach (var box in boxes)
        for (int y = box.Y; y < box.Y + box.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = box.X; x < box.X + box.Width; x++)
            {
                int at = vertical ? x * height + height - 1 - y : y * width + x;
                indices[at] = ink[y * width + x] == 0 ? (byte)1 : (byte)2;
            }
        }
        var dark = Color.FromArgb(142, 8, 21, 24);
        var light = Color.FromArgb(144, 251, 255, 254);
        var palette = new BitmapPalette([Color.FromArgb(78, 65, 81, 82), reverse ? dark : light, reverse ? light : dark]);
        var overlay = BitmapSource.Create(gray.Width, gray.Height, 96, 96, PixelFormats.Indexed8, palette, indices, gray.Width);
        overlay.Freeze();
        var regions = vertical ? boxes.Select(b => new Int32Rect(height - b.Y - b.Height, b.X, b.Height, b.Width)).ToArray()
                               : boxes.ToArray();
        return (regions, overlay);
    }

    private static byte[] Mask(GrayImage gray, bool vertical, int width, int height, bool fine, CancellationToken token,
        out bool reverse)
    {
        var ink = new byte[width * height];
        int low = gray.Pixels.Min(), high = gray.Pixels.Max();
        reverse = gray.Pixels.Average(v => (double)v) < (low + high) * .5;
        if (high - low < 12) return ink;
        if (reverse)
        {
            gray = gray.Invert();
            (low, high) = (255 - high, 255 - low);
        }

        double range = high - low;
        bool strong = range > 140 && gray.Pixels.Count(p => p < low + range * .05) > ink.Length / 30;

        // 每个小块参考周围一圈的局部明暗范围，跟随渐变底色，平坦区域不提取噪声。
        const int tile = 12;
        int across = (width + tile - 1) / tile, down = (height + tile - 1) / tile;
        var dark = new byte[across * down];
        var light = new byte[dark.Length];
        Array.Fill(dark, byte.MaxValue);
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                // x 沿阅读方向，y 沿换行方向。竖排从右边一列开始。
                byte p = gray.Pixels[vertical ? x * height + height - 1 - y : y * width + x];
                ink[y * width + x] = p;
                int k = y / tile * across + x / tile;
                dark[k] = Math.Min(dark[k], p);
                light[k] = Math.Max(light[k], p);
            }
        }
        for (int r = 0; r < down; r++)
        for (int c = 0; c < across; c++)
        {
            token.ThrowIfCancellationRequested();
            byte a = 255, b = 0;
            for (int i = Math.Max(0, r - 1); i <= Math.Min(down - 1, r + 1); i++)
            for (int j = Math.Max(0, c - 1); j <= Math.Min(across - 1, c + 1); j++)
            {
                a = Math.Min(a, dark[i * across + j]);
                b = Math.Max(b, light[i * across + j]);
            }
            double threshold = b - Math.Max(range * .26, (b - a) * (fine ? .70 : .46));
            double core = b - Math.Max(range * (strong ? .65 : .30), (b - a) * .66);
            for (int y = r * tile; y < Math.Min(height, (r + 1) * tile); y++)
            for (int x = c * tile; x < Math.Min(width, (c + 1) * tile); x++)
            {
                int pos = y * width + x;
                ink[pos] = (byte)(ink[pos] > threshold ? 0 : ink[pos] <= core ? 2 : 1);
            }
        }
        // 只在深色笔画周围保留抗锯齿边缘。小字号的点可能只有一像素，直接保留。
        bool tiny = Math.Min(width, height) < 32;
        for (int y = 0; !tiny && y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                if (ink[i] == 0) continue;
                int left = Math.Max(x - 1, 0), span = Math.Min(width, x + 2) - left;
                bool supported = false;
                for (int j = Math.Max(0, y - 1); j < Math.Min(y + 2, height); j++)
                {
                    if (j == y && ink[i] == 2)
                        supported = (x > 0 && ink[i - 1] > 0) || (x + 1 < width && ink[i + 1] > 0);
                    else
                    {
                        var nearby = ink.AsSpan(j * width + left, span);
                        supported = ink[i] == 2 ? nearby.ContainsAnyExcept((byte)0) : nearby.Contains((byte)2);
                    }
                    if (supported) break;
                }
                if (!supported) ink[i] = 0;
            }
        }
        for (int i = 0; i < ink.Length; i++) if (ink[i] == 2) ink[i] = 1;
        return ink;
    }

    private readonly record struct Band(int Start, int End)
    {
        public int Size => End - Start;
    }

    private static List<Band> Runs(int[] levels, int join = 0)
    {
        var result = new List<Band>();
        for (int i = 0; i < levels.Length;)
        {
            if (levels[i] == 0) { i++; continue; }
            int start = i;
            while (i < levels.Length && levels[i] > 0) i++;
            if (result.Count > 0 && start - result[^1].End <= join) result[^1] = new Band(result[^1].Start, i);
            else result.Add(new Band(start, i));
        }
        return result;
    }

    private static void Letters(byte[] ink, int width, Band line, List<Int32Rect> boxes, CancellationToken token)
    {
        var columns = new int[width];
        var links = new int[width];
        for (int y = line.Start; y < line.End; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int p = y * width + x;
                columns[x] += ink[p];
                if (x > 0) links[x] += ink[p] & ink[p - 1];
            }
        }
        // 两个字没有空列时，比较横跨列缝的实际连笔数，在连接最少处切开。
        var runs = new List<Band>();
        foreach (var band in Runs(columns))
        {
            int left = band.Start;
            if (band.Size > 1.35 * line.Size)
                for (int x = band.Start + 2; x < band.End - 1; x++)
                {
                    int threshold = line.Size / 16;
                    if (links[x] > threshold) continue;
                    int pos = x;
                    while (x + 1 < band.End - 1 && links[x + 1] <= threshold)
                        if (links[++x] < links[pos]) pos = x;
                    runs.Add(new Band(left, pos));
                    left = pos;
                }
            runs.Add(new Band(left, band.End));
        }
        // 字内偏旁也可能完全断开。优先把窄缝两侧合成接近方形的字，保留较远的标点。
        int n = runs.Count;
        var cost = new double[n + 1];
        var next = new int[n];
        for (int i = n - 1; i >= 0; i--)
        {
            next[i] = i + 1;
            cost[i] = cost[i + 1] + .30;
            for (int j = i + 1; j < n; j++)
            {
                double gap = (runs[j].Start - runs[j - 1].End) / (double)line.Size;
                double ratio = (runs[j].End - runs[i].Start) / (double)line.Size;
                if (gap > .13 || ratio > 1.10) break;
                if (gap == 0 && Math.Max(runs[j].Size, runs[j - 1].Size) > .65 * line.Size) break;
                if (ratio < .55) continue;
                double combined = cost[j + 1] + .30 + Math.Abs(ratio - .93) * .6 + gap;
                if (combined >= cost[i]) continue;
                next[i] = j + 1;
                cost[i] = combined;
            }
        }

        for (int i = 0; i < n && boxes.Count < Limit; i = next[i])
        {
            int start = runs[i].Start, end = runs[next[i] - 1].End;
            // 省略号由三个窄小且等距的点组成，整体保留以便排除。
            if (i + 2 < n && runs[i + 2].End - start <= line.Size
                && Math.Abs(runs[i + 2].Start - 2 * runs[i + 1].Start + start) <= 1
                && runs.Skip(i).Take(3).All(r => r.Size <= line.Size * .20))
            {
                end = runs[i + 2].End;
                next[i] = i + 3;
            }
            // 两个字的墨迹可能相接。只在足够宽、且确有低谷的连续区域内切开。
            int count = Math.Max(1, (int)Math.Round((end - start) / (.98 * line.Size)));
            int left = start;
            for (int part = 1; part <= count && boxes.Count < Limit; part++)
            {
                int right = end;
                if (part < count)
                {
                    double center = start + (end - start) * ((double)part / count);
                    int radius = (int)(line.Size * .22);
                    int middle = (int)Math.Round(center);
                    right = Enumerable.Range(middle - radius, 2 * radius + 1)
                        .MinBy(x => columns[x] + .16 * Math.Abs(x - center));
                    if (columns[right] > .32 * line.Size) continue;
                }
                int top = line.End, bottom = line.Start;
                for (int y = line.Start; y < line.End; y++)
                    if (ink.AsSpan(y * width + left, right - left).Contains((byte)1))
                    {
                        top = Math.Min(top, y);
                        bottom = y + 1;
                    }
                if ((right - left) * (bottom - top) >= 5)
                    boxes.Add(new Int32Rect(left, top, right - left, bottom - top));
                left = right;
            }
        }
    }

    // 细分保留墨迹的四连通块，用户可以跨块重新组合。
    private static void Components(byte[] ink, int width, Band line, List<Int32Rect> boxes, CancellationToken token)
    {
        var stack = new Stack<int>();
        var spans = new int[width];
        void Visit(int p)
        {
            if (ink[p] != 1) return;
            ink[p] = 2; // 已访问的墨点仍用于选字页的高亮。
            stack.Push(p);
        }
        for (int x = 0; x < width && boxes.Count < Limit; x++)
        for (int y = line.Start; y < line.End; y++)
        {
            int anchor = y * width + x;
            if (ink[anchor] != 1) continue;
            int right = x, top = y, bottom = y, area = 0;
            Visit(anchor);
            while (stack.TryPop(out int p))
            {
                if ((area++ & 4095) == 0) token.ThrowIfCancellationRequested();
                int u = p % width, v = p / width;
                spans[u]++;
                right = Math.Max(right, u);
                top = Math.Min(top, v);
                bottom = Math.Max(bottom, v);
                if (u > 0) Visit(p - 1);
                if (u + 1 < width) Visit(p + 1);
                if (v > line.Start) Visit(p - width);
                if (v + 1 < line.End) Visit(p + width);
            }
            int w = right - x + 1, h = bottom - top + 1;
            // 粗体的偏旁可能被细笔连在一起，在连通块中部的收窄处再拆一次。
            if (w >= 10 && h >= 10 && boxes.Count + 1 < Limit)
            {
                int cut = Enumerable.Range(x + w / 4, w / 2).MinBy(c => spans[c]);
                if (spans[cut] <= h * .36 && spans[cut] * w < .8 * area)
                {
                    boxes.Add(new Int32Rect(x, top, cut - x, h));
                    boxes.Add(new Int32Rect(cut, top, right - cut + 1, h));
                }
                else boxes.Add(new Int32Rect(x, top, w, h));
            }
            else if (area >= 2) boxes.Add(new Int32Rect(x, top, w, h));
            Array.Clear(spans, x, w);
        }
    }
}
