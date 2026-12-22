using System.IO;
using System.Windows;
using System.Windows.Interop;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class UpdatePanelTests
{
    internal static async Task RunAsync(string output, string oldPublish, string newZip)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "更新界面")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "UserData")).FullName;
        File.Copy(Path.Combine(oldPublish, "TypeMeridian.files"), Path.Combine(root, "TypeMeridian.files"));
        var installer = new UpdateInstaller(root);
        string existing = Path.Combine(Directory.CreateDirectory(installer.Work).FullName, "catalog.sqlite");
        File.WriteAllText(existing, "自选位置");
        installer.Clean();
        Check(File.ReadAllText(existing) == "自选位置", "同名目录中的用户索引被清理");
        File.Delete(existing);
        Directory.Delete(installer.Work);

        // 不显示主窗口，不触发启动扫描。仅让模拟接口接受启用、拒绝停用。
        var session = new SessionFonts((_, enable) => enable);
        await session.ApplyAsync(root, [Path.Combine(root, "样本.ttf")], true);
        var window = new MainWindow(folder, new UserSettings { Dark = true }, session);
        using var source = new HwndSource(new HwndSourceParameters("UpdateTests", 840, 610)
            { WindowStyle = unchecked((int)0x80000000) });
        source.SizeToContent = SizeToContent.WidthAndHeight;
        window.Shell.Width = 840;
        window.Shell.Height = 610;
        window.Loading.Visibility = Visibility.Collapsed;
        source.RootVisual = window.Shell;
        Click(window.SettingsButton);
        var panel = (Preferences)window.Overlay.Content;
        Click(panel.AboutButton);
        await Settle();
        Check(panel.AutoCheck.IsChecked == false, "默认打开了联网检查");
        Save(window.Shell, output, "about");
        if (!ReleaseFeed.Default.Configured)
        {
            Click(panel.CheckUpdate);
            Check(panel.CheckNotice.Text.Contains("本地更新包"), "未配置仓库时应提示本地更新");
        }

        // 在解压结果回到界面线程前返回设置，或紧接着关闭整个面板。
        foreach (bool close in new[] { false, true })
        {
            var pending = window.SelectPackageAsync(panel, newZip);
            Click(panel.ReturnToSettings);
            if (close) Click(panel.Back);
            await pending;
            Check(panel.Options.Visibility == Visibility.Visible && panel.Update.Visibility == Visibility.Collapsed
                  && !Directory.Exists(installer.Work), "返回设置后仍展示了更新页或保留了本地暂存包");
            if (close)
            {
                Check(window.Overlay.Content == null, "取消检查后无法关闭设置");
                Click(window.SettingsButton);
                panel = (Preferences)window.Overlay.Content!;
            }
            Click(panel.AboutButton);
            window.Shell.UpdateLayout();
            Check(panel.About.IsVisible, "返回设置后无法再次打开关于页");
        }
        var release = new UpdateRelease(new Version(0, 3), "模拟新版", DateTimeOffset.Now,
            new FileInfo(newZip).Length, new Uri("https://example.invalid/"));
        window.PresentRelease(panel, release);
        Check(panel.Update.IsVisible && panel.Download == release && panel.UpdateVersion.Text.Contains("v0.3")
              && Equals(panel.Install.Content, "下载并更新"),
            "线上更新不应使用已取消的 v0.2 本地包");
        Click(panel.Later);
        Check(panel.About.IsVisible && panel.Download == null, "返回关于页后仍保留待下载版本");

        await window.SelectPackageAsync(panel, newZip);
        window.Shell.UpdateLayout();
        Check(panel.Update.IsVisible && panel.Download == null && panel.FontWarning.IsVisible
              && panel.UpdateVersion.Text.Contains("v0.2"),
            "未显示本地包版本或临时字体提示");
        Save(window.Shell, output, "local-update");
        Click(panel.Later);
        Check(!Directory.Exists(installer.Work) && File.Exists(newZip) && session.HasRequests, "取消更新影响了原始 ZIP 或字体会话");

        await window.SelectPackageAsync(panel, newZip);
        panel.Behavior.SelectedIndex = (int)CloseAction.Tray;
        await window.InstallAsync(panel);
        Check(panel.UpdateNotice.Text.Contains("尚未保存") && session.HasRequests, "未保存草稿不应直接重启");
        panel.Behavior.SelectedIndex = (int)CloseAction.Ask;
        await window.InstallAsync(panel);
        Check(window.IsEnabled && !window.IsVisible && session.HasRequests && panel.UpdateNotice.Text.Contains("未能停用")
              && !installer.RecoveryPending, "字体未停用时必须中止更新");
        Click(panel.Cancel);
        Check(!Directory.Exists(installer.Work), "退出更新面板留下临时目录");

        window.PresentRelease(panel, new UpdateRelease(new Version(0, 2), "模拟发布说明\n\n改善字库浏览和预览体验。",
            new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero), new FileInfo(newZip).Length, new Uri("https://example.invalid/")));
        Save(window.Shell, output, "online-update");
        Check(panel.Dialog.ActualHeight < panel.ActualHeight && panel.ReleaseNotes.Text.Contains("模拟发布说明"),
            "最小窗口下更新信息显示异常");
        Console.WriteLine("离屏更新面板通过，返回取消、切换更新来源、未保存草稿、停用失败中止、同名目录保护正常");
    }
}
