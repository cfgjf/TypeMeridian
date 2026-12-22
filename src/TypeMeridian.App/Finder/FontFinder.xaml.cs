using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace TypeMeridian.App;

internal partial class FontFinder : UserControl
{
    private IReadOnlyList<FontRecord> library = [];
    private Letter[] letters = [];
    private CancellationTokenSource? reading;
    private CancellationTokenSource? search;
    private SearchResult? result;
    private FontRecord? selected;

    internal Func<FontRecord, bool> IsActive { get; set; } = _ => false;
    internal FontRecord[] Candidates => Results.Items.Cast<Row>().Select(row => row.Face).ToArray();
    internal event Action<FontRecord>? Selected;
    internal event Action<FontRecord>? TryFont;
    internal event Action? Cleared;
    internal event Action? StepChanged;
    internal bool AcceptsImage => Welcome.Visibility == Visibility.Visible;
    internal string Hint => AcceptsImage ? "粘贴截图或拖入图片" :
        Editor.Visibility == Visibility.Visible ? "按想查询的顺序点选单字" : "输入文字配对后查找本地字体";

    public FontFinder()
    {
        InitializeComponent();
        // 输入法还未提交候选时就让出输入框，避免后台识字打断拼写。
        TextCompositionManager.AddPreviewTextInputStartHandler(Original, (_, _) => StopReading());
    }

    internal void SetLibrary(IReadOnlyList<FontRecord> faces)
    {
        library = faces;
        ClearResults();
        UpdateLabels();
    }

    internal void Cancel()
    {
        StopReading();
        if (search == null) return;
        search.Cancel();
        search = null;
        ProgressTrack.Visibility = Visibility.Collapsed;
        Go.Content = "找字";
        Status.Text = "已取消检索";
    }

    private void ClearResults()
    {
        Cancel();
        result = null;
        Results.ItemsSource = null;
        Footer.Visibility = Visibility.Collapsed;
        if (selected != null)
        {
            selected = null;
            Cleared?.Invoke();
        }
    }

    private void ShowStep(FrameworkElement step)
    {
        Welcome.Visibility = step == Welcome ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = step == Editor ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = step == Workspace ? Visibility.Visible : Visibility.Collapsed;
        StepChanged?.Invoke();
    }

    private Piece[] paired = [];

    private void ConfirmSelection(object sender, RoutedEventArgs e)
    {
        if (selection.Chosen.Count == 0 || selection.Chosen.Count > LetterSelection.Limit) return;
        // 仅返回查看时保留已输入的文字。选择或次序变化必须重新配字，防止错位。
        bool changed = !paired.SequenceEqual(selection.Chosen);
        paired = selection.Chosen.ToArray();
        // 切换去背景后，即使选框完全相同，也要刷新检索图，已校对文字仍可沿用。
        letters = paired.Select((p, i) => prepared!.Sample(p, i + 1, removeBackground)).ToArray();
        if (changed) Original.Clear();
        ShowStep(Workspace);
        UpdateLabels();
        Original.Focus();
        if (changed) SuggestText();
    }

    private void StopReading()
    {
        if (reading == null) return;
        reading.Cancel();
        reading = null;
        Status.Text = "请按编号输入文字";
    }

    private async void SuggestText()
    {
        using var job = new CancellationTokenSource();
        reading = job;
        var input = letters;
        Status.Text = "正在本地识字，也可以直接输入…";
        string text = "";
        try
        {
            text = await Task.Run(() => LetterSuggestions.Recognize(input, job.Token), job.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ImageSearch.Unreadable(ex) || ex is System.Runtime.InteropServices.COMException)
        {
            // 识字是可选辅助，图像解码或系统组件不可用时仍可直接填写。
        }
        if (reading != job) return;
        reading = null;
        if (text.Length == 0)
        {
            Status.Text = "未能识别，请按编号输入文字。";
            return;
        }
        Original.Text = text;
        int gap = text.IndexOf(LetterSuggestions.Missing);
        if (gap >= 0) Original.Select(gap, 1);
        else
        {
            Original.SelectAll();
            Scroll.ScrollToLeftEnd();
            Status.Text = "已填入识别建议，请核对后找字。点下方单字可修改。";
        }
    }

    private void EditSelection(object sender, RoutedEventArgs e)
    {
        ClearResults();
        ShowStep(Editor);
        LayoutPhoto();
    }

    private void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        ClearResults();
        UpdateLabels();
    }

