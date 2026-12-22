using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private ContextMenu? trayMenu;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (released) return;
        e.Cancel = true;
        // Alt+F4 和任务栏关闭也走同一个入口。离开原生 Closing 回调后才能隐藏窗口。
        if (!closing && IsEnabled) Dispatcher.InvokeAsync(() => RequestClose());
    }

    private void RequestClose(CloseAction? choice = null)
    {
        if (closing || movingIndex || cleaningCopies) return;
        if (Overlay.Content != null) { Dismiss(); return; }
        switch (choice ?? settings.OnClose)
        {
            case CloseAction.Tray:
                SaveBounds();
                MinimizeToTray();
                break;
            case CloseAction.Exit:
                _ = ExitAsync();
                break;
            default:
                OpenPreferences(true);
                break;
        }
    }

    private bool SaveBounds()
    {
        saveDelay.Stop();
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty && double.IsFinite(bounds.X) && double.IsFinite(bounds.Y))
        {
            settings.Width = bounds.Width;
            settings.Height = bounds.Height;
            settings.Left = bounds.Left;
            settings.Top = bounds.Top;
        }
        return Save();
    }

    private void MinimizeToTray()
    {
        tray ??= CreateTrayIcon();
        tray.Visible = true;
        Hide();
    }

    internal Forms.NotifyIcon CreateTrayIcon()
    {
        using var asset = Application.GetResourceStream(
            new Uri("/TypeMeridian.App;component/Assets/moheng.ico", UriKind.Relative)).Stream;
        var icon = new Forms.NotifyIcon
        {
            Text = "墨衡 · TypeMeridian",
            Icon = new System.Drawing.Icon(asset, Forms.SystemInformation.SmallIconSize)
        };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) RestoreWindow();
            else if (e.Button == Forms.MouseButtons.Right)
            {
                trayMenu ??= CreateTrayMenu();
                trayMenu.IsOpen = true;
            }
        };
        return icon;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    internal ContextMenu CreateTrayMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("ActionMenu"), Placement = PlacementMode.MousePoint, MinWidth = 190
        };
        // 主窗口已隐藏，让菜单本身接收键盘焦点，点到其他窗口时也能正常收起。
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is HwndSource source) SetForegroundWindow(source.Handle);
            menu.Focus();
        };
        void Add(string title, string glyph, RoutedEventHandler click)
        {
            var item = new MenuItem { Header = title, Icon = MenuIcon(glyph), MinHeight = 36, Margin = new Thickness(0, 1, 0, 1) };
            item.Click += click;
            menu.Items.Add(item);
        }
        Add("打开墨衡", "\uE8A7", (_, _) => RestoreWindow());
        Add("设置", "\uE713", (_, _) => { RestoreWindow(); OpenPreferences(false); });
        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuSeparator") });
        Add("退出并停用临时字体", "\uE7E8", async (_, _) => await ExitAsync());
        return menu;
    }

    internal void RestoreWindow()
    {
        if (closing) return;
        if (trayMenu != null) trayMenu.IsOpen = false;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (tray != null) tray.Visible = false;
    }

    private void RemoveTrayIcon()
    {
        if (tray == null) return;
        tray.Visible = false;
        if (trayMenu != null) trayMenu.IsOpen = false;
        trayMenu = null;
        tray.Icon?.Dispose();
        tray.Dispose();
        tray = null;
    }

    // 真正退出才撤销本程序的临时启用。系统已安装字体和其他应用的请求不归此会话管理。
    private async Task ExitAsync(bool updating = false)
    {
        if (closing || movingIndex || cleaningCopies) return;
        if (updating && session.RecoveryProblem is { } issue)
        {
            Status.Text = "字体会话尚未恢复，暂不能更新。 " + issue;
            return;
        }
        if (!updating) updateOperation?.Cancel();
        if (!SaveBounds())
        {
            if (updating) return;
            // 清理后转移的收藏和字重可能只保存在当前窗口。允许解除占用后再退出。
            RestoreWindow();
            if (MessageBox.Show(this, $"{Status.Text}\n本次未保存的更改将丢失。仍要退出墨衡吗？",
                "墨衡", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        closing = true;
        scan?.Cancel();
        finder?.Cancel();
        inputDelay.Stop();
        IsEnabled = false;
        Status.Text = "正在停用临时字体…";
        activation?.Cancel();
        // 整个目录的请求在批量操作完成后才登记，提前释放会漏掉最后一批。
        string? problem = null;
        try
        {
            if (changingFonts != null) await changingFonts;
            var release = session.ReleaseAsync();
            StartActivity("正在退出 · 停用临时字体", false);
            var errors = await release;
            if (errors.Count > 0) problem = $"{errors.Count} 个字体文件暂未能停用";
            else if (session.CleanupPending) problem = "临时集合仍被其他应用占用";
            else problem = session.SaveProblem;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = "临时字体清理未完成 · " + ex.Message;
        }
        StopActivity();
        if (refreshTask != null) await refreshTask;
        // 更新必须等设置落盘、索引关闭、守护进程释放字体，任一环节失败都不替换文件。
        if (updating && problem == null)
        {
            try { await updater.HandOffAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
                or OperationCanceledException or InvalidOperationException)
            {
                problem = "更新进程未能启动 · " + ex.Message;
            }
        }
        if (problem != null)
        {
            closing = false;
            IsEnabled = true;
            if (!updating) RestoreWindow();
            RefreshNavigation();
            Rebuild();
            finder?.RefreshState();
            Status.Text = problem;
            if (updating) return;
            if (MessageBox.Show(this, $"{Status.Text}。可以先关闭使用它们的应用，再重试退出。\n仍要退出墨衡吗？",
                "墨衡", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            closing = true;
        }
        released = true;
        await Dispatcher.InvokeAsync(Close);
    }
}
