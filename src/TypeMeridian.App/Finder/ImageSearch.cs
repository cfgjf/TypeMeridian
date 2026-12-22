using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

// 顺序由用户在选字页确定，输入文字只更新标签。
internal sealed record Letter(int Number, string Text, BitmapSource Picture, BitmapSource? WithBackground = null);

internal sealed class SearchHit(FontRecord face, double distance, BitmapSource[] letters)
{
    public List<FontRecord> Faces { get; } = [face];
    public double Distance { get; } = distance;
    private readonly Dictionary<string, BitmapSource[]> previews = new() { [face.Key] = letters };
    public BitmapSource[] Letters => previews[Face.Key];

    public void Add(FontRecord other, BitmapSource[] pictures)
    {
        Faces.Add(other);
        previews.Add(other.Key, pictures);
    }

    // 自动选择只影响组内展示，手选后刷新启用状态也要保留用户指定的来源。
    private FontRecord preferred = face;
    private FontRecord? manual;
    public FontRecord Face { get => manual ?? preferred; set => manual = value; }

    internal void PreferActive(Func<FontRecord, bool> isActive)
    {
        if (manual != null) return;
        // 用户临时启用的字体优先，其次为 Windows 已安装字体。各档内保留相似度顺序。
        preferred = Faces.FirstOrDefault(f => !Sources.Installed(f.Path) && isActive(f))
            ?? Faces.FirstOrDefault(isActive, Faces[0]);
    }
}
internal sealed record SearchResult(int Count, int Failed, double Seconds, List<SearchHit> Best);
internal static class ImageSearch
{
    public static SearchResult Search(IReadOnlyList<FontRecord> library, bool vertical,
        Letter[] letters, IProgress<int> progress, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        // 选中的图块可以不连续、跨行或逆序。按每个单字的原图独立比较。
        var runs = letters.Select(letter => Reference(letter, vertical)).ToArray();
        if (runs.Length == 0) throw new ArgumentException("请至少选一个字。");
        var texts = runs.Select(r => r.Text).ToArray();
        var points = string.Concat(texts).EnumerateRunes().Select(r => r.Value).Distinct().ToArray();
        // 在分派任务前生成只读参考图。每个工作线程独占自己的 HarfBuzz 排版缓冲。
        foreach (var reference in runs.SelectMany(run => run.References))
        {
            _ = reference.Reference;
            if (reference.Height < 24) _ = reference.Coarse;
        }
        var scores = new double?[library.Count];
        int failed = 0, processed = 0;
        var options = new ParallelOptions
        {
            CancellationToken = token,
            // 与前台设计软件共享 CPU，最多占用八个工作线程。
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8)
        };
        Parallel.For(0, library.Count, options, () => new SearchRenderer(), (i, _, worker) =>
        {
            int done = Interlocked.Increment(ref processed);
            if (done % 32 == 0) progress.Report(done);
            var record = library[i];
            if (!points.All(record.Supports)) return worker;
            try
            {
                var images = worker.RenderBatch(record.Path, record.Index, texts, vertical, token);
                double sum = 0;
                for (int j = 0; j < runs.Length; j++)
                {
                    token.ThrowIfCancellationRequested();
                    sum += runs[j].Distance(Matching.Prepare(images[j], vertical));
                }
                scores[i] = sum / runs.Length;
            }
            catch (Exception ex) when (Unreadable(ex)) { Interlocked.Increment(ref failed); }
            return worker;
        }, worker => worker.Dispose());

        // 根据原始目录次序稳定排序，线程完成的先后不影响并列字面与来源顺序。
        var ranking = scores.Select((value, i) => (Face: library[i], Distance: value ?? double.PositiveInfinity))
            .Where(m => double.IsFinite(m.Distance)).ToList();

        var (hits, skipped) = SearchResults.Build(ranking, letters, token);
        return new SearchResult(ranking.Count, failed + skipped, clock.Elapsed.TotalSeconds, hits);
    }

    private static TextRun Reference(Letter letter, bool vertical)
    {
        // 清理可能同时带走触边的笔画。两种图共用一个选框，按字取更贴近候选的一种。
        var variants = new List<GrayImage>();
        var image = GrayImage.FromBitmap(letter.Picture);
        AddVariants(image, variants);
        if (letter.WithBackground != null)
        {
            var raw = GrayImage.FromBitmap(letter.WithBackground);
            if (!raw.Pixels.AsSpan().SequenceEqual(image.Pixels)) AddVariants(raw, variants);
        }
        var references = variants.Select(v => Matching.Prepare(v, vertical)).OfType<Matching.Line>().ToArray();
        if (references.Length == 0) throw new ArgumentException($"第 {letter.Number} 个选区没有可辨认的笔画。");
        return new TextRun(letter.Text, 1, references);
    }

    private static void AddVariants(GrayImage image, List<GrayImage> variants)
    {
        // 单字框可能恰好贴住笔画。直接在小图上清除连通边缘会把反白字一起擦掉。
        // 用局部明暗两类的均值拉开对比度，保留灰度过渡，并同时比较两种极性。
        var normalized = Contrast(image);
        if (normalized == null) return;
        variants.Add(image);
        variants.Add(normalized.Invert());
        if (normalized != image) variants.Add(normalized);
        var angle = Lettering.AlignmentAngle(normalized);
        if (angle != 0) variants.Add(Lettering.Rotate(normalized, angle));
        if (HollowLetter.TryExtract(image) is { } interior) variants.Add(interior);
    }

    internal static GrayImage? Contrast(GrayImage image)
    {
        int low = image.Pixels.Min(), high = image.Pixels.Max();
        if (high - low < 10) return null;
        // 白底小字号的边缘本就带灰度，大幅增强对比度会改变笔画粗细。
        if (Math.Max(image.Width, image.Height) < 24 && high > 235 && low < 80 &&
            image.Pixels.Count(v => v > 225) > image.Pixels.Length / 10)
            return image;
        for (int pass = 0; pass < 4; pass++)
        {
            int threshold = (low + high) / 2, darkCount = 0;
            long dark = 0, light = 0;
            foreach (byte value in image.Pixels)
            {
                if (value <= threshold) { dark += value; darkCount++; }
                else light += value;
            }
            low = (int)(dark / darkCount);
            high = (int)(light / (image.Pixels.Length - darkCount));
        }
        var pixels = new byte[image.Pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)Math.Clamp((image.Pixels[i] - low) * 255 / (high - low), 0, 255);
        return new GrayImage(image.Width, image.Height, pixels);
    }

    internal static bool Unreadable(Exception ex) => ex is IOException or InvalidDataException or
        FileFormatException or ArgumentException or NotSupportedException or UnauthorizedAccessException;
}
