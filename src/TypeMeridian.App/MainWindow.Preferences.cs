using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Data.Sqlite;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private bool movingIndex;
    private IInputElement? previousFocus;

    private void SettingsClick(object sender, RoutedEventArgs e) => OpenPreferences(false);

    private void OpenPreferences(bool asking)
    {
        if (Overlay.Content != null || closing) return;
        var panel = new Preferences(folder, settings, asking);
        if (!asking) ConnectUpdates(panel);
        panel.UpdateUsage(session.TemporaryBytes);
        panel.Cancel.Click += (_, _) => Dismiss();
        panel.Back.Click += (_, _) => Dismiss();
        panel.ToTray.Click += (_, _) => ChooseClose(CloseAction.Tray);
        panel.Quit.Click += (_, _) => ChooseClose(CloseAction.Exit);
        panel.Wordmark.Source = Wordmark.Source;
        panel.Explore.Click += (_, _) => OpenDirectory(settings.IndexDirectory ?? folder);
        panel.Licenses.Click += (_, _) => OpenDirectory(Path.Combine(AppContext.BaseDirectory, "Licenses"));
        panel.Confirm.Click += async (_, _) => await SavePreferences(panel);
        ShowOverlay(panel, panel.Cancel);

        void ChooseClose(CloseAction action)
        {
            if (panel.Remember.IsChecked == true) settings.OnClose = action;
            Dismiss();
            RequestClose(action);
        }
    }

    private void ShowOverlay(UserControl panel, Button cancel)
    {
        previousFocus = Keyboard.FocusedElement;
        Overlay.Content = panel;
        Overlay.Visibility = Visibility.Visible;
        panel.Loaded += (_, _) => cancel.Focus();
        Reveal(panel);
    }

    private void Dismiss()
    {
        if (movingIndex || cleaningCopies || closing) return;
        if (Overlay.Content is Preferences panel && (panel.Update.IsVisible || panel.About.IsVisible))
        {
            if (panel.Update.IsVisible)
            {
                if (updateOperation != null) { updateOperation.Cancel(); return; }
                if (panel.Download == null) updater.Clean();
                panel.ShowUpdate(false);
            }
            else
            {
                updateOperation?.Cancel();
                panel.ShowAbout(false);
            }
            return;
        }
        Overlay.Visibility = Visibility.Collapsed;
        Overlay.Content = null;
        if (previousFocus != null) Keyboard.Focus(previousFocus);
        previousFocus = null;
    }

    private async Task SavePreferences(Preferences panel)
    {
        string oldPath = settings.IndexPath(folder);
        string newPath = Path.Combine(panel.DirectoryPath, "catalog.sqlite");
        bool move = !Sources.Same(oldPath, newPath);
        if (move && Sources.Contains(updater.Work, newPath))
        {
            panel.Notice.Text = "更新临时目录不能用于保存索引。";
            return;
        }

        var oldAction = settings.OnClose;
        bool oldCheck = settings.CheckUpdatesOnStartup;
        var oldMode = settings.Activation;
        var mode = panel.BatchMode.IsEnabled ? (ActivationMode)panel.BatchMode.SelectedIndex : oldMode;
        string? oldDirectory = settings.IndexDirectory;
        bool resume = move && (scan != null || !File.Exists(oldPath) || library.Count == 0);
        saveDelay.Stop();
        try
        {
            if (move)
            {
                // 等索引线程结束事务、释放文件之后再移动。期间仍能绘制进度和窗口。
                movingIndex = true;
                panel.IsEnabled = false;
                panel.Confirm.Content = "正在移动…";
                scan?.Cancel();
                if (refreshTask != null) await refreshTask;
                await Task.Run(() => index.MoveTo(newPath));
                settings.IndexDirectory = Sources.Same(folder, panel.DirectoryPath) ? null : panel.DirectoryPath;
            }
            settings.OnClose = (CloseAction)panel.Behavior.SelectedIndex;
            settings.CheckUpdatesOnStartup = panel.AutoCheck.IsChecked == true;
            settings.Activation = mode;
            settings.Expanded = expanded.ToList();
            try { settings.Save(folder); }
            catch
            {
                settings.OnClose = oldAction;
                settings.CheckUpdatesOnStartup = oldCheck;
                settings.Activation = oldMode;
                settings.IndexDirectory = oldDirectory;
                if (move) index.MoveTo(oldPath);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            panel.Notice.Text = "未能保存设置  " + ex.Message;
            if (resume) _ = RefreshLibraryAsync();
            return;
        }
        finally
        {
            movingIndex = false;
            panel.IsEnabled = true;
            panel.Confirm.Content = "保存";
        }
        Dismiss();
        if (resume) await RefreshLibraryAsync(true);
        else Status.Text = "设置已保存";
    }
}
