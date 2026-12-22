using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace TypeMeridian.App;

internal partial class DuplicateView : UserControl
{
    private sealed record Entry(DuplicateGroup Group)
    {
        public string Title => DisplayName(Group.Faces[0]);
        public string Count => $"{Group.Faces.Length} 份";
        public string Origins => string.Join("  ·  ", Group.Faces.Select(Sources.Label).Distinct());
    }

    private sealed record Copy(FontRecord Face, string Sample, bool Identical)
    {
        public Visibility ShowKeep => Identical ? Visibility.Visible : Visibility.Collapsed;
        public string Name => DisplayName(Face);
        public string Origin => Sources.Origin(Face);
        public string Identity => Face.PostScript.Any(char.IsLetter) && Face.PostScript != "未定义"
            ? $"{Face.PostScript}   ·   字重 {Face.Weight}" : $"字重 {Face.Weight}";
        public string Metadata
        {
            get
            {
                string version = string.IsNullOrWhiteSpace(Face.Version) ? "版本未知" : Face.Version.Split(';')[0];
                string size = Face.Length < 1024 * 1024 ? $"{Face.Length / 1024d:N1} KiB" : $"{Face.Length / 1048576d:N2} MiB";
                string collection = Face.FaceCount > 1 ? $"  ·  集合 {Face.Index + 1}/{Face.FaceCount}" : "";
                return $"{version}  ·  {size}  ·  {Face.MappedCount:N0} 个字符{collection}";
            }
        }
    }

    private static string DisplayName(FontRecord face) => $"{face.Family}  {face.Style}";

    private readonly string sample;
    private DuplicateResult? result;
    private CancellationTokenSource? checking;
    private bool identical = true;

    internal event Action<string>? OpenDirectory;
    internal event Action<DuplicateGroup, FontRecord>? KeepRequested;

    internal DuplicateView(string sample)
    {
        this.sample = sample;
        InitializeComponent();
        Unloaded += (_, _) => checking?.Cancel();
    }

    internal async Task InspectAsync(Func<Task<IReadOnlyList<FontRecord>>> load)
    {
        if (checking != null) return;
        using var job = new CancellationTokenSource();
        checking = job;
        Refresh.IsEnabled = false;
        Note.Text = "正在读取字库并核对文件内容，返回可取消检查";
        try
        {
            var faces = await load();
            result = await Task.Run(() => DuplicateFonts.Find(faces, job.Token), job.Token);
            if (job.IsCancellationRequested) return;
            Filter();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Note.Text = ex.Message;
            Empty.Text = "检查未完成，请刷新字库后重试";
        }
        finally
        {
            checking = null;
            Refresh.IsEnabled = true;
        }
    }

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        if (sender != Across) identical = sender == Exact;
        Filter();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    private void Filter()
    {
        if (result == null) return;
        var query = Query.Text.Trim();
        var groups = result.Groups.Where(g => (Across.IsChecked != true || g.AcrossSources) &&
            (query.Length == 0 || g.Faces.Any(face => face.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || face.Path.Contains(query, StringComparison.OrdinalIgnoreCase)))).ToArray();
        int same = groups.Count(g => g.Identical);
        Exact.Content = $"文件相同  {same}";
        Similar.Content = $"同名待核对  {groups.Length - same}";
        MainWindow.Highlight(Exact, identical);
        MainWindow.Highlight(Similar, !identical);
        string note = identical ? "文件内容完全相同。点「保留这份」选择要清理的其他副本。"
            : "家族与样式或 PostScript 名相同，文件内容有差异。请核对版本与字样。";
        Note.Text = note + (result.Unreadable == 0 ? "" : $"    {result.Unreadable} 个文件无法读取");
        var previous = Groups.SelectedItem as Entry;
        var items = groups.Where(g => g.Identical == identical).Select(g => new Entry(g))
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Groups.ItemsSource = items;
        Groups.SelectedItem = items.FirstOrDefault(item => item == previous) ?? items.FirstOrDefault();
        if (Groups.SelectedItem != null) Groups.ScrollIntoView(Groups.SelectedItem);
        Empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = query.Length > 0 ? "没有匹配的字体或路径" :
            identical ? "没有发现内容相同的文件" : "没有需要核对的同名字面";
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs e)
    {
        Copies.ItemsSource = (Groups.SelectedItem as Entry)?.Group.Faces.Select(f => new Copy(f, sample, identical)).ToArray();
        Scroll.ScrollToTop();
    }

    private void KeepClick(object sender, RoutedEventArgs e)
    {
        if (checking != null || Groups.SelectedItem is not Entry { Group.Identical: true } entry) return;
        var face = ((Copy)((Button)sender).DataContext).Face;
        KeepRequested?.Invoke(entry.Group, face);
    }

    private void OpenClick(object sender, RoutedEventArgs e)
    {
        var file = ((Copy)((Button)sender).DataContext).Face.Path;
        OpenDirectory?.Invoke(Path.GetDirectoryName(file)!);
    }
}
