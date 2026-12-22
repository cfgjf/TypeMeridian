using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TypeMeridian.App;

internal partial class MainWindow : Window
{
    private readonly UserSettings settings;
    private readonly string folder;
    private readonly LibraryIndex index;
    private readonly FontList view;
    private readonly SessionFonts session;
    private readonly DispatcherTimer inputDelay = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly DispatcherTimer saveDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string? Face, double Offset)> positions = [];
    private readonly List<DirectoryNode> roots = [];
    private IReadOnlyList<FontRecord> library = [];
    private CancellationTokenSource? scan;
    private Task? refreshTask;
    private bool initialized, rebuilding, cover, finding, symbolTab, closing, released;
    private Task<List<string>>? changingFonts;
    private bool recoveryNoticePending = true;
    private const string GuardNotice = "异常退出后需重启墨衡手动停用";
    private bool GuardUnavailable => session.HasRequests && !session.GuardRunning;
    private FontFinder? finder;
    private FontRecord? resultFace;
    private FontRecord? Selected => finding ? resultFace : (Rows.SelectedItem as FontRow)?.Face;
    private string Sample => string.IsNullOrWhiteSpace(Trial.Text) ? "今天也很努力呢！" : Trial.Text;
    private string ScopeKey => view.Folder?.Key ?? view.Scope.ToString();
    private string? ScopeRoot => finding ? null : view.Folder?.Root;

    internal MainWindow(string folder, UserSettings settings, SessionFonts? session = null)
    {
        this.settings = settings;
        this.folder = folder;
        updater = new UpdateInstaller(Directory.GetParent(folder)!.FullName);
        this.session = session ?? new SessionFonts(folder);
        index = new LibraryIndex(settings.IndexPath(folder), SessionFonts.TemporaryDirectory(folder));
        view = new FontList(settings, this.session, VariantSelected);
        InitializeComponent();
        Status.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(Status.Text)) { Source = Status });
        expanded.UnionWith(settings.Expanded);
        Width = Math.Max(MinWidth, settings.Width);
        Height = Math.Max(MinHeight, settings.Height);
        if (settings.Left is double x && settings.Top is double y &&
            new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight)
                .Contains(x + 48, y + 28))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = x;
            Top = y;
        }
        Trial.Text = "今天也很努力呢！";
        SizeSlider.Value = settings.PreviewSize;
        inputDelay.Tick += (_, _) => ApplyInput();
        saveDelay.Tick += (_, _) => { saveDelay.Stop(); Save(); };
        activityTimer.Tick += (_, _) => UpdateProgress();
        hideActivity.Tick += (_, _) => { hideActivity.Stop(); StopActivity(); };
        StateChanged += (_, _) =>
        {
            Shell.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            Shell.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 8);
            MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Shell.SizeChanged += (_, _) => LayoutPanels();
        SourceInitialized += (_, _) => Theme.ApplyFrame(this, settings.Dark);
        Closing += OnClosing;
        Closed += (_, _) => RemoveTrayIcon();
        ContentRendered += Start;
        initialized = true;
        ApplyTheme();
        LayoutPanels();
        SizeLabel.Text = $"{SizeSlider.Value:0} px";
        roots.AddRange(settings.Roots.Select(root => DirectoryNode.Build(root, library)));
        RefreshNavigation();
        Rebuild();
        ShowProgress(new("正在打开字库…"));
    }

    private async void Start(object? sender, EventArgs e)
    {
        ContentRendered -= Start;
        IsEnabled = false;
        ShowProgress(new("正在检查上次的临时字体…"));
        await Task.Run(session.Recover);
        if (session.RecoveryProblem is { } problem)
            MessageBox.Show(this, $"仍可浏览字库和找字，临时启停、清理副本和更新已暂停。\n{problem}",
                "墨衡", MessageBoxButton.OK, MessageBoxImage.Warning);
        IsEnabled = true;
        if (session.RecoveredCount > 0) view.Scope = Scope.Active;
        RefreshNavigation();
        await RefreshLibraryAsync(true);
        _ = CheckForUpdateAsync();
    }

    // 索引使用自己的 STA。切换目录、预览和找字不会等待扫描线程渲染完所有字面。
    internal Task RefreshLibraryAsync(bool first = false)
    {
        if (scan != null || closing) return refreshTask ?? Task.CompletedTask;
        return refreshTask = ScanAsync(first);
    }

    private void ShowProgress(IndexProgress progress)
    {
        Loading.Visibility = Visible(library.Count == 0);
        Empty.Visibility = Visible(library.Count > 0);
        LoadingTitle.Text = Status.Text = progress.Message;
        ScanFill.ScaleX = progress.Total > 0 ? (double)progress.Current / progress.Total : 0;
        ScanLine.Visibility = Visible(library.Count > 0);
    }

    private async Task ScanAsync(bool first)
    {
        using var current = new CancellationTokenSource();
        scan = current;
        RefreshButton.Content = "取消扫描";
        var token = current.Token;
        var directories = Sources.IncludeWindows(settings.Roots).ToArray();
        ShowProgress(new(first ? "正在打开字库…" : "正在刷新字库…"));
        var progress = new Progress<IndexProgress>(value =>
        {
            if (scan == current && !token.IsCancellationRequested) ShowProgress(value);
        });
        try
        {
            var done = new TaskCompletionSource<IReadOnlyList<FontRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    if (first)
                    {
                        var cached = index.Load().Where(f => directories.Any(r => Sources.Contains(r, f.Path))).ToArray();
                        if (cached.Length > 0)
                            Dispatcher.InvokeAsync(() =>
                            {
                                if (scan == current && !token.IsCancellationRequested) Display(cached);
                            });
                    }
                    done.SetResult(index.Refresh(directories, progress, token));
                }
                catch (OperationCanceledException) { done.TrySetCanceled(token); }
                catch (Exception ex) { done.TrySetException(ex); }
            }) { IsBackground = true, Name = "墨衡 · 字库索引" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var next = await done.Task;
            if (closing) return;
            // 正在使用的字体保持原版本，外部更新文件时不打断设计软件。
            bool activeChanged = library.Except<FontRecord>(next, ReferenceEqualityComparer.Instance)
                .Any(face => session.Enabled(face.Path));
            // 两个导入目录可能覆盖同一批文件。即使字面完全相同，目录树仍要同步。
            if (!roots.Select(r => r.Root).SequenceEqual(settings.Roots, StringComparer.OrdinalIgnoreCase) ||
                !library.SequenceEqual(next, ReferenceEqualityComparer.Instance)) Display(next);
            else RefreshNavigation();
            Status.Text = index.Errors.Values.Any(v => v.Contains("重启墨衡"))
                ? "部分文件需重启墨衡后刷新" : $"已收录 {library.Count:N0} 个字面";
            if (activeChanged) Status.Text = "已启用的文件有变动，请停用后再启用目录";
            // 索引迁移也会以首次模式刷新。只在启动后第一次扫描完成时提示接管数量。
            if (recoveryNoticePending && session.RecoveredCount > 0 && session.HasRequests)
                Status.Text = $"已接管上次会话的 {session.RecoveredCount:N0} 份临时字体";
            recoveryNoticePending = false;
            if (GuardUnavailable) Status.Text += $" · {GuardNotice}";
            Issues.Content = $"{index.Errors.Count} 项未读取";
            Issues.ToolTip = "查看无法读取的文件和目录";
            Issues.Visibility = Visible(index.Errors.Count != 0);
        }
        catch (OperationCanceledException)
        {
            Status.Text = "扫描已取消，保留上次结果";
            if (library.Count == 0) Empty.Text = "点击刷新字库重新扫描";
        }
        catch (Exception ex)
        {
            Status.Text = "扫描未完成  " + ex.Message;
            if (library.Count == 0) Empty.Text = "无法打开字库，请检查设置中的索引位置";
        }
        finally
        {
            scan = null;
            Loading.Visibility = ScanLine.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
            RefreshButton.Content = "刷新字库";
        }
    }

    internal void Display(IReadOnlyList<FontRecord> faces)
    {
        library = faces;
        if (faces.Count > 0)
        {
            Loading.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
        }
        roots.Clear();
        roots.AddRange(settings.Roots.Select(root => DirectoryNode.Build(root, library)));
        if (view.Folder is { } old)
        {
            view.Folder = roots.SelectMany(Flatten).FirstOrDefault(n => Sources.Same(n.Key, old.Key));
            if (view.Folder == null) view.Scope = Scope.All;
        }
        finder?.SetLibrary(library);
        RefreshNavigation();
        Rebuild();
    }

    private static IEnumerable<DirectoryNode> Flatten(DirectoryNode n) =>
        n.Children.Values.SelectMany(Flatten).Prepend(n);

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (scan != null) scan.Cancel();
        else _ = RefreshLibraryAsync();
    }

    private void IssuesClick(object sender, RoutedEventArgs e)
    {
        var rows = index.Errors.Select(pair => pair.Key + Environment.NewLine + pair.Value);
        var box = new TextBox { Text = string.Join(Environment.NewLine + Environment.NewLine, rows),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(14), Padding = new Thickness(10) };
        var dialog = new Window { Title = "未读取的文件与目录", Owner = this, Content = box, Width = 660, Height = 460,
            Background = Theme.Brush("Paper"), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SourceInitialized += (_, _) => Theme.ApplyFrame(dialog, settings.Dark);
        dialog.ShowDialog();
    }

    private void SaveLater()
    {
        saveDelay.Stop();
        saveDelay.Start();
    }

    private bool Save()
    {
        settings.Expanded = expanded.ToList();
        try { settings.Save(folder); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Status.Text = "设置未保存  " + ex.Message; return false; }
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    internal static void Highlight(Button button, bool active)
    {
        button.SetResourceReference(BackgroundProperty, active ? "Tint" : "Paper");
        button.SetResourceReference(ForegroundProperty, active ? "Jade" : "Muted");
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ApplyTheme()
    {
        Theme.Apply(settings.Dark);
        Wordmark.Source = DesktopApplication.Logo();
        Moon.Content = settings.Dark ? "\uE706" : "\uE708";
        if (initialized) UpdateSummary();
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        settings.Dark = !settings.Dark;
        ApplyTheme();
        // 关闭的弹出菜单脱离了窗口视觉树，切换主题时一并更新导航菜单。
        RefreshNavigation();
        Theme.ApplyFrame(this, settings.Dark);
        trayMenu = null;
        SaveLater();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseClick(object sender, RoutedEventArgs e) => RequestClose();

    private void LayoutPanels()
    {
        if (!initialized) return;
        bool open = finding ? settings.FinderInfo : settings.ShowInfo;
        double width = (Shell.ActualWidth > 0 ? Shell.ActualWidth : Width) - 2;
        InfoColumn.MinWidth = open ? 224 : 0;
        // 设置只记用户拖出的宽度。小窗先给中间试排区留出空间，放大时恢复偏好。
        double available = Math.Max(width - SampleColumn.MinWidth, SideColumn.MinWidth + InfoColumn.MinWidth);
        double side = settings.NavigationWidth ?? Math.Min(width * .212, 244);
        double info = open ? settings.DetailsWidth ?? Math.Min(width * .25, 310) : 0;
        side = Math.Clamp(side, SideColumn.MinWidth, available - InfoColumn.MinWidth);
        info = Math.Clamp(info, InfoColumn.MinWidth, available - side);
        SideColumn.Width = new GridLength(side);
        InfoColumn.Width = new GridLength(info);
        InfoPanel.Visibility = DetailsGrip.Visibility = Visible(open);
        Highlight(InfoButton, open);
        CompareButton.Content = width < 945 ? "对比" : "字体对比";
        SizeSlider.Width = width - side - info < 490 ? 50 : 83;
    }

    private void ResizePanel(object sender, DragDeltaEventArgs e) => MoveDivider(sender, e.HorizontalChange);

    private void PanelKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        MoveDivider(sender, e.Key == Key.Right ? 12 : -12);
        e.Handled = true;
    }

    private void MoveDivider(object sender, double change)
    {
        bool left = sender == NavigationGrip;
        var column = left ? SideColumn : InfoColumn;
        double room = Math.Max(0, SampleColumn.ActualWidth - SampleColumn.MinWidth);
        double width = Math.Clamp(column.ActualWidth + (left ? change : -change),
            column.MinWidth, Math.Max(column.MinWidth, column.ActualWidth + room));
        if (left) settings.NavigationWidth = width;
        else settings.DetailsWidth = width;
        LayoutPanels();
        SaveLater();
    }

    private void ResetPanel(object sender, MouseButtonEventArgs e)
    {
        if (sender == NavigationGrip) settings.NavigationWidth = null;
        else settings.DetailsWidth = null;
        LayoutPanels();
        SaveLater();
        e.Handled = true;
    }

    private static void Reveal(FrameworkElement element)
    {
        if (!SystemParameters.ClientAreaAnimation || !element.IsVisible) return;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(140))
            { FillBehavior = FillBehavior.Stop }, HandoffBehavior.SnapshotAndReplace);
    }
}
