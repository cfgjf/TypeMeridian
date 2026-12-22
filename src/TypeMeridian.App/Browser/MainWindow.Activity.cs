using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TypeMeridian.App;

internal partial class MainWindow
{
    private readonly DispatcherTimer activityTimer = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private readonly DispatcherTimer hideActivity = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private CancellationTokenSource? activation;
    private long startedAt;

    private void StartActivity(string title, bool cancellable)
    {
        hideActivity.Stop();
        StopActivity();
        startedAt = Environment.TickCount64;
        ActivityText.Text = title;
        CancelActivation.Visibility = Visible(cancellable && session.Total > 1);
        CancelActivation.IsEnabled = true;
        ActivityMark.Visibility = Visibility.Collapsed;
        Meter.Visibility = Spinner.Visibility = Visibility.Visible;
        if (session.Total > 1) ShowActivity();
        activityTimer.Start();
    }

    private void ShowActivity()
    {
        Activity.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
            Spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
                { RepeatBehavior = RepeatBehavior.Forever });
            Reveal(Activity);
        }
        UpdateProgress();
    }

    private void UpdateProgress()
    {
        // 单款快速启停由行内开关反馈。长操作定时采样，不按文件向界面排队发送消息。
        if (Activity.Visibility != Visibility.Visible)
        {
            if (Environment.TickCount64 - startedAt > 250) ShowActivity();
            return;
        }
        int done = session.Completed;
        ActivityCount.Text = $"{done:N0} / {session.Total:N0}";
        ActivityFill.ScaleX = session.Total == 0 ? 0 : (double)done / session.Total;
    }

    private void CancelActivationClick(object sender, RoutedEventArgs e)
    {
        if (activation == null) return;
        activation.Cancel();
        ActivityText.Text = "正在撤销本次启用…";
        CancelActivation.IsEnabled = false;
    }

    private void StopActivity()
    {
        activityTimer.Stop();
        Spin.BeginAnimation(RotateTransform.AngleProperty, null);
        Activity.Visibility = Visibility.Collapsed;
    }

    private void FinishActivity(string title, bool warning)
    {
        bool show = Activity.Visibility == Visibility.Visible || warning;
        StopActivity();
        if (!show) return;
        Activity.Visibility = ActivityMark.Visibility = Visibility.Visible;
        Spinner.Visibility = Meter.Visibility = CancelActivation.Visibility = Visibility.Collapsed;
        ActivityMark.Text = warning ? "\uE7BA" : session.Cancelled ? "\uE7A7" : "\uE73E";
        ActivityText.Text = title;
        ActivityCount.Text = $"{(Environment.TickCount64 - startedAt) / 1000d:0.00} 秒";
        hideActivity.Interval = TimeSpan.FromMilliseconds(warning ? 4000 : 1500);
        hideActivity.Start();
    }
}
