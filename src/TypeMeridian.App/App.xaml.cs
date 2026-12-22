using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Xml.Linq;

namespace TypeMeridian.App;

internal static class EntryPoint
{
    // 无窗口进程不需要创建 WPF 应用、加载主题或启动界面消息循环。
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [SessionGuard.Argument]) { SessionGuard.Watch(); return; }
        if (FontWorker.IsWorker(args)) { FontWorker.Serve(args); return; }
        try
        {
            if (UpdateInstaller.RunStaged(args)) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or Win32Exception or ArgumentException or InvalidOperationException)
        {
            MessageBox.Show($"更新未完成，请保留更新目录。\n{ex.Message}\n{AppContext.BaseDirectory}", "墨衡",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var app = new DesktopApplication();
        app.InitializeComponent();
        app.Run();
    }
}

public partial class DesktopApplication : Application
{
    // FreeType 在首次图片检索时才加载。缺少运行库时仍可管理字库和预览字体。
    internal static bool HasVisualCppRuntime { get; } = CanLoadVisualCpp();

    private static bool CanLoadVisualCpp()
    {
        if (!NativeLibrary.TryLoad("VCRUNTIME140.dll", out var module)) return false;
        NativeLibrary.Free(module);
        return true;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // 托盘隐藏后再次点击快捷方式，唤回已有窗口并沿用同一份字体启用请求。
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TypeMeridian.Show", out bool first);
        if (!first)
        {
            show.Set();
            show.Dispose();
            Shutdown();
            return;
        }

        var folder = Path.Combine(AppContext.BaseDirectory, "UserData");
        var updates = new UpdateInstaller(AppContext.BaseDirectory);
        bool restarting = e.Args is [UpdateInstaller.RestartArgument, _, _] && Console.IsOutputRedirected;
        if (!restarting && updates.RecoveryPending)
        {
            MessageBox.Show($"上次更新未完成，请运行以下程序恢复原版本。\n{Path.Combine(updates.Stage, "TypeMeridian.App.exe")}",
                "墨衡", MessageBoxButton.OK, MessageBoxImage.Warning);
            show.Dispose();
            Shutdown();
            return;
        }
        if (!restarting) updates.Clean();
        var settings = OpenUserData(folder);
        if (settings == null)
        {
            show.Dispose();
            Shutdown();
            return;
        }
        Theme.Apply(settings.Dark);
        var window = new MainWindow(folder, settings);
        var listener = ThreadPool.RegisterWaitForSingleObject(show,
            (_, _) => Dispatcher.InvokeAsync(window.RestoreWindow), null, Timeout.Infinite, false);
        Exit += (_, _) => { listener.Unregister(null); show.Dispose(); };
        window.Show();
        if (restarting && int.TryParse(e.Args[1], out int worker))
        {
            try
            {
                await updates.FinishAsync(worker);
                if (e.Args[2].Length > 0 && window.IsVisible)
                    MessageBox.Show(window, e.Args[2], "版本更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (window.IsVisible) window.Status.Text = "更新目录未清理 · " + ex.Message;
            }
        }
        if (!HasVisualCppRuntime && window.IsVisible) PromptForVisualCpp(window);
    }

    private static void PromptForVisualCpp(Window window)
    {
        const string url = "https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist?view=msvc-170";
        if (MessageBox.Show(window,
            "无法加载 VCRUNTIME140.dll，图片找字暂时不可用。字库管理和预览仍可使用。\n\n" +
            "请安装或修复 Microsoft Visual C++ v14 可再发行程序包（x64），然后重新打开墨衡。\n\n" +
            "是否打开微软官方下载页？", "墨衡 · 缺少运行库", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            MessageBox.Show(window, $"无法打开浏览器，请手动访问：\n{url}", "墨衡");
        }
    }

    private static UserSettings? OpenUserData(string folder)
    {
        while (true)
        {
            try
            {
                var temp = Directory.CreateDirectory(Path.Combine(folder, "tmp")).FullName;
                foreach (string key in new[] { "TEMP", "TMP", "SQLITE_TMPDIR" })
                    Environment.SetEnvironmentVariable(key, temp);
                try { return UserSettings.Read(folder); }
                catch (JsonException)
                {
                    if (MessageBox.Show("设置文件损坏，是否保留原文件并使用默认设置？\n" +
                        $"原文件将改名为 settings.damaged-日期时间.json，便于手动恢复。选择“否”将退出墨衡。\n{folder}",
                        "墨衡", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                        != MessageBoxResult.Yes) return null;
                    UserSettings.PreserveDamagedFile(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (MessageBox.Show($"无法打开用户数据，请解除文件占用或确认目录可写后重试。\n{folder}\n{ex.Message}",
                    "墨衡", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return null;
            }
        }
    }

    internal static DrawingImage Logo()
    {
        // 标志源文件只有 path，分别保留每条路径的填充规则，随 DPI 与主题缩放。
        using var file = GetResourceStream(new Uri("/TypeMeridian.App;component/Assets/moheng.svg", UriKind.Relative)).Stream;
        var svg = XDocument.Load(file);
        var group = new DrawingGroup();
        foreach (var path in svg.Descendants().Where(p => p.Name.LocalName == "path"))
        {
            var geometry = Geometry.Parse((path.Attribute("fill-rule")?.Value == "evenodd" ? "F0 " : "F1 ")
                                          + path.Attribute("d")!.Value);
            group.Children.Add(new GeometryDrawing(Theme.Brush("Jade"), null, geometry));
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}

internal static class Theme
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint handle, int attribute, in int value, int size);

    internal static void ApplyFrame(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        // 给系统保留一圈原生边框。零宽的玻璃边框会让 WPF 设置窗口区域，阻止 DWM 裁圆角。
        const int useDarkMode = 20, cornerPreference = 33, round = 2;
        DwmSetWindowAttribute(handle, useDarkMode, dark ? 1 : 0, sizeof(int));
        DwmSetWindowAttribute(handle, cornerPreference, round, sizeof(int));
    }

    public static SolidColorBrush Brush(string key) => (SolidColorBrush)Application.Current.FindResource(key);

    public static void Apply(bool dark)
    {
        void Set(string key, string light, string night)
        {
            var value = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            value.Freeze();
            Application.Current.Resources[key] = value;
        }
        Set("Ink", "#212B30", "#E4EDEC");
        Set("Muted", "#5D6972", "#AAB8BD");
        Set("Line", "#E3E8E9", "#333B41");
        Set("Rim", "#D4DCDF", "#465158");
        Set("Paper", "#FFFFFF", "#1B2024");
        Set("CanvasBrush", "#F5F7F7", "#14191C");
        Set("Wash", "#EFF9F6", "#18332F");
        Set("Tint", "#E0F3EC", "#20483F");
        Set("Jade", "#067865", "#50D3B3");
        Set("DeepInk", "#134D43", "#B8EFDF");
        Set("OnJade", "#FFFFFF", "#102E27");
        Set("Warning", "#A44D26", "#F8AA7C");
        Set("Gold", "#CD8017", "#FFC05F");
        Set("SwitchOff", "#A5B0B6", "#53636B");
    }
}
