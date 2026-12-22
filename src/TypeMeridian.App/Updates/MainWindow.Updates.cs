using System.IO;
using System.Net.Http;
using System.Windows;
using Microsoft.Win32;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private static readonly Version CurrentVersion = typeof(MainWindow).Assembly.GetName().Version!;
    private readonly UpdateInstaller updater;
    private UpdateRelease? available;
    private CancellationTokenSource? updateOperation;

    private void ConnectUpdates(Preferences panel)
    {
        panel.AutoCheck.IsChecked = settings.CheckUpdatesOnStartup;
        panel.AutoCheck.IsEnabled = ReleaseFeed.Default.Configured;
        panel.ReturnToSettings.Click += (_, _) => Dismiss();
        panel.CheckUpdate.Click += async (_, _) =>
        {
            if (available != null) PresentRelease(panel, available);
            else await CheckForUpdateAsync(panel);
        };
        panel.LocalUpdate.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "选择墨衡便携版更新包", Filter = "墨衡便携版 (*.zip)|*.zip" };
            if (picker.ShowDialog(this) == true) await SelectPackageAsync(panel, picker.FileName);
        };
        panel.Later.Click += (_, _) => Dismiss();
        panel.Install.Click += async (_, _) => await InstallAsync(panel);
        if (available != null) panel.CheckUpdate.Content = $"查看 v{available.Version}";
    }

    private void ReleaseClick(object sender, RoutedEventArgs e)
    {
        if (available == null || Overlay.Content != null || closing) return;
        OpenPreferences(false);
        if (Overlay.Content is not Preferences panel) return;
        panel.ShowAbout(true);
        PresentRelease(panel, available);
    }

    // 后台仅查询元数据。记录尝试时间，离线时频繁重开也不会反复请求。
    private async Task CheckForUpdateAsync(Preferences? panel = null)
    {
        var feed = ReleaseFeed.Default;
        if (panel == null && (!settings.CheckUpdatesOnStartup || !feed.Configured || closing ||
            DateTimeOffset.UtcNow - settings.LastUpdateCheck < TimeSpan.FromDays(1))) return;
        if (!feed.Configured)
        {
            Notice(panel!, "尚未配置发布仓库，可使用本地更新包。");
            return;
        }
        if (updateOperation != null)
        {
            if (panel != null) Notice(panel, "正在检查更新…");
            return;
        }
        settings.LastUpdateCheck = DateTimeOffset.UtcNow;
        SaveLater();
        using var cancel = new CancellationTokenSource();
        if (panel != null)
        {
            updateOperation = cancel;
            panel.CheckUpdate.IsEnabled = panel.LocalUpdate.IsEnabled = false;
            Notice(panel, "正在检查更新…");
        }
        try
        {
            var release = await feed.CheckAsync(CurrentVersion, cancel.Token);
            if (closing || cancel.IsCancellationRequested) return;
            if (release == null)
            {
                if (panel != null) Notice(panel, "已是最新版本");
                return;
            }
            available = release;
            NewRelease.Content = $"新版 v{release.Version}";
            NewRelease.Visibility = Visibility.Visible;
            if (panel != null) PresentRelease(panel, release);
        }
        catch (Exception ex) when (UpdateError(ex))
        {
            if (panel != null) Notice(panel, cancel.IsCancellationRequested ? "已取消" : "检查失败，请稍后重试。");
        }
        finally
        {
            if (panel != null)
            {
                panel.CheckUpdate.IsEnabled = panel.LocalUpdate.IsEnabled = true;
                updateOperation = null;
            }
        }
    }

    private static void Notice(Preferences panel, string text)
    {
        panel.CheckNotice.Text = text;
        panel.CheckNotice.Visibility = Visible(text.Length > 0);
    }

    internal void PresentRelease(Preferences panel, UpdateRelease release)
    {
        panel.CheckUpdate.Content = $"查看 v{release.Version}";
        PresentUpdate(panel, release.Version, $"GitHub Releases   ·   {release.Published.LocalDateTime:yyyy-MM-dd}",
            release.Size, release.Notes.Length == 0 ? "此版本未提供更新说明。" : release.Notes, release);
    }

    private void PresentUpdate(Preferences panel, Version version, string source, long bytes, string notes,
        UpdateRelease? download = null)
    {
        Notice(panel, "");
        panel.UpdateVersion.Text = $"墨衡  {panel.VersionLabel.Text}  →  v{version}";
        panel.UpdateSource.Text = $"{source}   ·   {bytes / 1048576d:0.00} MiB";
        panel.ReleaseNotes.Text = notes;
        panel.FontWarning.Visibility = Visible(changingFonts != null || session.HasRequests);
        panel.UpdateNotice.Text = "";
        panel.DownloadFill.ScaleX = 0;
        panel.Install.Content = download == null ? "更新并重启" : "下载并更新";
        panel.ShowUpdate(true, download);
    }

    internal async Task SelectPackageAsync(Preferences panel, string file)
    {
        if (updateOperation != null) return;
        using var cancel = updateOperation = new CancellationTokenSource();
        panel.CheckUpdate.IsEnabled = panel.LocalUpdate.IsEnabled = false;
        Notice(panel, "正在检查本地更新包…");
        try
        {
            var version = await ExtractAsync(file, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (closing || panel != Overlay.Content || !panel.About.IsVisible)
            {
                updater.Clean();
                return;
            }
            var size = new FileInfo(file).Length;
            PresentUpdate(panel, version, "本地更新包", size,
                $"{Path.GetFileName(file)}\n请确认更新包来自可信的发布渠道。");
        }
        catch (Exception ex) when (UpdateError(ex))
        {
            updater.Clean();
            Notice(panel, cancel.IsCancellationRequested ? "已取消" : "无法使用更新包 · " + ex.Message);
        }
        finally
        {
            panel.CheckUpdate.IsEnabled = panel.LocalUpdate.IsEnabled = true;
            updateOperation = null;
        }
    }

    private Task<Version> ExtractAsync(string file, CancellationToken token) => Task.Run(() =>
    {
        updater.Prepare();
        return PortablePackage.Extract(file, updater.Stage, CurrentVersion, token);
    }, token);

    internal async Task InstallAsync(Preferences panel)
    {
        if (updateOperation != null || closing || panel != Overlay.Content || !panel.Update.IsVisible) return;
        if (panel.Behavior.SelectedIndex != (int)settings.OnClose ||
            (panel.BatchMode.IsEnabled && panel.BatchMode.SelectedIndex != (int)settings.Activation) ||
            panel.AutoCheck.IsChecked != settings.CheckUpdatesOnStartup ||
            !Sources.Same(panel.DirectoryPath, Path.TrimEndingDirectorySeparator(settings.IndexDirectory ?? folder)))
        {
            panel.UpdateNotice.Text = "设置尚未保存，请先返回设置保存更改。";
            return;
        }

        using var cancel = updateOperation = new CancellationTokenSource();
        var release = panel.Download;
        panel.Install.IsEnabled = false;
        panel.Later.Content = "取消";
        try
        {
            panel.UpdateNotice.Text = "";
            if (release != null)
            {
                updater.Prepare();
                panel.Install.Content = "正在下载…";
                var progress = new Progress<double>(value =>
                {
                    if (updateOperation == cancel && !closing) panel.DownloadFill.ScaleX = value;
                });
                await ReleaseFeed.Default.DownloadAsync(release, updater.Download, progress, cancel.Token);
                panel.Install.Content = "正在检查…";
                var version = await Task.Run(() =>
                    PortablePackage.Extract(updater.Download, updater.Stage, CurrentVersion, cancel.Token));
                if (ReleaseFeed.Compare(version, release.Version) != 0)
                    throw new InvalidDataException("更新包与发布版本不一致。");
            }
            cancel.Token.ThrowIfCancellationRequested();
            panel.Install.Content = "正在重启…";
            panel.DownloadFill.ScaleX = 1;
            await ExitAsync(updating: true);
            if (!closing) panel.UpdateNotice.Text = Status.Text;
        }
        catch (Exception ex) when (UpdateError(ex))
        {
            panel.UpdateNotice.Text = cancel.IsCancellationRequested ? "已取消更新" : "更新失败 · " + ex.Message;
        }
        finally
        {
            updateOperation = null;
            if (!closing)
            {
                if (release != null) updater.Clean();
                panel.DownloadFill.ScaleX = 0;
                panel.Install.IsEnabled = true;
                panel.Install.Content = release == null ? "更新并重启" : "下载并更新";
                panel.Later.Content = "稍后再说";
            }
        }
    }

    private static bool UpdateError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or HttpRequestException or OperationCanceledException;
}
