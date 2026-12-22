using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TypeMeridian.App;

namespace TypeMeridian.Tests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (UpdateProcessTests.TryRun(args, out int result)) return result;
        var output = args is ["--update", var work, _, _] ? work :
            Path.GetFullPath(Path.Combine("artifacts", "desktop-tests", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")));
        Directory.CreateDirectory(output);
        Console.WriteLine(output);
        // WPF 在 Dispatcher 启动时自动调用 Application.OnStartup。
        // 测试只加载控件样式，避免启动正式窗口或访问正式设置和索引。
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/TypeMeridian.App;component/Styles.xaml", UriKind.Relative)
        });
        Theme.Apply(false);
        int status = 1;
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (args is ["--update", _, var oldPublish, var newZip])
                {
                    await ReleaseFeedTests.Run(output);
                    PortableUpdateTests.Run(output, oldPublish, newZip);
                    await UpdateProcessTests.RunAsync(output, oldPublish, newZip);
                    await UpdatePanelTests.RunAsync(output, oldPublish, newZip);
                    status = 0;
                    return;
                }
                UserSettingsTests.Run(output);
                DuplicateTests.Run(output);
                InstalledFontRemovalTests.Run(output);
                CleanupTests.Run(output);
                await ActivationTests.Run(output);
                Console.WriteLine("集合分批、局部停用、回退、取消和退出清理通过");
                Console.WriteLine("重复文件清理与模拟卸载通过");
                if (args is ["--cleanup", var demo])
                {
                    await CleanupTests.CheckDialog(output, Path.GetFullPath(demo));
                    Console.WriteLine("合成字体清理界面与索引刷新通过");
                }
                else
                {
                    string samples = Path.GetFullPath("data/fonts");
                    await LibraryTests.Run(output, samples);
                    Console.WriteLine("索引、集合和多来源启停通过");
                    await BrowserTest(output, args.Length == 0 ? samples : Path.GetFullPath(args[0]));
                    Console.WriteLine("字库、预览、详情和找字通过");
                }
                Check(app.Windows.Cast<Window>().All(window => !window.IsVisible), "离屏测试不应显示窗口");
                status = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { dispatcher.InvokeShutdown(); }
        });
        Dispatcher.Run();
        return status;
    }

    private static async Task BrowserTest(string output, string root)
    {
        // 无 WS_VISIBLE 的 HWND 可以执行正常的 Loaded、布局和虚拟化，不弹出或激活窗口。
        var settings = new UserSettings { Width = 980, Height = 706, Roots = [root], Expanded = [root + "|" + root] };
        using var finishActivation = new ManualResetEventSlim(true);
        var calls = new List<(string File, bool Enable)>();
        var session = new SessionFonts((path, enable) =>
        {
            if (enable && !finishActivation.Wait(TimeSpan.FromSeconds(10))) return false;
            if (enable) Thread.Sleep(18);
            calls.Add((path, enable));
            return true;
        });
        var window = new MainWindow(output, settings, session);
        ThemeTests.CheckFrame(window);
        using var source = new HwndSource(new HwndSourceParameters("TypeMeridian.Tests", 980, 706)
            { WindowStyle = unchecked((int)0x80000000) });
        source.SizeToContent = SizeToContent.WidthAndHeight;
        window.Shell.Width = 980;
        window.Shell.Height = 706;
        source.RootVisual = window.Shell;
        var timer = Stopwatch.StartNew();
        var opening = window.RefreshLibraryAsync(true);
        Check(window.Loading.Visibility == Visibility.Visible, "打开索引前未显示加载状态");
        while (!opening.IsCompleted && window.ScanFill.ScaleX < .15) await Task.Delay(30);
        if (!opening.IsCompleted) Save(window.Shell, output, "loading");
        await opening;
        Check(!window.Loading.IsVisible && !window.ScanLine.IsVisible, "扫描结束后进度未清除");
        Console.WriteLine($"主界面  {window.Status.Text}  {window.Totals.Text}  {timer.Elapsed.TotalSeconds:F2} 秒");
        await Settle();
        var rows = window.Rows;
        Check(rows.Items.Count > 10, "字体列表为空");
        Check(rows.ItemContainerGenerator.ContainerFromIndex(rows.Items.Count - 1) == null, "列表未虚拟化");
        Save(window.Shell, output, "library");
        var cached = new LibraryIndex(Path.Combine(output, "catalog.sqlite"));
        timer.Restart();
        var cachedFaces = cached.Load();
        Console.WriteLine($"缓存载入 {cachedFaces.Count} 字面，{timer.Elapsed.TotalMilliseconds:F0} ms");
        Check(cachedFaces.Count == rows.Items.Cast<FontRow>().Sum(x => x.Variants.Length), "分组遗漏字面");
        await PreviewTests.CheckFrames(cachedFaces.First(face => face.PostScript == "toolboxHeiGB18030-Medium"));
        SearchResultsTests.TopTen(cachedFaces);
        ThemeTests.Run(window, output, cachedFaces);
        await CheckPanels(window, settings, output);
        Click(window.Moon);
        await FolderTests.Run(window, output, settings);
        Click(window.Moon);
        calls.Clear();
        var installed = await Task.Run(() => DuplicateFonts.Find(cachedFaces.Where(f => Sources.Installed(f.Path)).ToArray(), default));
        var cross = installed.Groups.Where(g => g.AcrossSources).ToArray();
        Console.WriteLine($"仅 Windows 系统与个人安装  跨目录文件相同 {cross.Count(g => g.Identical)}  同名待核对 {cross.Count(g => !g.Identical)}");
        await CheckSummary(window, output);
        Check(CharacterSet.Standard.Select(x => x.Codes.Length).SequenceEqual(
            [3755, 3008, 5401, 2965, 86, 91, 62, 33, 48, 20992, 6592]), "字符集分母异常");
        var initial = rows.Items.Cast<FontRow>().First();
        rows.ScrollIntoView(rows.Items[rows.Items.Count - 1]);
        await Settle();
        Check(rows.ItemContainerGenerator.ContainerFromIndex(0) == null, "滚动后首行未回收");
        await PreviewTests.CheckScrolledList(window);
        rows.ScrollIntoView(initial);
        await Settle();
        window.Search.Text = "工具箱黑体";
        window.Trial.Clear();
        await Settle();
        var row = rows.SelectedItem as FontRow;
        Check(row != null && row.Variants.Length > 1, "家族搜索结果不正确");
        Check(row!.Sample == "今天也很努力呢！", "同时搜索和清空试排文字应显示默认样张");
        Check(row!.Variants.Any(f => f.Style == "Ultra"), "排印家族不能因字重厂商码不同而拆开");
        var picker = Children<ComboBox>(rows).First(c => c.Visibility == Visibility.Visible);
        picker.SelectedValue = row.Variants.First(f => f.Style.Contains("Bold", StringComparison.OrdinalIgnoreCase));
        var chosen = row.Face;
        Check(chosen.Style.Contains("Bold"), "样式选择未切换");
        Check(window.PostScript.Text == chosen.PostScript, "右栏未跟随字重");
        await Settle();
        Save(window.Shell, output, "family");
        Click(window.SummaryStar);
        Check(settings.Stars.SetEquals([chosen.Key]), "收藏应只影响当前字面");
        Click(window.SummaryPower);
        await Settle();
        Check(row.Active, "启用开关与会话状态不一致");
        Click(Children<Button>(rows).First(b => b.Name == "OpenFamily" && b.Visibility == Visibility.Visible));
        await Settle();
        Check(rows.Items.OfType<FontRow>().Count(r => r.Child) == row.Variants.Length, "字重未独立展开");
        Save(window.Shell, output, "expanded");
        Click(window.FaceMode);
        Check(rows.Items.Count > 1 && ((FontRow)rows.SelectedItem).Face.Key == chosen.Key, "切换视图丢失选中项");
        await PreviewTests.CheckCoverage(window);
        window.Trial.Text = "这次真的可以吗？♡";
        await Settle();
        Click(window.CoverButton);
        Check(rows.Items.Cast<FontRow>().All(r => r.Face.Supports('♡')), "完整覆盖筛选漏掉缺字");
        Click(window.CoverButton);
        Click(window.FullButton);
        await Settle();
        Check(window.DetailArea.Content is FontDetails, "完整详情未打开");
        Save(window.Shell, output, "details");
        var details = (FontDetails)window.DetailArea.Content;
        details.FieldsTab.IsChecked = true;
        Click(details.FieldsTab);
        await Settle();
        Check(details.Fields.Items.Count > 0, "未能读取元数据");
        Save(window.Shell, output, "metadata");
        Click(Children<Button>(details).First(b => b.Content is string s && s.Contains("返回")));
        Click(window.Moon);
        Click(window.CompareButton);
        await Settle();
        Check(window.DetailArea.Content is FontComparison, "对比没有打开");
        Save(window.Shell, output, "compare");
        Click(Children<Button>(window.DetailArea).First(b => b.Content is string s && s.Contains("返回")));
        Click(Children<Button>(window.Navigation).First(b => Children<TextBlock>(b).Any(t => t.Text == "图片找字")));
        var finder = (FontFinder)window.FinderArea.Content;
        await SearchResultsTests.CheckBoxes(finder, output);
        Click(finder.Go);
        Click(finder.Go);
        Check(finder.Go.Content.ToString() == "找字", "取消搜索后按钮未恢复");
        Click(finder.Go);
        for (int i = 0; i < 600 && finder.Go.Content.ToString() == "取消"; i++)
            await Task.Delay(100);
        Check(finder.Results.Items.Count == 10, $"图片检索未返回十组 · {finder.Status.Text}");
        await Settle();
        Save(window.Shell, output, "finder");
        Click(window.InfoButton);
        await Settle();
        Console.WriteLine($"找字  {finder.Status.Text}  {window.PostScript.Text}");
        Check(window.PostScript.Text == "toolboxHeiGB18030-Medium", "已知同文图未命中原字面");
        Save(window.Shell, output, "finder-sidebar");
        Check(finder.Scroll.ScrollableWidth == 0, "常用窗口的七字预览不应把相似款入口挤到屏幕外");
        var stripTop = finder.Strip.TranslatePoint(new Point(), finder).Y;
        finder.ResultScroll.ScrollToBottom();
        await Settle();
        Check(finder.ResultScroll.VerticalOffset > 0 && finder.Strip.TranslatePoint(new Point(), finder).Y == stripTop,
            "查看后五组时原图单字应留在顶部");
        finder.ResultScroll.ScrollToTop();
        var ranking = finder.Candidates;
        Click(window.CompareButton);
        var compare = (FontComparison)window.DetailArea.Content;
        Check(compare.Lines.Items.Count == 5, "候选试排应带入找字前五款");
        compare.Sample.Text = "我回来了！♡";
        await Settle();
        Check(Children<ScrollViewer>(compare).First(s => s.Content == compare.Lines).ScrollableHeight == 0,
            "标准窗口应同时看全五款候选");
        Save(window.Shell, output, "candidates");
        compare.Covered.IsChecked = true;
        Click(compare.Covered);
        Check(compare.Lines.Items.Count == ranking.Take(5).Count(face => face.Missing(compare.Sample.Text).Length == 0), "候选覆盖筛选错误");
        compare.Sample.Text = "🦄";
        Check(compare.Lines.Items.Count == 0 && compare.NoMatches.IsVisible, "全部缺字时应提示取消筛选");
        compare.Sample.Text = "今天";
        Check(compare.Lines.Items.Count == 5, "换回已有字符后未还原被过滤的候选");
        Click(Children<Button>(compare).First(b => b.Content is string s && s.Contains("返回")));
        Check(finder.Candidates.SequenceEqual(ranking), "试排覆盖筛选不应改变找字结果");
        finder.Results.SelectedIndex = 9;
        Click(window.CompareButton);
        var lastGroup = (FontComparison)window.DetailArea.Content;
        await Settle();
        Check(Children<FontPreview>(lastGroup.Lines).Any(p => p.Face == ranking[9]) && lastGroup.Lines.Items.Count == 5,
             "对比应保留选中的第十组");
        Click(Children<Button>(lastGroup).First(b => b.Content is string s && s.Contains("返回")));
        finder.Results.SelectedIndex = 0;
        var tried = Children<Button>(finder).First(b => b.Content?.ToString()?.Contains("试字") == true);
        Click(tried);
        await Settle();
        Check(window.Browser.IsVisible && window.PostScript.Text == "toolboxHeiGB18030-Medium", "找字结果未定位到字库中的同一字面");
        Click(window.GroupMode);
        Check(((FontRow)rows.SelectedItem).Face.PostScript == "toolboxHeiGB18030-Medium", "按家族浏览未保留试字字面");
        if (cachedFaces.Any(f => f.PostScript == "YWYaShiHei-Regular"))
        {
            window.Search.Text = "youwangyashihei";
            await Settle();
            Check(rows.Items.Count == 1, "全拼搜索未定位到攸望雅士黑");
            Check(((FontRow)rows.SelectedItem).Variants.Length == 3, "雅士黑应分为 3 款");
            Save(window.Shell, output, "pinyin");
        }
        await CheckPreferences(window, output, settings, cachedFaces.Count);
        Check(session.Enabled(chosen.Path), "更改设置不应停用已启用的字体");
        // 让最后一个字面在关闭请求到达后才完成启用，验证退出会等它登记并一并释放。
        window.Search.Text = "工具箱黑体";
        await Settle();
        var last = ((FontRow)rows.SelectedItem).Variants.Single(f => f.Style == "Ultra");
        ((FontRow)rows.SelectedItem).Face = last;
        finishActivation.Reset();
        Click(window.SummaryPower);
        Click(window.CloseButton);
        var question = (Preferences)window.Overlay.Content;
        await Settle();
        Check(question.Ask.IsVisible && question.Remember.IsChecked == true, "首次关闭应询问并允许记住选择");
        Check(!question.AboutButton.IsVisible && !question.About.IsVisible, "关闭询问不应包含关于入口");
        var box = (Border)question.Remember.Template.FindName("Box", question.Remember);
        Check(box.Background == Theme.Brush("Jade"), "关闭询问框没有使用主题选中色");
        Save(window.Shell, output, "close");
        Click(question.Quit);
        finishActivation.Set();
        await Settle();
        Check(calls.Where(c => c.File == last.Path).Select(c => c.Enable).SequenceEqual([true, false]) &&
            !session.Enabled(chosen.Path) && !session.Enabled(last.Path) && UserSettings.Read(output).OnClose == CloseAction.Exit,
            "直接退出应释放临时字体并记住选择");
    }

    private static async Task CheckSummary(MainWindow window, string output)
    {
        var more = Children<Button>(window.Navigation).Single(button =>
            button.ToolTip is string title && title.StartsWith("字库工具"));
        var duplicates = more.ContextMenu.Items.Cast<MenuItem>().Single(item => Equals(item.Header, "重复字体"));
        duplicates.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var page = (DuplicateView)window.DetailArea.Content;
        while (!page.Refresh.IsEnabled) await Task.Delay(30);
        await Settle();
        Console.WriteLine($"跨目录  {page.Exact.Content}  {page.Similar.Content}");
        Save(window.Shell, output, "duplicates");
        if (page.Groups.Items.Count != 0)
        {
            Check(page.Copies.Items.Count > 1, "重复组未列出文件来源");
            page.Query.Text = "不应在测试字体中出现的路径";
            Check(page.Groups.Items.Count == 0 && page.Empty.IsVisible, "重复组搜索未生效");
            page.Query.Clear();
        }
        Click(page.Similar);
        Click(window.Moon);
        await Settle();
        Save(window.Shell, output, "name-conflicts");
        page.Across.IsChecked = false;
        Click(page.Across);
        Console.WriteLine($"含同目录  {page.Exact.Content}  {page.Similar.Content}");
        Click(page.Return);
        await Settle();
        Save(window.Shell, output, "navigation-dark");
        Click(window.Moon);
        Check(window.Browser.IsVisible, "查重页未返回原字库");
        var installedRows = window.Rows.Items.Cast<FontRow>().Where(row => row.Installed);
        var installed = installedRows.FirstOrDefault(row => row.Face.Family.Contains("千草体")) ?? installedRows.First();
        window.Rows.SelectedItem = installed;
        Check(window.SummaryPower.ToolTip as string == Path.GetDirectoryName(installed.Face.Path),
            "详情应指向已安装字体的实际目录");
        Click(window.CoverageTab);
        window.InfoColumn.Width = new GridLength(224);
        await Settle();
        var example = Children<TextBlock>(window.Facts).First();
        var probe = new TextBlock { Text = example.Text, FontFamily = example.FontFamily, FontSize = example.FontSize };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Check(example.Text.EndsWith("★☆") && example.ActualWidth >= probe.DesiredSize.Width - 1, "星号在窄栏中被裁剪");
        Save(window.Shell, output, "symbols");
        Click(window.BasicTab);
        window.InfoColumn.Width = new GridLength(245);
    }

    private static async Task CheckPanels(MainWindow window, UserSettings settings, string output)
    {
        void Drag(Thumb grip, double change)
        {
            grip.RaiseEvent(new DragDeltaEventArgs(change, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            window.Shell.UpdateLayout();
        }
        Drag(window.NavigationGrip, -1000);
        Drag(window.DetailsGrip, 1000);
        Check(window.SideColumn.ActualWidth >= 187 && window.InfoColumn.ActualWidth >= 223,
            "左右栏需要保留最小宽度");
        Drag(window.NavigationGrip, 82);
        Drag(window.DetailsGrip, -35);
        await Settle();
        Save(window.Shell, output, "split");
        var left = window.SideColumn.ActualWidth;
        var right = window.InfoColumn.ActualWidth;
        Check(Math.Abs(left - 270) <= 1 && Math.Abs(right - 259) <= 1, "拖动宽度有误");
        window.Shell.Width = 840;
        await Settle();
        Check(window.SampleColumn.ActualWidth >= 399 && window.InfoColumn.ActualWidth >= 223,
            "缩小窗口后中栏或右侧被挤占");
        Save(window.Shell, output, "narrow");
        window.Shell.Width = 980;
        await Settle();
        Click(window.InfoButton);
        window.Shell.UpdateLayout();
        Check(window.InfoColumn.ActualWidth == 0 && !window.DetailsGrip.IsVisible, "收起右栏后仍占用空间");
        Click(window.InfoButton);
        await Settle();
        Check(window.SideColumn.ActualWidth == left && window.InfoColumn.ActualWidth == right, "还原窗口后丢失手动宽度");
        var restored = UserSettings.Read(output);
        Check(settings.NavigationWidth == restored.NavigationWidth && settings.DetailsWidth == restored.DetailsWidth,
            "未记住用户调整的宽度");
    }

    private static async Task CheckPreferences(MainWindow window, string output, UserSettings settings, int count)
    {
        // 单独创建图标，保持通知区域不可见。右键菜单在两种主题下分别检查。
        using (var tray = window.CreateTrayIcon())
        {
            using var icon = tray.Icon;
            Check(!tray.Visible && icon != null && icon.Handle != IntPtr.Zero && tray.ContextMenuStrip == null,
                "创建托盘图标时不应提前加载菜单");
        }
        Click(window.SettingsButton);
        var options = (Preferences)window.Overlay.Content;
        await Settle();
        Save(window.Shell, output, "settings");
        var start = DialogBounds().TopLeft;
        Check(Hits(options.TitleGrip, options.Heading) && Hits(options.Cancel, options.Cancel),
            "标题文字应可拖动，关闭按钮应可独立点击");
        DragTitle(140, 36);
        var position = DialogBounds().TopLeft;
        Check((position - start - new Vector(140, 36)).Length < 2, "拖动设置标题未移动对话框");
        Save(window.Shell, output, "settings-moved");
        Check(options.BatchMode.SelectedIndex == (int)ActivationMode.Original, "新配置应默认使用原文件并行");
        options.BatchMode.SelectedIndex = (int)ActivationMode.Balanced;
        var oldPath = settings.IndexPath(output);
        Check(options.Location.Text == oldPath, "设置页索引路径不正确");
        options.Behavior.SelectedIndex = (int)CloseAction.Tray;
        Click(options.AboutButton);
        await Settle();
        Check((DialogBounds().TopLeft - position).Length < 2, "进入关于页后标题位置跳动");
        var version = typeof(Preferences).Assembly.GetName().Version!;
        Check(options.About.IsVisible && !options.Options.IsVisible && options.Wordmark.Source != null &&
              options.VersionLabel.Text.StartsWith($"v{version.Major}.{version.Minor}") &&
              options.Copyright.Text.Contains("cfgjf"), "关于页未显示应用版本与作者");
        var license = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Licenses", "TypeMeridian.txt"));
        Check(options.LicenseId.Text == "GPL-3.0-only" && license.Contains("GNU GENERAL PUBLIC LICENSE") &&
              license.Contains("Version 3, 29 June 2007"), "关于页和随附许可应为 GPLv3");
        Save(window.Shell, output, settings.Dark ? "about-dark" : "about-light");
        DragTitle(-2000, -2000);
        Check((DialogBounds().TopLeft - new Point(8, 8)).Length < 2, "关于页未停在窗口左上边缘");
        DragTitle(2000, 2000);
        CheckBottomRight();
        var size = window.Shell.RenderSize;
        window.Shell.Width = 840;
        window.Shell.Height = 610;
        CheckBottomRight();
        Click(options.ReturnToSettings);
        CheckBottomRight();
        window.Shell.Width = size.Width;
        window.Shell.Height = size.Height;
        window.Shell.UpdateLayout();
        options.TitleGrip.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
        Check((DialogBounds().TopLeft - start).Length < 2, "双击标题栏未恢复居中");
        Check(options.Options.IsVisible && options.BatchMode.SelectedIndex == (int)ActivationMode.Balanced &&
              options.Behavior.SelectedIndex == (int)CloseAction.Tray && settings.OnClose == CloseAction.Ask,
              "查看关于页不应丢失或提交设置草稿");
        Click(options.AboutButton);
        Click(options.Cancel);
        Check(options.Options.IsVisible && !options.About.IsVisible, "关闭关于页应回到设置");
        // 在任意工作盘上检查 C 盘的默认位置，实际移动只使用本轮的隔离目录。
        const string portable = @"C:\墨衡\UserData";
        var defaults = new UserSettings();
        var onC = new Preferences(portable, defaults, false);
        Check(onC.Location.Text == @"C:\墨衡\UserData\catalog.sqlite" &&
            defaults.IndexPath(portable) == onC.Location.Text && !onC.BatchMode.IsEnabled,
            "C 盘应沿用程序旁的默认索引，临时集合仍只在非 C 盘可用");
        options.SelectDirectory(@"C:\墨衡索引");
        Check(options.Location.Text == @"C:\墨衡索引\catalog.sqlite", "自选索引目录应接受 C 盘路径");
        string target = Directory.CreateDirectory(Path.Combine(output, "缓存")).FullName;
        options.SelectDirectory(target);
        string occupied = Path.Combine(target, "catalog.sqlite");
        File.WriteAllText(occupied, "保留");
        Click(options.Confirm);
        while (!options.IsEnabled) await Task.Delay(20);
        Check(File.ReadAllText(occupied) == "保留" && File.Exists(oldPath) && options.Notice.Text.Contains("已有"),
            "移动索引不能覆盖已有文件");
        File.Delete(occupied);
        // 索引已移走才发现设置文件被占用时，两者都要回到原位置，解锁后可在原面板重试。
        settings.Save(output);
        using (File.Open(Path.Combine(output, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Click(options.Confirm);
            while (!options.IsEnabled) await Task.Delay(20);
            Check(options.Notice.Text.Contains("未能保存") && settings.IndexDirectory == null &&
                  UserSettings.Read(output).IndexDirectory == null && File.Exists(oldPath) && !File.Exists(occupied) &&
                  new LibraryIndex(oldPath).Load().Count == count, "设置保存失败后应还原索引和原配置");
        }
        await Commit(options);
        var moved = UserSettings.Read(output);
        Check(moved.Activation == (options.BatchMode.IsEnabled ? ActivationMode.Balanced : ActivationMode.Original)
              && moved.OnClose == CloseAction.Tray && moved.IndexDirectory == target && !File.Exists(oldPath)
              && new LibraryIndex(moved.IndexPath(output)).Load().Count == count, "变更索引位置后字库或设置丢失");
        Click(window.Moon);
        Click(window.SettingsButton);
        options = (Preferences)window.Overlay.Content;
        Click(options.AboutButton);
        await Settle();
        Save(window.Shell, output, settings.Dark ? "about-dark" : "about-light");
        Click(options.ReturnToSettings);
        options.BatchMode.SelectedIndex = (int)ActivationMode.Fast;
        options.Behavior.SelectedIndex = (int)CloseAction.Ask;
        Click(options.Reset);
        await Commit(options);
        Click(window.Moon);
        Check(File.Exists(oldPath) && settings.IndexDirectory == null && !File.Exists(moved.IndexPath(output)) &&
            UserSettings.Read(output).Activation == (options.BatchMode.IsEnabled ? ActivationMode.Fast : ActivationMode.Original),
            "恢复默认位置应把索引移回设置目录");

        bool Hits(Control target, FrameworkElement area)
        {
            var point = area.TranslatePoint(new Point(area.ActualWidth / 2, area.ActualHeight / 2), options);
            return options.InputHitTest(point) is DependencyObject hit && (hit == target || target.IsAncestorOf(hit));
        }

        void DragTitle(double x, double y) =>
            options.TitleGrip.RaiseEvent(new DragDeltaEventArgs(x, y) { RoutedEvent = Thumb.DragDeltaEvent });

        Rect DialogBounds()
        {
            window.Shell.UpdateLayout();
            return new Rect(options.Dialog.TranslatePoint(new Point(), options), options.Dialog.RenderSize);
        }

        void CheckBottomRight()
        {
            var corner = DialogBounds().BottomRight;
            Check((corner - new Point(options.ActualWidth - 8, options.ActualHeight - 8)).Length < 2,
                "越界拖动、缩小窗口或返回设置后对话框未贴合右下边缘");
        }

        async Task Commit(Preferences dialog)
        {
            Click(dialog.Confirm);
            while (!dialog.IsEnabled) await Task.Delay(20);
            Check(window.Overlay.Content == null, dialog.Notice.Text);
            await window.RefreshLibraryAsync();
        }
    }

    internal static IEnumerable<T> Children<T>(DependencyObject node) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T found) yield return found;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    internal static async Task Settle()
    {
        await Task.Delay(450);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    internal static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    internal static void Save(FrameworkElement root, string output, string name)
    {
        root.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2),
            (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        image.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, name + ".png"));
        encoder.Save(file);
    }

    internal static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
