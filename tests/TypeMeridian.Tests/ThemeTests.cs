using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.App;

namespace TypeMeridian.Tests;

internal static class ThemeTests
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size);

    internal static void CheckFrame(MainWindow window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        // 只生成隐藏的窗口句柄，确认系统已接收圆角偏好，不把窗口带到桌面。
        var handle = new WindowInteropHelper(window).EnsureHandle();
        if (DwmGetWindowAttribute(handle, 33, out int preference, sizeof(int)) != 0 || preference != 2)
            throw new InvalidOperationException("Windows 未接收窗口圆角设置");
    }

    public static void Run(MainWindow window, string output, IReadOnlyList<FontRecord> faces)
    {
        var navigation = window.Navigation.Children;
        ContextMenu Folders() => navigation.OfType<DockPanel>().SelectMany(p => p.Children.OfType<Button>())
            .Single(b => b.ToolTip as string == "打开 Windows 字体文件夹").ContextMenu
            ?? throw new InvalidOperationException("Windows 字体文件夹菜单缺失");
        var menu = Folders();
        var categories = navigation.OfType<Button>().Select(b => b.Content).OfType<DockPanel>()
            .Select(p => p.Children.OfType<TextBlock>());
        foreach (var (label, path) in new[] { ("系统安装", Sources.SystemPath), ("个人安装", Sources.UserPath) })
        {
            var row = categories.Single(labels => labels.Any(t => t.Text == label));
            var count = row.Single(t => DockPanel.GetDock(t) == Dock.Right);
            if (count.Text != faces.Count(f => Sources.Contains(path, f.Path)).ToString("N0"))
                throw new InvalidOperationException($"{label}字面数与目录来源不符");
            var item = menu.Items.Cast<MenuItem>().Single(i => Equals(i.Header, label));
            if (!Equals(item.ToolTip, path)) throw new InvalidOperationException($"{label}文件夹路径不符");
        }

        void SwitchTheme() => window.Moon.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Render(menu, output, "menu-light");
        Render(window.CreateTrayMenu(), output, "tray-light", tray: true);
        SwitchTheme();
        try
        {
            Render(Folders(), output, "menu-dark");
            Render(window.CreateTrayMenu(), output, "tray-dark", tray: true);
        }
        finally { SwitchTheme(); }
    }

    private static void Render(ContextMenu menu, string output, string name, bool tray = false)
    {
        // 直接对菜单本身做布局，不创建弹出窗口或触发文件夹命令。
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        var paper = Theme.Brush("Paper").Color;
        var ink = Theme.Brush("Ink").Color;
        if ((menu.Background as SolidColorBrush)?.Color != paper || (menu.Foreground as SolidColorBrush)?.Color != ink ||
            (menu.BorderBrush as SolidColorBrush)?.Color != Theme.Brush("Rim").Color || menu.Items.Count != (tray ? 4 : 2) ||
            menu.Items.OfType<MenuItem>().Any(i => (i.Foreground as SolidColorBrush)?.Color != ink || i.ActualHeight <= 0))
            throw new InvalidOperationException($"{name} 菜单颜色或菜单项布局不正确");
        if (tray && (menu.Items[2] is not Separator || menu.Items.OfType<MenuItem>().Count() != 3 ||
            menu.Items.OfType<MenuItem>().Any(i => i.ActualHeight < 36 || i.Icon == null)))
            throw new InvalidOperationException("托盘菜单应包含三个带图标的操作，退出前有分隔线");

        var image = new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth * 2),
            (int)Math.Ceiling(menu.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        image.Render(menu);
        // 文字抗锯齿会混入底色，检查是否有更接近文字颜色的实心像素。
        var pixels = new int[image.PixelWidth * image.PixelHeight];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        if (tray && (pixels[0] != 0 || pixels[image.PixelWidth - 1] != 0))
            throw new InvalidOperationException("托盘菜单应保留透明圆角");
        if (!pixels.Any(p => (p >>> 24) == 255 && Math.Abs((byte)p - ink.B) < Math.Abs((byte)p - paper.B)))
            throw new InvalidOperationException($"{name} 菜单未绘出内容");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, name + ".png"));
        encoder.Save(file);
    }
}
