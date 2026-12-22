using System.Windows;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private bool cleaningCopies;

    private void ConfirmCleanup(DuplicateView page, DuplicateGroup group, FontRecord keep,
        Func<Task<IReadOnlyList<FontRecord>>> reload)
    {
        if (Overlay.Content != null || closing || !group.Identical) return;
        if (session.RecoveryProblem != null)
        {
            page.Note.Text = "尚无法确认哪些字体已启用，请恢复字体会话后再清理副本。";
            return;
        }
        if (changingFonts != null || scan != null)
        {
            page.Note.Text = "请等待字库操作完成后再清理副本。";
            return;
        }

        var dialog = new CleanupDialog(group, keep, session);
        dialog.Cancel.Click += (_, _) => Dismiss();
        dialog.CloseDialog.Click += (_, _) => Dismiss();
        dialog.Confirm.Click += async (_, _) =>
        {
            var selected = dialog.Selected;
            if (cleaningCopies || selected.Length == 0) return;
            cleaningCopies = true;
            dialog.IsEnabled = false;
            dialog.Confirm.Content = "正在处理…";
            string errors;
            try
            {
                var result = await CleanFiles(group, keep, selected);
                errors = await RefreshAfterCleanupAsync(page, keep, result, reload);
            }
            catch (Exception ex)
            {
                dialog.ShowErrors("操作中断，请重新检查字库", ex.Message);
                return;
            }
            finally
            {
                cleaningCopies = false;
                dialog.IsEnabled = true;
            }
            if (errors.Length > 0) dialog.ShowErrors(page.Note.Text, errors);
            else Dismiss();
        };
        ShowOverlay(dialog, dialog.Cancel);
    }

    internal async Task<string> RefreshAfterCleanupAsync(DuplicateView page, FontRecord keep,
        CleanupResult result, Func<Task<IReadOnlyList<FontRecord>>> reload)
    {
        var errors = result.Errors.ToList();
        string summary = result.Summary;
        if (result.Removed.Length > 0)
        {
            DuplicateCleanup.TransferPreferences(settings, keep, result);
            if (!Save())
            {
                // 重扫会覆盖状态栏。清理已生效，保留内存中的新路径供用户重试保存。
                summary += "  ·  设置未保存";
                errors.Add($"{Status.Text}\n请解除文件占用或检查写入权限，再打开设置点击“保存”，以保留收藏和字重选择。");
            }
        }
        await page.InspectAsync(reload);
        page.Note.Text = summary;
        return string.Join("\n\n", errors);
    }

    private static Task<CleanupResult> CleanFiles(DuplicateGroup group, FontRecord keep, FontRecord[] selected)
    {
        // Windows Shell 在独立 STA 执行，逐字节核对和卸载都不占用窗口线程。
        var done = new TaskCompletionSource<CleanupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                done.SetResult(DuplicateCleanup.Apply(group, keep, selected,
                    WindowsRecycleBin.Move, InstalledFontRemoval.Uninstall));
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { Name = "墨衡 · 清理重复字体" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }
}
