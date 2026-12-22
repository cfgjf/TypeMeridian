using System;
using System.Numerics;

namespace TypeMeridian.Windows;

internal static class Matching
{
    // 内部坐标 x 沿阅读方向，y 横跨字行。竖排只交换坐标，不改变字形或标点朝向。
    private const int Height = 32;
    private const int CoarseHeight = Height / 2;
    private const int Shift = 2;
    private const int Stride = Height + 2 * Shift;

    internal sealed record Line(float[] Ink, int Pitch, int Left, int Top, int Width, int Height)
    {
        public double Aspect => (double)Width / Height;
        public int Length => Math.Max(1, (int)Math.Round(Aspect * Matching.Height));

        // 同一张裁图和所有候选比较时，只缩放一次。
        private float[]? reference;
        public float[] Reference => reference ??= Rasterize(this, Length);
        private float[]? coarse;
        public float[] Coarse => coarse ??= Rasterize(this, Length, CoarseHeight);
    }

    public static Line? Prepare(GrayImage image, bool vertical, double start = 0, double end = 1)
    {
        int width = vertical ? image.Height : image.Width;
        int height = vertical ? image.Width : image.Height;
        var ink = new float[width * height];
        var rows = new float[height];
        double total = 0;
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
        {
            int index = vertical ? x * image.Width + y : y * image.Width + x;
            // 压低白底上的浅灰压缩噪声，保留抗锯齿和笔画浓度差。
            float value = Math.Max(0, 224 - image.Pixels[index]) / 224f;
            ink[x * height + y] = value;
            rows[y] += value;
            total += value;
        }

        if (total == 0)
            return null;

        // 框外描边附近常有网点。先取横跨字行的主体范围，再沿阅读方向定边界。
        var (top, h) = Bounds(rows, total * 0.02);
        var columns = new float[width];
        for (int x = 0; x < width; x++)
        for (int y = top; y < top + h; y++)
            columns[x] += ink[x * height + y];
        var (left, w) = Bounds(columns, total * 0.001);
        if (start > 0 || end < 1)
        {
            // 分界落在预计位置附近的笔画空隙。截掉标点后重新取正文的墨迹范围。
            int first = start == 0 ? left : Gap(columns, left + w * start, h);
            int last = end == 1 ? left + w : Gap(columns, left + w * end, h);
            Array.Clear(columns);
            Array.Clear(rows);
            total = 0;
            for (int x = first; x < last; x++)
            for (int y = 0; y < height; y++)
            {
                float value = ink[x * height + y];
                columns[x] += value;
                rows[y] += value;
                total += value;
            }
            if (total == 0)
                return null;
            (left, w) = Bounds(columns, total * 0.001);
            (top, h) = Bounds(rows, total * 0.02);
        }
        return new Line(ink, height, left, top, w, h);
    }

    private static int Gap(float[] projection, double expected, int height)
    {
        int center = Math.Clamp((int)Math.Round(expected), 0, projection.Length - 1);
        int radius = Math.Max(1, height / 3);
        int first = Math.Max(center - radius, 0);
        int last = Math.Min(center + radius, projection.Length - 1);
        return Enumerable.Range(first, last - first + 1)
            .MinBy(x => projection[x] + 0.1 * Math.Abs(x - center));
    }

    private static (int Start, int Length) Bounds(float[] projection, double trim)
    {
        int first = 0, last = projection.Length - 1;
        double removed = 0;
        while (removed + projection[first] <= trim)
            removed += projection[first++];
        removed = 0;
        while (removed + projection[last] <= trim)
            removed += projection[last--];
        return (first, last - first + 1);
    }

    // 将整行分成等面积采样格。按像素与格子的重叠面积平均，缩小后细笔画仍有贡献。
    // 四边留出 Shift 个空白像素，供对齐时取样。
    private static float[] Rasterize(Line line, int length, int resolution = Height)
    {
        length = Math.Max(1, length * resolution / Height);
        var pixels = new float[(length + 2 * Shift) * Stride];
        double dx = (double)line.Width / length;
        double dy = (double)line.Height / resolution;
        // 每一列的纵向采样区间相同。只有首末两个像素可能被部分覆盖。
        Span<(int First, int Last, double Head, double Tail)> rows = stackalloc (int, int, double, double)[Height];
        for (int y = 0; y < resolution; y++)
        {
            double top = y * dy, bottom = Math.Min(line.Height, (y + 1) * dy);
            int first = (int)top, last = (int)Math.Ceiling(bottom) - 1;
            rows[y] = (first, last, Math.Min(first + 1, bottom) - top, bottom - last);
        }
        Span<double> sums = stackalloc double[Height];
        for (int x = 0; x < length; x++)
        {
            double left = x * dx, right = Math.Min(line.Width, (x + 1) * dx);
            sums.Clear();
            for (int i = (int)left; i < right; i++)
            {
                double w = Math.Min(i + 1, right) - Math.Max(i, left);
                int start = (line.Left + i) * line.Pitch + line.Top;
                for (int y = 0; y < resolution; y++)
                {
                    var row = rows[y];
                    sums[y] += line.Ink[start + row.First] * w * row.Head;
                    for (int j = row.First + 1; j < row.Last; j++)
                        sums[y] += line.Ink[start + j] * w;
                    if (row.Last > row.First)
                        sums[y] += line.Ink[start + row.Last] * w * row.Tail;
                }
            }
            for (int y = 0; y < resolution; y++)
                pixels[(x + Shift) * Stride + y + Shift] = (float)(sums[y] / (dx * dy));
        }
        return pixels;
    }

