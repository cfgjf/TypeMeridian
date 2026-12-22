using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private static T? Ancestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source != null)
        {
            if (source is T result) return result;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private static ScrollViewer? Scroller(DependencyObject owner)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(owner); i++)
        {
            var child = VisualTreeHelper.GetChild(owner, i);
            if (child is ScrollViewer viewer) return viewer;
            if (Scroller(child) is { } nested) return nested;
        }
        return null;
    }

    // 过滤、分组之后再恢复字面与滚动位置。预览位图仅由可见行请求。
    private void Rebuild(string? key = null, bool keepScroll = true, bool reveal = false, double? offset = null)
    {
        if (!initialized) return;
        inputDelay.Stop();
        key ??= (Rows.SelectedItem as FontRow)?.Face.Key;
        var scroll = Scroller(Rows);
        double previous = offset ?? (keepScroll ? scroll?.VerticalOffset ?? 0 : 0);
        var rows = view.Build(library, Search.Text, Sample, cover, key);
        rebuilding = true;
        try
        {
            Rows.ItemsSource = rows;
            Rows.SelectedItem = rows.FirstOrDefault(row => !row.Header && row.Face.Key == key)
                ?? rows.FirstOrDefault(row => !row.Header);
        }
        finally { rebuilding = false; }
        if (reveal && Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        else scroll?.ScrollToVerticalOffset(previous);
        Totals.Text = $"{view.FamilyCount:N0} 个家族 · {view.FaceCount:N0} 个字面";
        GroupMode.Tag = settings.Grouped ? "On" : null;
        FaceMode.Tag = settings.Grouped ? null : "On";
        Highlight(CoverButton, cover);
        Empty.Text = rows.Count != 0 ? "" : library.Count == 0 ? "正在读取本地字库…" :
            view.Scope == Scope.Active && !session.HasRequests ? "当前没有临时启用的字体" :
            view.Scope == Scope.Active && !cover && Search.Text.Length == 0 ? "字体不在当前字库中，仍可点击左侧「全停」" :
            "没有匹配的字体，试试其他关键词或筛选条件";
        UpdateSummary();
    }

    private void Browse(Scope scope, DirectoryNode? node = null, string? key = null)
    {
        positions[ScopeKey] = ((Rows.SelectedItem as FontRow)?.Face.Key, Scroller(Rows)?.VerticalOffset ?? 0);
        finding = false;
        FinderArea.Visibility = Visibility.Collapsed;
        Browser.Visibility = SearchArea.Visibility = ViewModes.Visibility = Visibility.Visible;
        view.Scope = scope;
        view.Folder = node;
        view.Expanded = null;
        Search.Clear();
        var last = positions.GetValueOrDefault(ScopeKey);
        if (key != null) cover = false;
        LayoutPanels();
        RefreshNavigation();
        Rebuild(key ?? last.Face, false, key != null, last.Offset);
        Status.Text = node == null ? "本地字库" : node.Path;
    }

    private void ModeClick(object sender, RoutedEventArgs e)
    {
        bool grouped = sender == GroupMode;
        if (grouped == settings.Grouped) return;
        settings.Grouped = grouped;
        view.Expanded = null;
        Rebuild(reveal: true);
        SaveLater();
    }

    private void ToggleGroup(object sender, RoutedEventArgs e)
    {
        var row = (FontRow)((Button)sender).DataContext;
        string key = row.Face.Key;
        if (row.Header && Rows.SelectedItem is FontRow choice && choice.Face.FamilyKey == row.Face.FamilyKey)
            key = choice.Face.Key;
        view.Expanded = row.Header ? null : row.Face.FamilyKey;
        Rebuild(key, reveal: true);
    }

    private void RowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (rebuilding || e.OriginalSource != Rows || Rows.SelectedItem is not FontRow row) return;
        if (row.Header)
        {
            Rows.SelectedItem = Rows.Items.OfType<FontRow>().FirstOrDefault(r => r.Child && r.Face.Key == row.Face.Key);
            return;
        }
        if (row.Child || !settings.Grouped) RememberFace(row.Face);
        UpdateSummary();
    }

    private void RememberFace(FontRecord face)
    {
        settings.Styles[face.FamilyKey] = face.Key;
        SaveLater();
    }

    private void VariantSelected(FontRow row)
    {
        if (rebuilding) return;
        RememberFace(row.Face);
        Rows.SelectedItem = row;
        UpdateSummary();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized) return;
        Hint.Visibility = Visible(Search.Text.Length == 0);
        ClearSearch.Visibility = Visible(Search.Text.Length != 0);
        DeferInput();
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void DeferInput()
    {
        inputDelay.Stop();
        inputDelay.Start();
    }

    private void TrialChanged(object sender, TextChangedEventArgs e)
    {
        if (initialized) DeferInput();
    }

    private void ApplyInput()
    {
        inputDelay.Stop();
        string sample = Sample;
        if (!view.CanKeepRows(library, Search.Text, sample))
        {
            Rebuild(keepScroll: !Search.IsKeyboardFocusWithin);
            return;
        }

        // 保留行容器、选择和滚动位置。未进入视口的行只更新文字，不请求位图。
        foreach (FontRow row in Rows.Items) row.UpdateSample(sample);
        if (InfoPanel.Visibility == Visibility.Visible && Selected is { } face) UpdateCoverage(face);
    }

    private void SizeValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!initialized) return;
        settings.PreviewSize = (int)e.NewValue;
        SizeLabel.Text = $"{settings.PreviewSize} px";
        SaveLater();
    }

    private void CoverClick(object sender, RoutedEventArgs e)
    {
        cover = !cover;
        Rebuild(keepScroll: false);
    }

    private void StarClick(object sender, RoutedEventArgs e)
    {
        var row = (sender as Button)?.DataContext as FontRow;
        var face = row?.Face ?? Selected;
        if (face == null) return;
        if (!settings.Stars.Add(face.Key)) settings.Stars.Remove(face.Key);
        RefreshNavigation();
        if (view.Scope == Scope.Stars) Rebuild();
        else
        {
            foreach (var r in Rows.Items.OfType<FontRow>().Where(r => r.Face.Key == face.Key)) r.Refresh();
            UpdateSummary();
        }
        SaveLater();
    }

    private void PanelClick(object sender, RoutedEventArgs e)
    {
        if (finding) settings.FinderInfo = !settings.FinderInfo;
        else settings.ShowInfo = !settings.ShowInfo;
        LayoutPanels();
        UpdateSummary();
        Reveal(InfoPanel);
        SaveLater();
    }

    private void SummaryTab(object sender, RoutedEventArgs e)
    {
        symbolTab = sender == CoverageTab;
        UpdateSummary();
    }

    private void Fact(string name, string value)
    {
        var line = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        // 左侧示例按实际字宽排布。窄栏中缺字清单可以换行，保留末尾的符号。
        var key = new TextBlock { Text = name, FontSize = 12, Margin = new Thickness(0, 0, 8, 0) };
        key.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        line.Children.Add(key);
        line.Children.Add(new TextBlock { Text = value, ToolTip = value, TextAlignment = TextAlignment.Right,
            TextWrapping = symbolTab ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = symbolTab ? TextTrimming.None : TextTrimming.CharacterEllipsis, FontSize = 12 });
        Facts.Children.Add(line);
    }

    private void UpdateSummary()
    {
        if (!initialized) return;
        var face = Selected;
        Hero.Face = InfoPanel.Visibility == Visibility.Visible ? face : null;
        Summary.Visibility = Visible(face != null);
        NoSelection.Visibility = Visible(face == null);
        if (face == null || InfoPanel.Visibility != Visibility.Visible) return;
        FaceName.Text = face.Family;
        FaceName.ToolTip = face.Path;
        PostScript.Text = string.IsNullOrWhiteSpace(face.PostScript) ? face.Style : face.PostScript;
        PostScript.ToolTip = face.PostScript;
        bool starred = settings.Stars.Contains(face.Key);
        SummaryStar.Content = starred ? "\uE735" : "\uE734";
        SummaryStar.ToolTip = starred ? "取消收藏" : "收藏此字面";
        SummaryStar.SetResourceReference(ForegroundProperty, starred ? "Gold" : "Muted");
        bool installed = Sources.Installed(face.Path);
        bool active = session.Enabled(face.Path, ScopeRoot);
        SummaryPower.Content = installed ? "打开字体文件夹" : active ? "临时停用" : "临时启用";
        SummaryPower.Style = installed || active ? (Style)FindResource(typeof(Button)) : (Style)FindResource("AccentButton");
        SummaryPower.ToolTip = installed ? Path.GetDirectoryName(face.Path) :
            face.FaceCount > 1 ? $"对集合内全部 {face.FaceCount} 个字面生效" : "仅影响当前会话";
        Highlight(BasicTab, !symbolTab);
        Highlight(CoverageTab, symbolTab);
        Facts.Children.Clear();
        if (symbolTab)
        {
            foreach (string part in new[] { "♡♥❤♪♫★☆", "？！…—「」", "あいうえお", "アイウエオ" })
            {
                string gaps = face.Missing(part);
                Fact(part, gaps.Length > 0 ? "缺 " + gaps : "已覆盖");
            }
            Fact("映射字符", face.MappedCount.ToString("N0"));
        }
        else
        {
            Fact("来源", Sources.Label(face));
            string version = face.Version.Split(';')[0].Replace("Version ", "", StringComparison.OrdinalIgnoreCase);
            Fact("格式与版本", $"{Path.GetExtension(face.Path).TrimStart('.').ToUpperInvariant()} · {version}");
            Fact("字重", $"{face.Style} · {face.Weight}");
            Fact("字形总数", face.GlyphCount.ToString("N0"));
            Fact("映射字符", face.MappedCount.ToString("N0"));
        }
        UpdateCoverage(face);
    }

    private void UpdateCoverage(FontRecord face)
    {
        var missing = face.Missing(Sample);
        CoverageLine.Text = missing.Length == 0 ? "✓  试排文字完整覆盖" :
            "缺字  " + string.Concat(missing.EnumerateRunes().Take(18)) + (missing.EnumerateRunes().Count() > 18 ? "…" : "");
        CoverageLine.SetResourceReference(TextBlock.ForegroundProperty, missing.Length == 0 ? "Jade" : "Warning");
    }

    private void InspectDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<Button>(e.OriginalSource as DependencyObject) == null &&
            Ancestor<ComboBox>(e.OriginalSource as DependencyObject) == null)
            FullClick(sender, e);
    }

    private void FullClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } face) return;
        var details = new FontDetails();
        details.Back += Back;
        ShowPage(details);
        details.ShowFont(face, library, Sample);
    }

    private void CompareClick(object sender, RoutedEventArgs e)
    {
        if (library.Count == 0) return;
        // 对比页同时容纳五款。选中后五组时，为当前查看的字面保留一席。
        FontRecord[] initial = finding ? finder!.Candidates : [];
        if (finding && Selected is { } choice && initial.Skip(5).Any(f => f.Key == choice.Key))
            initial = [.. initial.Take(4), choice];
        if (initial.Length == 0)
        {
            IEnumerable<FontRecord> first = Selected is { } selected ? [selected] : [];
            initial = first.Concat(library.Where(f => settings.Stars.Contains(f.Key)))
                .Concat(Rows.Items.OfType<FontRow>().Select(row => row.Face))
                .DistinctBy(f => f.Key).Take(3).ToArray();
        }
        var compare = new FontComparison();
        compare.Back += Back;
        ShowPage(compare);
        compare.ShowFonts(initial, library, Sample);
    }

    private void ShowDuplicates()
    {
        var page = new DuplicateView(Sample);
        page.Return.Click += (_, _) => Back();
        page.OpenDirectory += OpenDirectory;
        page.Refresh.Click += async (_, _) => await page.InspectAsync(LoadLibrary);
        page.KeepRequested += (group, keep) => ConfirmCleanup(page, group, keep, LoadLibrary);
        ShowPage(page);
        _ = page.InspectAsync(LoadLibrary);

        // 刷新沿用字库的增量扫描，等后台建库结束再检查，避免把尚未载入的分类算成零份。
        async Task<IReadOnlyList<FontRecord>> LoadLibrary()
        {
            await RefreshLibraryAsync();
            return library;
        }
    }

    private void ShowPage(UserControl page)
    {
        DetailArea.Content = page;
        DetailArea.Visibility = Visibility.Visible;
        Workspace.Visibility = Footer.Visibility = SearchArea.Visibility = LibraryTools.Visibility = Visibility.Collapsed;
        Reveal(page);
    }

    private void Back()
    {
        DetailArea.Content = null;
        DetailArea.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Footer.Visibility = LibraryTools.Visibility = Visibility.Visible;
        SearchArea.Visibility = Visible(!finding);
        Reveal(Workspace);
    }
}
