using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

internal sealed record CorrectedImage(BitmapSource Raw, BitmapSource? Clean, BitmapSource? CleanSource, double Degrees)
{
    public BitmapSource View(bool removeBackground) => removeBackground && Clean != null ? Clean : Raw;

    public Letter Sample(Piece piece, int number, bool removeBackground)
    {
        var picture = piece.Extract(View(removeBackground));
        var alternate = removeBackground && Clean != null ? piece.Extract(Raw) : null;
        return new Letter(number, "", picture, alternate);
    }
}

internal static class ImageCorrection
{
    public static CorrectedImage Prepare(BitmapSource source, double? degrees, CancellationToken token)
    {
        // 在原始像素上清理连到边缘的画框和网点，避免背景先把文字倾角拉偏。
        var gray = GrayImage.FromBitmap(source);
        var clean = CleanBackground(gray, token);
        var cleanSource = clean?.Bitmap();
        cleanSource?.Freeze();
        double angle = degrees ?? Estimate(cleanSource ?? source, token);
        if (angle == 0) return new CorrectedImage(source, cleanSource, cleanSource, 0);

        // 两张工作图使用相同的旋转中心和画布尺寸，选区可直接复用，无需反推原图坐标。
        var raw = Rotate(gray, angle, token);
        return new CorrectedImage(raw, clean == null ? null : Rotate(clean, angle, token), cleanSource, angle);
    }

    private static GrayImage? CleanBackground(GrayImage gray, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (gray.Pixels.Count(v => v > 228) <= gray.Pixels.Length / 8) return null;
        var clean = gray.WithoutBorderInk();
        if (clean == null || clean == gray) return null;
        // 白描边周围的大片黑底可以占去大部分墨量。沿长轴分别检查首、中、尾，
        // 避免只看总量，把与画框相连的一整段字也删掉。
        Span<int> before = stackalloc int[3], after = stackalloc int[3];
        before.Clear();
        after.Clear();
        int total = 0, kept = 0;
        for (int y = 0; y < gray.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < gray.Width; x++)
            {
                int i = y * gray.Width + x;
                if (gray.Pixels[i] >= 128) continue;
                int part = gray.Width >= gray.Height ? 3 * x / gray.Width : 3 * y / gray.Height;
                before[part]++;
                total++;
                if (clean.Pixels[i] >= 128) continue;
                after[part]++;
                kept++;
            }
        }
        if (kept == 0 || kept < total * .2) return null;
        for (int i = 0; i < before.Length; i++)
            if (before[i] >= total * .1 && after[i] < before[i] * .1) return null;
        return clean;
    }

    private static double Estimate(BitmapSource image, CancellationToken token)
    {
        // 只在缩略图上探角。按背景明暗统一笔画极性，避免反白字被当作空白。
        double scale = 640d / Math.Max(image.PixelWidth, image.PixelHeight);
        var gray = GrayImage.FromBitmap(scale < 1
            ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image);
        if (gray.Pixels.Count(v => v < 128) > gray.Pixels.Length / 2) gray = gray.Invert();
        double degrees = Math.Round(Lettering.AlignmentAngle(gray, wholeImage: true, token) * 180 / Math.PI, 2);
        // 轻微倾斜交给单字匹配微调，避免西文斜笔触发整图重采样。
        return Math.Abs(degrees) <= 2 ? 0 : degrees;
    }

    private static BitmapSource Rotate(GrayImage gray, double degrees, CancellationToken token)
    {
        // 四角填充接近底色的亮度，深色图也不会出现四块白色的假字。
        var levels = new int[256];
        foreach (var value in gray.Pixels) levels[value]++;
        byte fill = (byte)Array.IndexOf(levels, levels.Max());
        var image = Lettering.Rotate(gray, degrees * Math.PI / 180, fill, token).Bitmap();
        image.Freeze();
        return image;
    }
}

internal partial class FontFinder
{
    // 每次均从导入的原始图像生成工作图，避免来回调整反复重采样。
    private BitmapSource? source;
    private double correction, autoAngle;
    private int turns;

    private void ShowCorrection(object sender, RoutedEventArgs e)
    {
        StopDrag();
        AnglePreview.Source = removeBackground ? prepared?.CleanSource ?? source : source;
        Correction.Visibility = Visibility.Visible;
        Editor.Visibility = Visibility.Collapsed;
        ResetNotice.Visibility = selection.Chosen.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetAngle(correction);
    }

    private void SetAngle(double angle)
    {
        turns = (int)Math.Round(angle / 90);
        Angle.Value = angle - turns * 90;
        DrawAngle();
    }

    private void ResetAngle(object sender, RoutedEventArgs e) => SetAngle(0);
    private void AutoAngle(object sender, RoutedEventArgs e) => SetAngle(autoAngle);

    private void QuarterTurn(object sender, RoutedEventArgs e)
    {
        turns = (turns + 1) % 4;
        DrawAngle();
    }

    private void PreviewAngle(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsInitialized) DrawAngle();
    }

    private void DrawAngle()
    {
        PreviewRotation.Angle = (turns * 90 + Angle.Value + 540) % 360 - 180;
        AngleLabel.Text = $"{PreviewRotation.Angle:0.##}°";
    }

    private void HideCorrection(object sender, RoutedEventArgs e)
    {
        AnglePreview.Source = null;
        Correction.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
    }

    private void ApplyAngle(object sender, RoutedEventArgs e)
    {
        HideCorrection(sender, e);
        double angle = PreviewRotation.Angle;
        if (Math.Abs(angle - correction) < .01) return;
        ResetEditor();
        prepared = null;
        if (Math.Abs(turns - (int)Math.Round(correction / 90)) % 2 == 1)
            Direction.SelectedIndex = 1 - Direction.SelectedIndex;
        StartDetection(angle);
    }
}