    // 越小越相似。候选按裁图的行长采样，消除累计字距偏差，
    // 并用原始长宽比惩罚过度拉伸。墨量用双方的平方和归一化，避免偏爱浅色字。
    public static double Distance(Line query, Line candidate)
    {
        int length = query.Length;
        var a = query.Reference;
        var b = Rasterize(candidate, length);
        double aspectError = Math.Abs(Math.Log(candidate.Aspect / query.Aspect));
        double best = Compare(a, b, length);

        // 原图若有深色描边，额外试一次细描边。保留代价以便优先选中原生字重。
        if (b.Sum() < a.Sum())
            best = Math.Min(best, Compare(a, Outline(b, length), length) + 0.025);
        // 原图字宽只有十几像素时，放大后一个像素的偏差就能覆盖一笔。
        // 另在 16 像素尺度比较主体轮廓，保留细尺度对笔形和粗细的区分。
        if (query.Height < 24)
        {
            var coarse = Rasterize(candidate, length, CoarseHeight);
            double shape = Compare(query.Coarse, coarse, Math.Max(1, length / 2), CoarseHeight);
            best = 0.5 * (best + shape);
        }
        return best + 0.1 * aspectError;
    }

    private static float[] Outline(float[] source, int length)
    {
        var result = new float[source.Length];
        var strength = new Vector<float>(0.65f);
        for (int y = Shift; y < Height + Shift; y += Vector<float>.Count)
        {
            // 三列共用的邻域峰值随 x 前移，避免重复读取相邻笔画。
            int start = Shift * Stride + y;
            var previous = Peak(source, start - Stride);
            var current = Peak(source, start);
            for (int i = start; i < start + length * Stride; i += Stride)
            {
                var next = Peak(source, i + Stride);
                var peak = Vector.Max(previous, Vector.Max(current, next));
                var value = new Vector<float>(source, i);
                (value + strength * (peak - value)).CopyTo(result, i);
                previous = current;
                current = next;
            }
        }
        return result;

        static Vector<float> Peak(float[] data, int i) =>
            Vector.Max(new Vector<float>(data, i), Vector.Max(new Vector<float>(data, i - 1), new Vector<float>(data, i + 1)));
    }

    private static double Compare(float[] a, float[] b, int length, int resolution = Height)
    {
        double energy = 0;
        for (int i = Shift * Stride; i < (length + Shift) * Stride; i++)
            energy += a[i] * a[i] + b[i] * b[i];

        // 以约一个全角字为块微调位置，先试对齐位置，让较差的偏移尽早退出。
        ReadOnlySpan<int> shifts = [0, -1, 1, -2, 2];
        // 两档高度 16 和 32 都是本机向量宽度的整倍数。
        double error = 0;
        for (int first = 0; first < length; first += resolution)
        {
            int end = Math.Min(first + resolution, length);
            float best = float.PositiveInfinity;
            // 每块最多 1024 次 float 累加，两种顺序会有舍入差。
            // SIMD 只做淘汰，边界附近保留两个累加过程的余量，再按原像素顺序复算。
            const float margin = 1f + 2f * Height * Height / (1 << 23);
            foreach (int dx in shifts)
            foreach (int dy in shifts)
            {
                int offset = dx * Stride + dy;
                float limit = best * margin;
                var sum = Vector<float>.Zero;
                for (int x = first; x < end; x++)
                {
                    int start = (x + Shift) * Stride + Shift;
                    for (int i = start; i < start + resolution; i += Vector<float>.Count)
                    {
                        var difference = new Vector<float>(a, i) - new Vector<float>(b, i + offset);
                        sum += difference * difference;
                    }
                    // 平方误差只增不减，每四列才做一次水平归约。
                    if ((x & 3) == 3 && Vector.Sum(sum) >= limit) break;
                }
                if (Vector.Sum(sum) >= limit) continue;

                float exact = 0;
                for (int x = first; x < end; x++)
                {
                    int start = (x + Shift) * Stride + Shift;
                    for (int i = start; i < start + resolution; i++)
                    {
                        float difference = a[i] - b[i + offset];
                        exact += difference * difference;
                    }
                }
                best = Math.Min(exact, best);
            }
            error += best;
        }
        return error / energy;
    }
}