    private static bool IsSlot(Rune rune) => Rune.IsLetterOrDigit(rune) || rune.Value == LetterSuggestions.Missing;

    private void EditLetter(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not Letter letter) return;
        StopReading();
        Original.Focus();
        int index = 0, offset = 0;
        foreach (var rune in Original.Text.EnumerateRunes())
        {
            if (IsSlot(rune) && ++index == letter.Number)
            {
                // WPF 选区按 UTF-16 代码单元计数，生僻字可能占两个。
                Original.Select(offset, rune.Utf16SequenceLength);
                return;
            }
            offset += rune.Utf16SequenceLength;
        }
        Original.Select(offset, 0);
    }

    private void UpdateLabels()
    {
        var labels = Original.Text.EnumerateRunes().Where(IsSlot).ToArray();
        int missing = labels.Count(r => r.Value == LetterSuggestions.Missing);
        letters = letters.Select((letter, i) => letter with
            { Text = i < labels.Length ? labels[i].ToString() : "" }).ToArray();
        InputLetters.ItemsSource = letters;
        Comparison.MinWidth = 198 + letters.Length * (letters.Length == 10 ? 40 : 35);
        Count.Text = $"配字   {labels.Length - missing} / {letters.Length}";
        Prompt.Text = $"按编号输入 {letters.Length} 个字";
        Prompt.Visibility = Original.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultScroll.ScrollToTop();
        bool complete = labels.Length == letters.Length && missing == 0 && letters.Length > 0;
        Go.IsEnabled = complete && library.Count > 0 && DesktopApplication.HasVisualCppRuntime;
        bool excess = labels.Length > letters.Length;
        Status.SetResourceReference(ForegroundProperty, excess || missing > 0 ? "Warning" : "Muted");
        Status.Text = !DesktopApplication.HasVisualCppRuntime ? "安装 Visual C++ v14 运行库（x64）并重启墨衡后可找字。" :
            library.Count == 0 ? "字库为空，添加字体目录后即可查找。" :
            excess ? $"已选 {letters.Length} 个字，多输入了 {labels.Length - letters.Length} 个，请核对。" :
            missing > 0 ? "点击带问号的字补全原文，核对后再找字。" :
            !complete ? $"还需输入 {letters.Length - labels.Length} 个字，标点和空格不计。" :
            $"将在 {library.Count:N0} 个字面中查找   ·   标点和空格不计";
        // 长字串可横向滚动。输入时让刚配对的单字始终可见。
        if (labels.Length == 0) Scroll.ScrollToLeftEnd();
        else if (letters.Length > 0 && Scroll.ScrollableWidth > 0)
        {
            int index = Math.Min(labels.Length, letters.Length) - 1;
            double end = InputLetters.TranslatePoint(new Point(), Comparison).X
                         + InputLetters.ActualWidth * (index + 1) / letters.Length;
            if (end > Scroll.HorizontalOffset + Scroll.ViewportWidth)
                Scroll.ScrollToHorizontalOffset(end - Scroll.ViewportWidth);
            else if (end - InputLetters.ActualWidth / letters.Length < Scroll.HorizontalOffset)
                Scroll.ScrollToLeftEnd();
        }
    }

    private void OriginalKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !Go.IsEnabled || search != null) return;
        FindClick(sender, e);
        e.Handled = true;
    }

    private async void FindClick(object sender, RoutedEventArgs e)
    {
        if (search != null)
        {
            Cancel();
            return;
        }
        if (letters.Length == 0 || !Go.IsEnabled) return;
        ClearResults();
        ResultScroll.ScrollToTop();
        using var job = new CancellationTokenSource();
        search = job;
        Go.Content = "取消";
        Progress.ScaleX = 0;
        ProgressTrack.Visibility = Visibility.Visible;
        Status.Text = "正在分析选区…";

        // 取值后再离开界面线程。编辑文字、切换单字或换图都会取消旧任务。
        var faces = library;
        var query = letters;
        bool vertical = Direction.SelectedIndex == 1;
        var progress = new Progress<int>(n =>
        {
            if (search != job) return;
            Status.Text = $"正在比较   {n:N0} / {faces.Count:N0} 个字面";
            Progress.ScaleX = (double)n / faces.Count;
        });
        try
        {
            var found = await Task.Run(() => ImageSearch.Search(faces, vertical,
                query, progress, job.Token), job.Token);
            if (search != job) return;
            result = found;
            Status.Text = found.Best.Count == 0
                ? "没有可比较的字面，请核对原文或返回选字。"
                : $"{found.Count:N0} 个候选   ·   {found.Seconds:F2} 秒   ·   前 {found.Best.Count} 组，相似字形已合并";
            if (found.Failed > 0) Status.Text += $"   ·   跳过 {found.Failed} 个无有效样张的字面";
            RefreshState();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (search == job) Status.Text = $"无法完成检索。{ex.Message}";
        }
        finally
        {
            if (search == job)
            {
                search = null;
                Go.Content = "找字";
                ProgressTrack.Visibility = Visibility.Collapsed;
            }
        }
    }

    private sealed record Row(SearchHit Hit, FontRecord Face, bool Active)
    {
        public string Family => Face.Family;
        public string Style => Face.Style;
        public string Source => Sources.Origin(Face);
        public BitmapSource[] Letters => Hit.Letters;
        public string Variants => $"相似 {Hit.Faces.Count} 款";
        public Visibility Picker => Hit.Faces.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        public string State => Source is "系统安装" or "个人安装" ? Source : Active ? "已启用" : "未启用";
        public string Tooltip => $"{Family}  {Style}\n{Source}\n{Face.Path}  #{Face.Index}";
    }

    internal void RefreshState() => ShowRows(selected);

    private void ShowRows(FontRecord? preferred)
    {
        if (result == null || result.Best.Count == 0) return;
        foreach (var group in result.Best) group.PreferActive(IsActive);
        var rows = result.Best.Select(hit => new Row(hit, hit.Face, IsActive(hit.Face))).ToList();
        // 保留首位及前五组集合。0.003 接近特色字样对照中
        // 相邻非零距离差的下四分位，限制一次前移的总距离差，避免连锁越位。
        for (int i = 2; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!row.Active) continue;
            int j = i;
            int limit = i < 5 ? 1 : 5;
            while (j > limit && !rows[j - 1].Active && row.Hit.Distance - rows[j - 1].Hit.Distance <= 0.003)
            {
                rows[j] = rows[j - 1];
                j--;
            }
            rows[j] = row;
        }
        Results.ItemsSource = rows;
        Results.SelectedItem = rows.FirstOrDefault(row => row.Hit.Faces.Any(face => face.Key == preferred?.Key)) ?? rows[0];
    }

    private void ShowSources(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var hit = ((Row)button.DataContext).Hit;
        var menu = new ContextMenu { Style = (Style)FindResource("ActionMenu"),
            PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var face in hit.Faces.OrderByDescending(f => IsActive(f) && !Sources.Installed(f.Path))
                     .ThenByDescending(IsActive))
        {
            var item = new MenuItem
            {
                IsCheckable = true, IsChecked = face == hit.Face,
                Header = new TextBlock
                {
                    Text = $"{face.Family}  {face.Style}    ·    {Sources.Label(face)}  #{face.Index}" +
                        (IsActive(face) && !Sources.Installed(face.Path) ? "    ·    已启用" : ""),
                    MaxWidth = 450,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                ToolTip = face.Path
            };
            item.Click += (_, _) =>
            {
                hit.Face = face;
                ShowRows(face);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SelectCandidate(object sender, SelectionChangedEventArgs e)
    {
        if (Results.SelectedItem is not Row row || row.Face.Key == selected?.Key) return;
        selected = row.Face;
        ChosenName.Text = row.Family;
        Origin.Text = Sources.Label(selected);
        Chosen.ToolTip = row.Tooltip;
        Footer.Visibility = Visibility.Visible;
        Selected?.Invoke(selected);
    }

    private void TryClick(object sender, RoutedEventArgs e)
    {
        if (selected != null) TryFont?.Invoke(selected);
    }
}
