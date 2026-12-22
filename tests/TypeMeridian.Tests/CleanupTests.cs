using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class CleanupTests
{
    public static void Run(string output)
    {
        var dir = Directory.CreateDirectory(Path.Combine(output, "清理测试")).FullName;
        FontRecord Sample(string name)
        {
            var path = Path.Combine(dir, name + ".ttc");
            File.WriteAllBytes(path, [1, 2, 3]);
            return new FontRecord(path, 0, File.GetLastWriteTimeUtc(path).Ticks, 3, 2, "样例", "Regular",
                "Demo", "", "1", "Demo", "Demo", 400, 3, 3);
        }

        var keep = Sample("保留");
        var good = Sample("改名");
        var busy = Sample("占用");
        var skipped = Sample("未勾选");
        var changed = Sample("替换");
        var group = new DuplicateGroup([keep, good, busy, skipped, changed], true, false);
        var attempted = new List<string>();
        void Recycle(string path)
        {
            attempted.Add(path);
            if (path == busy.Path) throw new IOException("正在使用");
            File.Move(path, path + ".recycled");
        }
        static void Unexpected(string path) => throw new InvalidOperationException($"不应操作 {path}");

        File.WriteAllBytes(changed.Path, [1, 2, 4]);
        File.SetLastWriteTimeUtc(changed.Path, new DateTime(changed.LastWriteTicks, DateTimeKind.Utc));
        var result = DuplicateCleanup.Apply(group, keep, [busy, good, changed], Recycle, Unexpected);
        Check(result.Removed.SequenceEqual([good]) && result.Errors.Length == 2 &&
              attempted.SequenceEqual([busy.Path, good.Path]), "只可回收仍然相同的勾选项，失败后不能转为永久删除");
        Check(File.Exists(keep.Path) && File.Exists(skipped.Path) && File.Exists(good.Path + ".recycled"),
              "保留项和未勾选项应留在原处");
        var settings = new UserSettings { Stars = [good.Key, good.Path + "#1", busy.Key] };
        settings.Styles["Demo"] = good.Path + "#1";
        DuplicateCleanup.TransferPreferences(settings, keep, result);
        Check(settings.Stars.SetEquals([keep.Key, keep.Path + "#1", busy.Key]) &&
              settings.Styles["Demo"] == keep.Path + "#1", "集合内所有字面的收藏和样式应跟随保留项");

        File.Move(keep.Path, keep.Path + ".moved");
        Check(DuplicateCleanup.Apply(group, keep, [skipped], Unexpected, Unexpected).Errors.Length == 1,
              "保留项缺失必须阻止处理");
        void Reject(DuplicateGroup set, FontRecord file)
        {
            try { DuplicateCleanup.Apply(set, keep, [file], Unexpected, Unexpected); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("保留")) { return; }
            throw new InvalidOperationException("不应允许处理保留项、其他组或内容不同的字体");
        }
        Reject(group, keep);
        Reject(group with { Identical = false }, busy);
        Reject(group, Sample("其他组"));
    }

    // 只在本次测试输出目录内建立字库。传入的制样文件保持原状。
    public static async Task CheckDialog(string output, string demo)
    {
        await CheckAliases(output, demo);
        string root = Path.Combine(output, "临时字库");
        foreach (string name in new[] { "常用", "旧目录", "备用" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name));
            File.Copy(demo, Path.Combine(folder.FullName, "Demo.ttf"));
        }
        var index = new LibraryIndex(Path.Combine(output, "test.sqlite"));
        Task<IReadOnlyList<FontRecord>> Reload() =>
            Task.FromResult(index.Refresh([root], new Progress<IndexProgress>(), default));
        var library = await Reload();
        Check(library.Count == 3, "合成字体未正常载入");
        SearchResultsTests.SameShape(library);
        var session = new SessionFonts((_, _) => true);
        var busy = library.Single(f => f.Path.Contains("备用"));
        await session.ApplyAsync(root, [busy.Path], true);

        Theme.Apply(true);
        var page = new DuplicateView("TYPE TEST");
        using var source = new HwndSource(new HwndSourceParameters("Cleanup.Tests", 980, 706)
            { WindowStyle = unchecked((int)0x80000000) });
        source.SizeToContent = SizeToContent.WidthAndHeight;
        var grid = new Grid { Width = 980, Height = 706 };
        grid.Children.Add(page);
        source.RootVisual = grid;
        await page.InspectAsync(Reload);
        await Settle();
        Save(grid, output, "cleanup-list");

        DuplicateGroup? group = null;
        FontRecord? keep = null;
        page.KeepRequested += (g, f) => { group = g; keep = f; };
        var choices = Children<Button>(page.Copies).Where(button => button.Name == "Keep").ToArray();
        int selected = library.ToList().FindIndex(f => f.Path.Contains("常用"));
        Click(choices[selected]);
        Check(keep == library[selected] && group is { Identical: true }, "应保留用户点击的那一份");
        var dialog = new CleanupDialog(group!, keep!, session);
        grid.Children.Add(dialog);
        await Settle();
        Check(dialog.Selected.Length == 1 && dialog.Selected[0].Path.Contains("旧目录"), "临时启用项必须保持原状");
        Save(grid, output, "cleanup-confirm");
        var choice = Children<CheckBox>(dialog).Single(c => c.IsEnabled);
        choice.IsChecked = false;
        Click(choice);
        Check(!dialog.Confirm.IsEnabled && dialog.Selected.Length == 0, "取消勾选应阻止清理");
        choice.IsChecked = true;
        Click(choice);

        // 仅模拟已安装路径的展示与选择，不在该目录读取或写入文件。
        var installed = keep! with { Path = Path.Combine(Sources.UserPath, "MeridianDemo-Test.ttf") };
        var uninstall = new CleanupDialog(new DuplicateGroup([keep, installed], true, true), keep, session);
        grid.Children.Remove(dialog);
        grid.Children.Add(uninstall);
        await Settle();
        Check(!uninstall.Confirm.IsEnabled && uninstall.Selected.Length == 0 && uninstall.Warning.IsVisible,
            "永久卸载必须显式勾选");
        var permanent = Children<CheckBox>(uninstall).Single();
        permanent.IsChecked = true;
        Click(permanent);
        Check(uninstall.Confirm.Content.ToString()!.Contains("永久卸载"), "永久卸载应明确标注");
        Save(grid, output, "uninstall-confirm");
        grid.Children.Remove(uninstall);

        var moved = DuplicateCleanup.Apply(group!, keep, dialog.Selected,
            file => File.Move(file, Path.Combine(output, "模拟回收站.ttf")),
            _ => throw new InvalidOperationException("普通目录不应调用永久卸载"));
        var removed = moved.Removed.Single();
        var settings = new UserSettings { Stars = [removed.Key], Styles = { [removed.FamilyKey] = removed.Key } };
        settings.Save(output);
        var window = new MainWindow(output, settings, session);
        using (File.Open(Path.Combine(output, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            string errors = await window.RefreshAfterCleanupAsync(page, keep, moved, Reload);
            Check(page.Note.Text.Contains("设置未保存") && errors.Contains("设置未保存") &&
                  settings.Stars.SetEquals([keep.Key]) && UserSettings.Read(output).Stars.SetEquals([removed.Key]),
                "不能让重扫掩盖清理后的设置保存失败");
        }
        Click(window.SettingsButton);
        Click(((Preferences)window.Overlay.Content).Confirm);
        var retried = UserSettings.Read(output);
        Check(retried.Stars.SetEquals([keep.Key]) && retried.Styles[keep.FamilyKey] == keep.Key,
            "解除占用后应能保存已转移的收藏和字重");
        Check(moved.Removed.Length == 1 && page.Copies.Items.Count == 2 &&
            new LibraryIndex(Path.Combine(output, "test.sqlite")).Load().Count == 2 &&
            session.Enabled(busy.Path) && File.Exists(keep.Path), "处理后字库、查重结果和保留文件应一致");
    }

    private static async Task CheckAliases(string output, string demo)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "联接字库")).FullName;
        var original = Directory.CreateDirectory(Path.Combine(root, "original"));
        File.Copy(demo, Path.Combine(original.FullName, "Demo.ttf"));
        // mklink /J 不需要开启 Windows 开发者模式。两个相对目录均在本次测试目录中。
        using var link = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c mklink /J alias original")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
        })!;
        await link.WaitForExitAsync();
        Check(link.ExitCode == 0, "无法创建测试目录联接");
        string alias = Path.Combine(root, "alias");
        try
        {
            var index = new LibraryIndex(Path.Combine(output, "联接.sqlite"));
            var files = index.Refresh([root, alias], new Progress<IndexProgress>(), default);
            Check(files.Count == 2 && DuplicateFonts.Find(files, default).Groups.Length == 0,
                "通过目录联接重复收录的同一份字体不能出现在清理列表里");
            var keep = files.Single(f => Sources.Contains(original.FullName, f.Path));
            var other = files.Single(f => Sources.Contains(alias, f.Path));
            static void Unexpected(string path) => throw new InvalidOperationException($"不应操作 {path}");
            var stale = DuplicateCleanup.Apply(new DuplicateGroup([keep, other], true, true), keep,
                [other], Unexpected, Unexpected);
            Check(stale.Removed.Length == 0 && stale.Errors.Single().Contains("同一文件") &&
                  File.Exists(keep.Path) && File.Exists(other.Path), "确认时必须再次保护保留项的别名");

            string copy = Path.Combine(root, "独立副本.ttf");
            File.Copy(demo, copy);
            var library = index.Refresh([root], new Progress<IndexProgress>(), default);
            var group = DuplicateFonts.Find(library, default).Groups.Single(g => g.Identical);
            Check(group.Faces.Length == 2, "同一文件有两个路径时仍应检出独立副本");
            var independent = group.Faces.Single(f => f.Path == copy);
            var target = group.Faces.Single(f => f.Path != copy);
            var hidden = files.Single(f => f.Path != target.Path);
            var session = new SessionFonts((_, _) => true);
            await session.ApplyAsync(root, [hidden.Path], true);
            Check(new CleanupDialog(group, independent, session).Selected.Length == 0,
                "别名已启用的文件不能清理");
            await session.ReleaseAsync();
            var dialog = new CleanupDialog(group, independent, session);
            var moved = DuplicateCleanup.Apply(group, independent, dialog.Selected,
                path => File.Move(path, Path.Combine(output, "联接模拟回收站.ttf")), Unexpected);
            var settings = new UserSettings { Stars = [hidden.Key] };
            DuplicateCleanup.TransferPreferences(settings, independent, moved);
            Check(moved.Removed.Length == 1 && settings.Stars.SetEquals([independent.Key]) &&
                  File.Exists(copy) && !File.Exists(keep.Path) && !File.Exists(other.Path),
                "仅回收一份独立文件，消失的别名收藏也应跟随保留项");
        }
        finally { Directory.Delete(alias); }
    }
}
