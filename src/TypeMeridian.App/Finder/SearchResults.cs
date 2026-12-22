using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal static class SearchResults
{
    private const int Limit = 10;
    private readonly record struct Glyph(Matching.Line Shape, double Density);

    public static (List<SearchHit> Hits, int Failed) Build(
        List<(FontRecord Face, double Distance)> ranking, Letter[] letters, CancellationToken token)
    {
        // 同一个字只渲染和比较一次，预览按点选顺序放回所有对应列。
        var columns = Enumerable.Range(0, letters.Length)
            .GroupBy(i => letters[i].Text).ToArray();
        if (columns.Length == 0) return ([], 0);

        var texts = columns.Select(c => c.Key).ToArray();
        using var renderer = new SearchRenderer();
        var hits = new List<SearchHit>(Limit);
        var representatives = new List<Glyph[]>(Limit);
        int failed = 0, extra = 0;
        // OrderBy 保留同分时的原始字库顺序。补满后读完末位并列项，再看少量近邻，
        // 避免相同笔形仅因行距或字距差异刚好落在第十行之后。
        foreach (var match in ranking.OrderBy(item => item.Distance))
        {
            token.ThrowIfCancellationRequested();
            if (hits.Count == Limit && match.Distance > hits[^1].Distance &&
                (++extra > 12 || match.Distance - hits[^1].Distance > 0.012)) break;

            var pictures = new BitmapSource[letters.Length];
            var glyphs = new Glyph[columns.Length];
            try
            {
                var images = renderer.RenderBatch(match.Face.Path, match.Face.Index, texts, false, token);
                for (int i = 0; i < columns.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var picture = Mask(images[i]);
                    foreach (int column in columns[i]) pictures[column] = picture;
                    var shape = Matching.Prepare(images[i], false)
                        ?? throw new InvalidDataException("候选字面没有可见笔画");
                    glyphs[i] = new Glyph(shape, shape.Ink.Sum() / (shape.Width * shape.Height));
                }
            }
            catch (Exception ex) when (ImageSearch.Unreadable(ex))
            {
                failed++;
                continue;
            }

            // 只和每组排名最高的字面比较，避免通过中间样式把相差很大的字重串成一组。
            int group = Closest(representatives, glyphs);
            if (group >= 0) hits[group].Add(match.Face, pictures);
            else if (hits.Count < Limit)
            {
                representatives.Add(glyphs);
                hits.Add(new SearchHit(match.Face, match.Distance, pictures));
            }
        }
        return (hits, failed);
    }

    // 从白底灰度图直接生成透明蒙版，颜色由主题决定，不再重开字面绘制预览。
    private static BitmapSource Mask(GrayImage image)
    {
        var pixels = new int[image.Pixels.Length];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (255 - image.Pixels[i]) << 24;
        var mask = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null,
            pixels, image.Width * 4);
        mask.Freeze();
        return mask;
    }

    private static int Closest(List<Glyph[]> representatives, Glyph[] candidate)
    {
        // 只有一种字形（包括重复字）时证据更少。多字时也逐字设限，
        // 避免其余字完全一致掩盖某个字的明显差异。
        bool single = candidate.Length == 1;
        double best = candidate.Length * (single ? 0.006 : 0.012);
        double ratio = single ? 1.04 : 1.08;
        int index = -1;
        for (int i = 0; i < representatives.Count; i++)
        {
            double sum = 0;
            for (int j = 0; j < candidate.Length; j++)
            {
                var a = representatives[i][j];
                var b = candidate[j];
                // 共用检索内核的墨迹裁切、归一化采样与位置微调。先排除宽高比、
                // 单位面积墨量差异大的候选，保留长宽变体和相邻字重。
                if (Math.Max(a.Shape.Aspect, b.Shape.Aspect) > ratio * Math.Min(a.Shape.Aspect, b.Shape.Aspect) ||
                    Math.Max(a.Density, b.Density) > ratio * Math.Min(a.Density, b.Density)) break;
                double distance = Matching.Distance(a.Shape, b.Shape);
                sum += distance;
                // 同形的简繁套件偶有一字略异（如布丁体的「数」），仍需整组足够接近。
                if (distance > 0.05 || sum >= best) break;
                if (j == candidate.Length - 1)
                {
                    if (sum == 0) return i;
                    best = sum;
                    index = i;
                }
            }
        }
        return index;
    }
}
