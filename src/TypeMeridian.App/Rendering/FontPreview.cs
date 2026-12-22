using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Fonts = TypeMeridian.Windows.Fonts;

namespace TypeMeridian.App;

// 控件只在列表分配可见行时创建。换字、滚出窗口或容器复用都会撤回旧请求。
internal sealed class FontPreview : FrameworkElement
{
    public static readonly DependencyProperty FaceProperty = DependencyProperty.Register(nameof(Face),
        typeof(FontRecord), typeof(FontPreview), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample),
        typeof(string), typeof(FontPreview), new PropertyMetadata("墨", Changed));
    public static readonly DependencyProperty EmProperty = DependencyProperty.Register(nameof(Em),
        typeof(double), typeof(FontPreview), new FrameworkPropertyMetadata(32d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink),
        typeof(Brush), typeof(FontPreview), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));
    public FontRecord? Face { get => (FontRecord?)GetValue(FaceProperty); set => SetValue(FaceProperty, value); }
    public string Sample { get => (string)GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
    public double Em { get => (double)GetValue(EmProperty); set => SetValue(EmProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public bool Center { get; set; }

    private CancellationTokenSource? request;
    private ImageBrush? mask;
    private Size imageSize;
    private double rasterSize;
    public FontPreview()
    {
        ClipToBounds = true;
        Loaded += (_, _) => Schedule();
        Unloaded += (_, _) => { Stop(); mask = null; };
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    private static void Changed(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((FontPreview)source).Schedule(keepImage: args.Property == SampleProperty);

    private void Stop()
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
    }

    private void ClearImage()
    {
        mask = null;
        InvalidateVisual();
    }

    private async void Schedule(bool keepImage = false)
    {
        Stop();
        ToolTip = null;
        if (!IsLoaded || Face is not { } face || string.IsNullOrWhiteSpace(Sample))
        {
            ClearImage();
            return;
        }
        // 换文字时保留上一帧直到新图就绪。列表复用控件换到另一字面时必须先清空。
        if (!keepImage) ClearImage();

        request = new CancellationTokenSource();
        var token = request.Token;
        try
        {
            // 一行只绘制可见长度附近的文字。完整译文仍用于覆盖检查。
            string text = Sample.ReplaceLineEndings(" ").Replace('\t', ' ');
            if (text.Length > 160) text = text[..(char.IsHighSurrogate(text[159]) ? 159 : 160)];
            // 详情中的单字在高 DPI 下需要比普通样张更大的源图。
            double size = Center ? 224 : 80;
            var bitmap = await Samples.Get(face, text, size, token);
            if (token.IsCancellationRequested) return;
            rasterSize = size;
            imageSize = new Size(bitmap.PixelWidth, bitmap.PixelHeight);
            mask = new ImageBrush(bitmap);
            mask.Freeze();
            InvalidateVisual();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                                or ArgumentException or NotSupportedException or FileFormatException)
        {
            if (token.IsCancellationRequested) return;
            ClearImage();
            ToolTip = "预览不可用  " + error.Message;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (mask == null) return;
        double scale = Math.Min(Em / rasterSize, ActualHeight / imageSize.Height);
        if (Center) scale = Math.Min(scale, ActualWidth / imageSize.Width);
        double w = imageSize.Width * scale, h = imageSize.Height * scale;
        if (w < 1 || h < 1) return;
        dc.PushOpacityMask(mask);
        dc.DrawRectangle(Ink, null, new Rect(Center ? (ActualWidth - w) / 2 : 0, (ActualHeight - h) / 2, w, h));
        dc.Pop();
    }

    // 只有渲染线程访问字形对象和缓存，UI 只接收冻结的位图。缓存按像素字节数限额。
    private static class Samples
    {
        private sealed record Key(string File, long Ticks, long Length, string Sample, double Em);
        private const long Limit = 24 * 1024 * 1024;
        private static readonly Dictionary<Key, BitmapSource> Images = [];
        private static readonly Queue<Key> Order = [];
        private static long bytes;
        private static readonly Task<Dispatcher> Worker = Start();

        private static Task<Dispatcher> Start()
        {
            var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }) { IsBackground = true, Name = "墨衡 · 样张" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task;
        }

        public static async Task<BitmapSource> Get(FontRecord face, string text, double em, CancellationToken token)
        {
            var dispatcher = await Worker;
            return await dispatcher.InvokeAsync(() => Render(face, text, em), DispatcherPriority.Background, token);
        }

        private static BitmapSource Render(FontRecord face, string text, double em)
        {
            var key = new Key(face.Key, face.LastWriteTicks, face.Length, text, em);
            if (Images.TryGetValue(key, out var hit)) return hit;
            using var fonts = new Fonts();
            var rendered = fonts.Preview(fonts.OpenFace(face.Path, face.Index, face.Family, face.Style), text, em);
            // 缓存只保留像素，避免每个预览的 RenderTargetBitmap 和 GDI 绘制资源跟着缓存常驻。
            var bitmap = new WriteableBitmap(rendered);
            bitmap.Freeze();
            bytes += 4L * bitmap.PixelWidth * bitmap.PixelHeight;
            Order.Enqueue(key);
            Images.Add(key, bitmap);
            while (bytes > Limit && Order.TryDequeue(out var old))
            {
                var image = Images[old];
                bytes -= 4L * image.PixelWidth * image.PixelHeight;
                Images.Remove(old);
            }
            return bitmap;
        }
    }
}
