using System.Windows.Controls;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;
using IconPath = System.Windows.Shapes.Path;

namespace TypeMeridian.Tests;

internal static class FolderTests
{
    public static async Task Run(MainWindow window, string output, UserSettings settings)
    {
        // 启停和浏览都会重建目录树，每次取当前按钮，避免点击已被回收的旧控件。
        IEnumerable<Button> Powers() => Children<Button>(window.Navigation).Where(b => b.Name == "FolderPower");
        Button Power(DirectoryNode node) => Powers().Single(b => ((DirectoryNode)b.Tag).Key == node.Key);
        IEnumerable<Button> Buttons(DirectoryNode node) =>
            ((DockPanel)Power(node).Parent).Children.OfType<Button>();
        Button Category(string title) => Children<Button>(window.Navigation)
            .Single(b => b.Content is DockPanel panel && panel.Children.OfType<TextBlock>().Any(t => t.Text == title));
        string ActiveCount() => ((DockPanel)Category("已启用").Content).Children.OfType<TextBlock>()
            .Single(t => DockPanel.GetDock(t) == Dock.Right).Text;
        FontRecord[] Faces() => window.Rows.Items.Cast<FontRow>().SelectMany(r => r.Variants).ToArray();

        var library = Faces();
        var root = Powers().Select(b => (DirectoryNode)b.Tag).Single(n => n.IsRoot && n.Root == settings.Roots[0]);
        var sample = library.FirstOrDefault(f => root.Files.Contains(f.Path) && f.PostScript == "toolboxHeiGB18030-Medium");
        var branch = root.Children.Values.Where(n => n.Files.Count > 1 && n.Files.Count < root.Files.Count)
            .OrderByDescending(n => sample != null && n.Files.Contains(sample.Path)).ThenByDescending(n => n.Faces).First();
        var counters = Children<TextBlock>(window.Navigation).Where(t => t.Name == "FolderCount").ToArray();
        Check(counters.Length == Powers().Count(), "目录行缺少数字");
        foreach (var counter in counters)
        {
            var node = (DirectoryNode)counter.Tag;
            var expected = library.Count(face => node.Files.Contains(face.Path));
            Check(counter.Text == expected.ToString("N0") && DockPanel.GetDock(counter) == Dock.Right,
                $"目录 {node.Name} 应在右侧按字面统计全部子目录，含集合中的每一款");
        }

        Click(Buttons(branch).Single(b => b.Content is TextBlock));
        await Settle();
        Check(ActiveCount() == "0" && Faces().Length == branch.Faces &&
              Faces().All(f => branch.Files.Contains(f.Path)), "点目录名应只浏览该分支，不启用字体");
        Check(Children<IconPath>(Power(branch)).Count() == 1, "未启用的文件夹应显示空心轮廓");
        var selected = ((FontRow)window.Rows.SelectedItem).Face;
        Click(window.SummaryPower);
        await WaitForCount(selected.FaceCount);
        Check(Partial(branch) && Partial(root),
            "单文件启用后，本级与上级目录均应部分启用");
        Save(window.Shell, output, "folder-partial");

        Click(Buttons(root).Single(b => b.ToolTip as string == "折叠"));
        await Settle();
        Check(!Powers().Any(b => ((DirectoryNode)b.Tag).Key == branch.Key) && Partial(root),
            "折叠根目录应隐藏子目录并保留部分启用状态");
        Click(Buttons(root).Single(b => b.ToolTip as string == "展开"));
        await Settle();
        Check(ActiveCount() == selected.FaceCount.ToString("N0") && Partial(branch),
            "重新展开后原先启用的字面应保持不变");

        Click(Power(branch));
        Check(window.CancelActivation.IsVisible, "批量启用没有显示进度和取消操作");
        Click(window.CancelActivation);
        await WaitForCount(selected.FaceCount);
        Check(Partial(branch) && window.Status.Text.Contains("已取消"), "取消应保留先前启用的字体");
        Click(Power(branch));
        await Task.Delay(Math.Min(450, branch.Files.Count * 6));
        Check(window.Activity.IsVisible && window.ActivityFill.ScaleX > 0, "没有显示已完成文件的进度");
        Save(window.Shell, output, "folder-progress");
        await WaitForCount(branch.Faces);
        Check(window.Rows.Items.Cast<FontRow>().All(r => r.Active) && Partial(root) &&
              Children<IconPath>(Power(branch)).First().Fill == Theme.Brush("Jade") &&
              Power(branch).ToolTip is string tip && tip.Contains("点击全部停用"),
            "点击部分启用的文件夹应补齐该分支，父目录仍应部分启用");
        Save(window.Shell, output, "folder-active");
        Click(Power(branch));
        await WaitForCount(0);
        Check(Children<IconPath>(Power(branch)).Count() == 1 && Children<IconPath>(Power(root)).Count() == 1,
            "整组关闭后上下级目录都应恢复空心图标");

        // 一个单文件请求和另一分支的请求要能从「已启用」一起释放。
        var sibling = root.Children.Values.Where(n => n != branch && n.Files.Count > 0).MinBy(n => n.Files.Count)!;
        Click(window.SummaryPower);
        await WaitForCount(selected.FaceCount);
        Click(Power(sibling));
        await WaitForCount(selected.FaceCount + sibling.Faces);
        Click(Category("已启用"));
        await Settle();
        Check(Faces().Length == selected.FaceCount + sibling.Faces, "已启用列表应包含两处的全部字面");
        Click(Children<Button>(window.Navigation).Single(b => b.Name == "ReleaseAllFonts"));
        await WaitForCount(0);
        Check(window.Rows.Items.Count == 0 && !Children<Button>(window.Navigation).Any(b => b.Name == "ReleaseAllFonts"),
            "全部停用后应清空已启用列表并隐藏停用按钮");
        Click(Category("总字库"));
        await Settle();
        Check(Faces().Length == library.Length && ActiveCount() == "0", "返回总字库后不应残留启用请求");

        bool Partial(DirectoryNode node) => Children<IconPath>(Power(node)).First().Fill == Theme.Brush("Wash");

        async Task WaitForCount(int count)
        {
            var text = count.ToString("N0");
            for (int i = 0; i < 200 && ActiveCount() != text; i++) await Task.Delay(50);
            await Settle();
            Check(ActiveCount() == text, $"目录切换后已启用字面数应为 {text}，实际为 {ActiveCount()}");
        }
    }
}
