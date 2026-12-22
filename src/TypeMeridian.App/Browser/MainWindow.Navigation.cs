using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Runtime.InteropServices;
using IconPath = System.Windows.Shapes.Path;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private Button IconButton(string glyph, string tip, RoutedEventHandler action)
    {
        var button = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip };
        button.Click += action;
        return button;
    }

    private Button Category(string name, string icon, bool active, int? count, Action action)
    {
        var row = new DockPanel();
        if (count.HasValue)
        {
            var counter = new TextBlock { Text = count.Value.ToString("N0"), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            DockPanel.SetDock(counter, Dock.Right);
            row.Children.Add(counter);
        }
        row.Children.Add(new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16, Width = 27, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = row, Style = (Style)FindResource("RailButton") };
        if (active) Highlight(button, true);
        button.Click += (_, _) => action();
        return button;
    }

    private FrameworkElement ActiveFontsCategory(bool selected)
    {
        if (session.RecoveryProblem is { } problem)
        {
            var paused = Category("启停不可用", "\uE7BA", false, null, () => Status.Text = problem);
            paused.ToolTip = problem;
            return paused;
        }
        // 字面数来自索引。即使原目录暂时离线或已移走，也要能释放上次会话留下的请求。
        int count = library.Count(f => session.Enabled(f.Path));
        var active = Category("已启用", "\uE7E8", selected, count, () => Browse(Scope.Active));
        if (!session.HasRequests) return active;

        const string tip = "全部停用临时字体（含离线目录）";
        active.ToolTip = count == 0 ? "临时字体不在当前字库中，仍可右键全部停用" : "右键可全部停用临时字体";
        var item = new MenuItem { Name = "ReleaseAllFontsMenu", Header = "全部停用", Icon = MenuIcon("\uE71A") };
        item.Click += ReleaseAllClick;
        var menu = new ContextMenu { Style = (Style)FindResource("ActionMenu") };
        menu.Items.Add(item);
        active.ContextMenu = menu;
        if (!selected) return active;

        // 进入已启用列表后才露出按钮，避免切换分类时误停整库。
        var stop = new Button
        {
            Name = "ReleaseAllFonts", Content = "全停", Style = (Style)FindResource("QuietButton"),
            FontSize = 12, Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(89, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = GuardUnavailable ? $"{tip}\n{GuardNotice}" : tip, ContextMenu = menu
        };
        stop.SetResourceReference(ForegroundProperty, GuardUnavailable ? "Warning" : "DeepInk");
        stop.SetResourceReference(BackgroundProperty, "Paper");
        System.Windows.Automation.AutomationProperties.SetName(stop, tip);
        stop.Click += ReleaseAllClick;
        return new Grid { Children = { active, stop } };
    }

    private void RefreshNavigation()
    {
        var panel = Navigation.Children;
        panel.Clear();
        bool SelectedScope(Scope key) => !finding && view.Scope == key;
        void Add(Scope key, string name, string icon, int? count = null) =>
            panel.Add(Category(name, icon, SelectedScope(key), count, () => Browse(key)));

        var all = Category("总字库", "\uE8F1", SelectedScope(Scope.All), library.Count, () => Browse(Scope.All));
        var tools = new ContextMenu { Style = (Style)FindResource("ActionMenu"), Placement = PlacementMode.Bottom };
        var more = IconButton("\uE712", "字库工具 · 重复字体、刷新字库", (_, _) => tools.IsOpen = true);
        more.Width = more.Height = 22;
        more.Margin = new Thickness(82, 0, 0, 0);
        more.HorizontalAlignment = HorizontalAlignment.Left;
        var duplicates = new MenuItem { Header = "重复字体", Icon = MenuIcon("\uE8C8") };
        duplicates.Click += (_, _) => ShowDuplicates();
        var refresh = new MenuItem { Header = "刷新字库", Icon = MenuIcon("\uE72C") };
        refresh.Click += (_, _) => _ = RefreshLibraryAsync();
        tools.Items.Add(duplicates);
        tools.Items.Add(refresh);
        tools.PlacementTarget = more;
        all.ContextMenu = more.ContextMenu = tools;
        panel.Add(new Grid { Children = { all, more } });
        Add(Scope.Stars, "我的收藏", "\uE734", library.Count(f => settings.Stars.Contains(f.Key)));
        panel.Add(ActiveFontsCategory(SelectedScope(Scope.Active)));
        panel.Add(Category("图片找字", "\uE722", finding, null, () => OpenFinder()));

        var windows = new DockPanel { Margin = new Thickness(10, 9, 0, 0) };
        var menu = new ContextMenu { Style = (Style)FindResource("ActionMenu"), Placement = PlacementMode.Bottom };
        var folders = IconButton("\uE8B7", "打开 Windows 字体文件夹", (_, _) => menu.IsOpen = true);
        menu.PlacementTarget = folders;
        menu.Items.Add(FontFolderItem("系统安装", Sources.SystemPath, "\uE7F4"));
        menu.Items.Add(FontFolderItem("个人安装", Sources.UserPath, "\uE77B"));
        folders.ContextMenu = menu;
        DockPanel.SetDock(folders, Dock.Right);
        windows.Children.Add(folders);
        windows.Children.Add(new TextBlock { Text = "Windows 字体", Style = (Style)FindResource("Caption") });
        panel.Add(windows);
        Add(Scope.System, "系统安装", "\uE7F4", library.Count(f => Sources.Contains(Sources.SystemPath, f.Path)));
        Add(Scope.Personal, "个人安装", "\uE77B", library.Count(f => Sources.Contains(Sources.UserPath, f.Path)));
        var separator = new Border { Height = 1, Margin = new Thickness(6, 10, 6, 8) };
        separator.SetResourceReference(BackgroundProperty, "Line");
        panel.Add(separator);
        var users = new DockPanel();
        var add = IconButton("\uE710", "添加根目录，可多选或直接拖入文件夹", (_, _) => PickFolders());
        add.SetResourceReference(ForegroundProperty, "Jade");
        DockPanel.SetDock(add, Dock.Right);
        users.Children.Add(add);
        users.Children.Add(Category("用户字体", "\uE8B7", SelectedScope(Scope.Imported), null,
            () => Browse(Scope.Imported)));
        panel.Add(users);
        if (roots.Count == 0)
        {
            var prompt = new Button { Content = "添加字体根目录", Style = (Style)FindResource("QuietButton"),
                Margin = new Thickness(9, 8, 9, 0), Height = 32 };
            prompt.SetResourceReference(BackgroundProperty, "Tint");
            prompt.SetResourceReference(ForegroundProperty, "Jade");
            prompt.Click += (_, _) => PickFolders();
            panel.Add(prompt);
        }
        foreach (var root in roots) AddFolder(root, 0);
    }

    private static readonly Geometry FolderOutline = Geometry.Parse(
        "M 2 2 H 7 L 9 4 H 16.5 Q 18 4 18 5.5 V 13.5 Q 18 15 16.5 15 H 2 Q 1 15 1 13.5 V 3 Q 1 2 2 2 Z");
    private static readonly Geometry FolderTick = Geometry.Parse("M 5.5 9.5 L 8.5 12 L 13.5 7");
    private static readonly Geometry FolderDash = Geometry.Parse("M 6 9.5 H 13");

    private Button FolderSwitch(DirectoryNode node, int count, bool unavailable, string counts)
    {
        // 图标只表达该根目录的启用请求。展开状态由旁边的箭头表示。
        bool all = count > 0 && count == node.Files.Count;
        bool enable = !all && !unavailable;
        var icon = new Grid { Width = 19, Height = 17 };
        var folder = new IconPath { Data = FolderOutline, StrokeThickness = 1.35, StrokeLineJoin = PenLineJoin.Round };
        folder.SetResourceReference(IconPath.StrokeProperty, count > 0 ? "Jade" : "Muted");
        icon.Children.Add(folder);
        if (count > 0)
        {
            folder.SetResourceReference(IconPath.FillProperty, all ? "Jade" : "Wash");
            var mark = new IconPath
            {
                Data = all ? FolderTick : FolderDash, StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            mark.SetResourceReference(IconPath.StrokeProperty, all ? "OnJade" : "Jade");
            icon.Children.Add(mark);
        }

        string action = node.Files.Count == 0 ? "此目录没有字体" :
            unavailable && count == 0 ? "目录离线" :
            !enable ? "点击全部停用" : count == 0 ? "点击全部启用" : "部分启用，点击全部启用，右键可全部停用";
        var button = new Button
        {
            Name = "FolderPower", Tag = node, Content = icon, Style = (Style)FindResource("IconButton"),
            Width = 26, Height = 28, IsEnabled = node.Files.Count > 0 && (!unavailable || count > 0),
            ToolTip = $"{node.Name}（含子目录）\n{counts}\n{action}"
        };
        System.Windows.Automation.AutomationProperties.SetName(button, $"{node.Name}，{action}");
        ToolTipService.SetShowOnDisabled(button, true);
        button.Click += async (_, _) => await ChangeFolder(node, enable);
        button.ContextMenuOpening += (_, e) => { ShowFolderMenu(button, node); e.Handled = true; };
        return button;
    }

    private void AddFolder(DirectoryNode node, int depth)
    {
        bool open = expanded.Contains(node.Key);
        bool selected = !finding && view.Folder?.Key == node.Key;
        int count = node.Files.Count(p => session.Enabled(p, node.Root));
        bool unavailable = index.UnavailableRoots.Any(p => Sources.Same(p, node.Root));
        var dock = new DockPanel { Margin = new Thickness(Math.Min(depth * 12, 36), 0, 0, 0) };
        var frame = new Border { CornerRadius = new CornerRadius(5), Child = dock, MinHeight = 33 };
        if (selected) frame.SetResourceReference(BackgroundProperty, "Tint");
        var arrow = IconButton(open ? "\uE70D" : "\uE76C", open ? "折叠" : "展开", (_, _) =>
        {
            if (!expanded.Add(node.Key)) expanded.Remove(node.Key);
            RefreshNavigation();
            SaveLater();
        });
        arrow.Width = 18;
        arrow.FontSize = 11;
        if (node.Children.Count == 0) arrow.Visibility = Visibility.Hidden;
        dock.Children.Add(arrow);
        // 列表按字面计数，启停按文件统计。一个集合文件可能对应多个字面。
        string counts = $"已启用 {count:N0} / {node.Files.Count:N0} 个文件 · 共 {node.Faces:N0} 个字面";
        dock.Children.Add(FolderSwitch(node, count, unavailable, counts));
        var counter = new TextBlock
        {
            Name = "FolderCount", Tag = node, Text = node.Faces.ToString("N0"), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0), ToolTip = counts
        };
        counter.SetResourceReference(ForegroundProperty, selected ? "Jade" : "Muted");
        DockPanel.SetDock(counter, Dock.Right);
        dock.Children.Add(counter);
        if (node.IsRoot)
        {
            var more = IconButton("\uE712", "管理根目录", (sender, _) => ShowFolderMenu((Button)sender, node));
            more.Width = 23;
            DockPanel.SetDock(more, Dock.Right);
            dock.Children.Add(more);
        }
        string name = node.Name;
        if (node.IsRoot && roots.Count(r => Sources.Same(r.Name, node.Name)) > 1)
            name += $"  ({System.IO.Path.GetDirectoryName(node.Path)})";
        var title = new TextBlock { Text = unavailable ? "离线 · " + name : name,
            TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = node.IsRoot ? FontWeights.SemiBold : FontWeights.Normal };
        var label = new Button { Style = (Style)FindResource("QuietButton"), Content = title,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(1, 0, 0, 0),
            ToolTip = $"{node.Path}\n{counts}" };
        label.SetResourceReference(ForegroundProperty, unavailable ? "Warning" : selected ? "Jade" : "Ink");
        label.Click += (_, _) => Browse(Scope.Folder, node);
        label.ContextMenuOpening += (_, e) => { ShowFolderMenu(label, node); e.Handled = true; };
        dock.Children.Add(label);
        Navigation.Children.Add(frame);
        if (open)
            foreach (var child in node.Children.Values) AddFolder(child, depth + 1);
    }

    private void ShowFolderMenu(Button button, DirectoryNode node)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("ActionMenu"), PlacementTarget = button };
        void Option(string name, Func<Task> action)
        {
            var item = new MenuItem { Header = name };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        if (node.Files.Count > 0)
        {
            if (!index.UnavailableRoots.Any(p => Sources.Same(node.Root, p)))
                Option("全部启用（含子目录）", () => ChangeFolder(node, true));
            Option("全部停用（含子目录）", () => ChangeFolder(node, false));
        }
        Option("刷新字库", () => RefreshLibraryAsync());
        if (node.IsRoot) Option("移除根目录…", () => RemoveRoot(node));
        menu.IsOpen = true;
    }

    private void PickFolders()
    {
        var dialog = new OpenFolderDialog { Title = "添加字体根目录", Multiselect = true };
        if (dialog.ShowDialog(this) == true) _ = ImportAsync(dialog.FolderNames);
    }

    internal async Task ImportAsync(IEnumerable<string> paths)
    {
        if (changingFonts != null || closing) return;
        if (scan != null)
        {
            scan.Cancel();
            if (refreshTask != null) await refreshTask;
            if (closing) return;
        }
        string? selected = null;
        int added = 0;
        foreach (var path in paths)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Sources.Installed(full)) { Status.Text = "Windows 字体目录已自动收录"; continue; }
            selected ??= full;
            if (settings.Roots.Contains(full, StringComparer.OrdinalIgnoreCase)) continue;
            settings.Roots.Add(full);
            expanded.Add(full + "|" + full);
            added++;
        }
        if (added > 0)
        {
            Save();
            Display(library);
            await RefreshLibraryAsync();
        }
        if (selected == null || closing) return;
        if (roots.FirstOrDefault(r => Sources.Same(r.Root, selected)) is { } root)
            Browse(Scope.Folder, root);
    }

    private async Task RemoveRoot(DirectoryNode node)
    {
        if (changingFonts != null || scan != null) { Status.Text = "请等待当前操作完成后移除目录"; return; }
        if (MessageBox.Show(this, $"移除 {node.Path} 及其子目录？\n只撤销此目录的临时启用，保留原文件。",
            "移除根目录", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        if (!await ChangeFiles(node.Root, session.ActiveIn(node.Root), false)) return;
        settings.Roots.RemoveAll(p => Sources.Same(p, node.Root));
        expanded.RemoveWhere(s => s.StartsWith(node.Root + "|", StringComparison.OrdinalIgnoreCase));
        Save();
        Display(library.Where(f => Sources.Installed(f.Path) || settings.Roots.Any(r => Sources.Contains(r, f.Path))).ToArray());
        Browse(Scope.All);
        await RefreshLibraryAsync();
    }

    private Task ChangeFolder(DirectoryNode node, bool enable)
    {
        // 停用按会话记录收回，包含启用后被移走、已不在索引里的原路径。
        IEnumerable<string> files = enable ? node.Files :
            session.ActiveIn(node.Root).Where(path => Sources.Contains(node.Path, path));
        return ChangeFiles(node.Root, files, enable, node.Name);
    }

    private async void ReleaseAllClick(object sender, RoutedEventArgs e) =>
        await ChangeFiles(null, [], false, "全部临时字体");

    private async Task<bool> ChangeFiles(string? root, IEnumerable<string> files, bool enable, string? label = null)
    {
        if (changingFonts != null || closing) return false;
        try
        {
            Status.Text = enable ? "正在临时启用…" : "正在停用…";
            var paths = files.ToArray();
            if (enable) activation = new CancellationTokenSource();
            // 全部停用不限定根目录，由会话汇总重叠来源并一次释放。
            changingFonts = root == null ? session.ReleaseAsync() :
                session.ApplyAsync(root, paths, enable, activation?.Token ?? default, settings.Activation);
            StartActivity((enable ? "正在启用" : "正在停用") + (label == null ? "" : $" · {label}"), enable);
            var errors = await changingFonts;
            if (closing) return false;
            if (Overlay.Content is Preferences panel) panel.UpdateUsage(session.TemporaryBytes);
            RefreshNavigation();
            if (view.Scope == Scope.Active) Rebuild();
            else
            {
                var changed = root == null ? null : paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in Rows.Items.OfType<FontRow>())
                    if (changed == null || changed.Contains(row.Face.Path)) row.Refresh();
            }
            finder?.RefreshState();
            UpdateSummary();
            bool shared = !enable && paths.Any(p => session.Enabled(p));
            Status.Text = errors.Count > 0 ? $"{errors.Count} 项操作失败 · {Path.GetFileName(errors[0])}" :
                session.Cancelled ? "已取消本次启用" :
                enable ? "本次会话已启用 · 部分应用需重新打开" :
                root == null ? "已停用全部临时字体" :
                shared ? "此处已停用，其他目录启用的字体仍可用" : "已停用";
            if (session.CleanupPending && errors.Count == 0) Status.Text = "临时文件正在使用，将在退出时重试清理";
            if (GuardUnavailable) Status.Text += $" · {GuardNotice}";
            if (session.SaveProblem != null) Status.Text += " · " + session.SaveProblem;
            bool warning = errors.Count > 0 || session.CleanupPending || GuardUnavailable || session.SaveProblem != null;
            if (!warning && session.TemporaryBytes > 0)
                Status.Text += $" · 临时集合 {session.TemporaryBytes / 1048576d:N1} MiB";
            string done = session.Cancelled || warning ? Status.Text :
                (enable ? "已启用" : "已停用") + (label == null ? "" : $" · {label}");
            FinishActivity(done, warning);
            return errors.Count == 0 && !session.Cancelled && session.SaveProblem == null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = "字体会话未完成 · " + ex.Message;
            FinishActivity(Status.Text, true);
            return false;
        }
        finally
        {
            activation?.Dispose();
            activation = null;
            changingFonts = null;
        }
    }

    private async void PowerClick(object sender, RoutedEventArgs e)
    {
        var row = (sender as Button)?.DataContext as FontRow;
        var face = row?.Face ?? Selected;
        if (face == null || changingFonts != null) return;
        if (Sources.Installed(face.Path)) { OpenDirectory(Path.GetDirectoryName(face.Path)!); return; }
        string? owner = ScopeRoot ?? settings.Roots.FirstOrDefault(p => session.Enabled(face.Path, p))
            ?? settings.Roots.FirstOrDefault(p => Sources.Contains(p, face.Path));
        if (owner == null) { Status.Text = "字体目录已移除"; return; }
        bool enable = !session.Enabled(face.Path, owner);
        if (await ChangeFiles(owner, [face.Path], enable) && row != null && row.Active == enable &&
            SystemParameters.ClientAreaAnimation && sender is Button button && button.DataContext == row &&
            button.Template.FindName("Knob", button) is FrameworkElement knob)
        {
            // 仅响应本次点击，不对列表中循环使用的开关播放入场动画。
            var move = new TranslateTransform();
            knob.RenderTransform = move;
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(enable ? -15 : 15, 0,
                TimeSpan.FromMilliseconds(135)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private MenuItem FontFolderItem(string label, string path, string glyph)
    {
        var item = new MenuItem { Header = label, ToolTip = path, Icon = MenuIcon(glyph) };
        item.Click += (_, _) => OpenDirectory(path);
        return item;
    }

    private static TextBlock MenuIcon(string glyph) => new()
    {
        Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        Width = 24, FontSize = 15, VerticalAlignment = VerticalAlignment.Center
    };

    private void OpenDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            Status.Text = $"找不到文件夹 · {path}";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path } });
        }
        catch (Win32Exception ex)
        {
            Status.Text = $"无法打开文件夹 · {ex.Message}";
        }
    }

    private void OpenFinder()
    {
        if (finder == null)
        {
            finder = new FontFinder { IsActive = face => Sources.Installed(face.Path) || session.Enabled(face.Path) };
            finder.StepChanged += () => { if (finding) Status.Text = finder.Hint; };
            finder.Selected += face => { resultFace = face; if (finding) UpdateSummary(); };
            finder.Cleared += () => { resultFace = null; if (finding) UpdateSummary(); };
            finder.TryFont += face =>
            {
                Browse(Scope.All, key: face.Key);
                Trial.Focus();
                Trial.SelectAll();
            };
            finder.SetLibrary(library);
            FinderArea.Content = finder;
        }
        finding = true;
        FinderArea.Visibility = Visibility.Visible;
        Browser.Visibility = SearchArea.Visibility = ViewModes.Visibility = Visibility.Collapsed;
        RefreshNavigation();
        LayoutPanels();
        UpdateSummary();
        Status.Text = finder.Hint;
        Totals.Text = $"{library.Count:N0} 个字面";
        finder.Focus();
    }

    private void FilesOver(object sender, DragEventArgs e)
    {
        if (Overlay.IsVisible || DetailArea.IsVisible || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        bool blocked = finder is { AcceptsImage: false } &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files && !files.Any(Directory.Exists);
        e.Effects = blocked ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void FilesDropped(object sender, DragEventArgs e)
    {
        if (Overlay.IsVisible || DetailArea.IsVisible || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (files.Any(Directory.Exists))
        {
            e.Handled = true;
            await ImportAsync(files.Where(Directory.Exists));
        }
        else if (finder is { AcceptsImage: false })
        {
            e.Handled = true;
            Status.Text = "请在图片找字页点「重新搜索」再换图";
        }
        else if (!finding)
        {
            e.Handled = true;
            OpenFinder();
            finder!.LoadFile(files[0]);
        }
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        if (Overlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; }
            return;
        }
        if (DetailArea.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { Back(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.F5) { RefreshClick(sender, e); e.Handled = true; }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.K:
                if (finding) Browse(Scope.All);
                Search.Focus();
                Search.SelectAll();
                e.Handled = true;
                break;
            case Key.O:
                PickFolders();
                e.Handled = true;
                break;
            case Key.V when !finding || !finder!.IsKeyboardFocusWithin:
                try
                {
                    if (!Clipboard.ContainsImage() || Clipboard.GetImage() is not { } image) break;
                    OpenFinder();
                    if (finder!.AcceptsImage) finder.LoadImage(image);
                    else Status.Text = "请先点「重新搜索」再换图";
                    e.Handled = true;
                }
                catch (ExternalException)
                {
                    Status.Text = "暂时无法读取剪贴板，请稍后重试";
                    e.Handled = true;
                }
                break;
        }
    }
}
