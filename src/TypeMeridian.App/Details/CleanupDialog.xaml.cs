using System.Windows;
using System.Windows.Controls;

namespace TypeMeridian.App;

internal partial class CleanupDialog : UserControl
{
    private sealed class Target(FontRecord face, bool active)
    {
        public FontRecord Face => face;
        public bool Installed => Sources.Installed(face.Path);
        public bool CanRemove => !active;
        public bool Selected { get; set; } = !active && !Sources.Installed(face.Path);
        public string ActionLabel => active ? "临时启用中 · 请先停用此文件" :
            Installed ? $"永久卸载 · {Sources.Origin(face)}" : $"移入回收站 · {Sources.Label(face)}";
    }

    internal CleanupDialog(DuplicateGroup group, FontRecord keep, SessionFonts session)
    {
        InitializeComponent();
        KeepLabel.Text = $"{Sources.Origin(keep)}  ·  {keep.Family}  {keep.Style}";
        KeepPath.Text = keep.Path;
        bool Active(FontRecord face) => session.Enabled(face.Path) || group.OtherPaths(face).Any(f => session.Enabled(f.Path));
        var targets = group.Faces.Where(face => !Sources.Same(keep.Path, face.Path))
            .Select(face => new Target(face, Active(face))).ToArray();
        Targets.ItemsSource = targets;
        Warning.Visibility = targets.Any(t => t.Installed) ? Visibility.Visible : Visibility.Collapsed;
        if (!Sources.Installed(keep.Path) && !Active(keep))
            Warning.Text += "保留的副本尚未启用。";
        Explanation.Text = (keep.FaceCount > 1 ? $"每份集合包含 {keep.FaceCount} 个字面，将整份处理。" : "")
            + "未勾选的副本保持原样。收藏和字重偏好将转到保留项。";
        UpdateAction();
    }

    internal FontRecord[] Selected => Targets.Items.Cast<Target>()
        .Where(t => t.CanRemove && t.Selected).Select(t => t.Face).ToArray();

    private void SelectionChanged(object sender, RoutedEventArgs e) => UpdateAction();

    private void UpdateAction()
    {
        var items = Selected;
        int uninstall = items.Count(f => Sources.Installed(f.Path));
        int recycle = items.Length - uninstall;
        Confirm.IsEnabled = items.Length > 0;
        Confirm.Content = (recycle, uninstall) switch
        {
            (0, 0) => "请选择副本",
            (_, 0) => $"移入回收站 {recycle} 份",
            (0, _) => $"永久卸载 {uninstall} 份",
            _ => $"回收 {recycle} 份并永久卸载 {uninstall} 份"
        };
        Confirm.SetResourceReference(BackgroundProperty, uninstall > 0 ? "Warning" : "Jade");
    }

    internal void ShowErrors(string title, string message)
    {
        Heading.Text = title;
        Choices.Visibility = Confirm.Visibility = Warning.Visibility = Visibility.Collapsed;
        Errors.Text = message;
        Errors.Visibility = Visibility.Visible;
        Cancel.Content = "关闭";
    }
}
