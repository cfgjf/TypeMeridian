using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TypeMeridian.App;

internal partial class Preferences : UserControl
{
    internal string DirectoryPath { get; private set; } = "";
    // 确认页持有实际展示的发布信息。仅本地包已在暂存目录，无需下载。
    internal UpdateRelease? Download { get; private set; }
    private bool moved;

    internal Preferences(string folder, UserSettings settings, bool asking)
    {
        InitializeComponent();
        SizeChanged += (_, _) => PlaceDialog();
        Dialog.SizeChanged += (_, _) => PlaceDialog();
        if (asking)
        {
            TitleGrip.Visibility = Visibility.Collapsed;
            Heading.Text = "关闭墨衡时，怎么处理？";
            Card.Width = 354;
            Options.Visibility = Visibility.Collapsed;
            Ask.Visibility = Visibility.Visible;
            return;
        }

        TitleGrip.DragDelta += (_, e) =>
        {
            moved = true;
            PlaceDialog(e.HorizontalChange, e.VerticalChange);
        };
        TitleGrip.MouseDoubleClick += (_, e) =>
        {
            moved = false;
            PlaceDialog();
            e.Handled = true;
        };

        var info = FileVersionInfo.GetVersionInfo(typeof(Preferences).Assembly.Location);
        VersionLabel.Text = $"v{info.ProductVersion}";
        Copyright.Text = info.LegalCopyright;
        AboutButton.Click += (_, _) => ShowAbout(true);

        Behavior.SelectedIndex = (int)settings.OnClose;
        bool onC = Sources.Same(Path.GetPathRoot(folder)!, @"C:\");
        BatchMode.IsEnabled = !onC;
        BatchMode.SelectedIndex = (int)(onC ? ActivationMode.Original : settings.Activation);
        if (onC) BatchNote.Text = "程序位于 C 盘，直接使用原文件启用。";
        SelectDirectory(settings.IndexDirectory ?? folder);
        Reset.Click += (_, _) => SelectDirectory(folder);
        Choose.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "选择字体索引目录", InitialDirectory = DirectoryPath };
            if (picker.ShowDialog(Window.GetWindow(this)) == true) SelectDirectory(picker.FolderName);
        };
    }

    private void PlaceDialog(double dx = 0, double dy = 0)
    {
        // 只平移卡片，遮罩不动。拖动后以左上角定位，切页或缩窗时只收回越界部分。
        Offset.X = Position(ActualWidth - Dialog.ActualWidth, Offset.X + dx);
        Offset.Y = Position(ActualHeight - Dialog.ActualHeight, Offset.Y + dy);

        double Position(double space, double value)
        {
            const double margin = 8;
            if (!moved || space <= 2 * margin) return Math.Max(0, space / 2);
            return Math.Clamp(value, margin, space - margin);
        }
    }

    internal void ShowAbout(bool show)
    {
        // 保留设置控件和未保存的选择，返回时只切换可见区域。
        Heading.Text = show ? "关于墨衡" : "设置";
        Cancel.ToolTip = show ? "返回设置  Esc" : "取消  Esc";
        Options.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        About.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        (show ? ReturnToSettings : AboutButton).Focus();
    }

    internal void ShowUpdate(bool show, UpdateRelease? download = null)
    {
        Download = download;
        Heading.Text = show ? "版本更新" : "关于墨衡";
        Cancel.ToolTip = show ? "返回关于墨衡  Esc" : "返回设置  Esc";
        About.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Update.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        (show ? Later : CheckUpdate).Focus();
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        BatchNote.Text = (ActivationMode)BatchMode.SelectedIndex switch
        {
            ActivationMode.Balanced => "先生成临时集合并尽量压缩，停用后清理。适合原文件并行速度较慢的电脑。",
            ActivationMode.Fast => "临时集合不压缩，占用接近参与打包的文件总大小，停用后清理。",
            _ => "直接从原路径启停字体，批量操作时自动分工。无需复制字体或生成临时集合。"
        };
    }

    internal void UpdateUsage(long bytes) =>
        Usage.Text = $"当前临时集合占用 {bytes / 1048576d:N1} MiB   ·   设置对下次启用生效";

    internal void SelectDirectory(string path)
    {
        DirectoryPath = Path.TrimEndingDirectorySeparator(path);
        Location.Text = Path.Combine(DirectoryPath, "catalog.sqlite");
        Location.ToolTip = Location.Text;
        Notice.Text = "";
    }
}
