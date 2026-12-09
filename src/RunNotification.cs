using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace T3Watcher;

internal sealed class RunNotification : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Action<ThreadRow> openThread;
    private readonly Action openPanel;
    private readonly DispatcherTimer showDeadline;
    private bool disposed;
    private bool displaying;
    private bool shown;
    private bool targetReliable = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    private int pendingCompleted;
    private int pendingFailed;
    private ThreadRow? pendingThread;
    private ThreadRow? currentThread;

    public RunNotification(Forms.NotifyIcon icon, Action<ThreadRow> openThread, Action openPanel)
    {
        this.icon = icon;
        this.openThread = openThread;
        this.openPanel = openPanel;
        icon.BalloonTipShown += OnShown;
        icon.BalloonTipClosed += OnClosed;
        icon.BalloonTipClicked += OnClicked;
        showDeadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        showDeadline.Tick += OnShowDeadline;
    }

    public void Publish(IReadOnlyList<ThreadRow> finishedRuns)
    {
        if (disposed) return;
        foreach (var run in finishedRuns)
        {
            if (run.Status is not ("completed" or "failed")) continue;
            pendingThread = pendingCompleted + pendingFailed == 0 ? run : null;
            if (run.Status == "failed") pendingFailed++;
            else pendingCompleted++;
        }
        ShowNext();
    }

    private void ShowNext()
    {
        if (disposed || displaying || !icon.Visible || pendingCompleted + pendingFailed == 0) return;
        currentThread = pendingThread;
        var title = currentThread is null
            ? "T3Watcher · 会话运行汇总"
            : pendingFailed > 0 ? "T3Watcher · 会话运行失败" : "T3Watcher · 会话运行完成";
        var body = currentThread is { } run
            ? $"{run.Project} · {run.Title}"
            : $"已完成 {pendingCompleted} 项，失败 {pendingFailed} 项";
        var style = pendingFailed > 0 ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Info;
        pendingCompleted = pendingFailed = 0;
        pendingThread = null;
        displaying = true;
        showDeadline.Start();
        icon.ShowBalloonTip(7000, title, body, style);
    }

    private void OnShown(object? sender, EventArgs e)
    {
        shown = displaying;
        showDeadline.Stop();
    }

    private void OnClosed(object? sender, EventArgs e) => Advance();

    private void OnClicked(object? sender, EventArgs e)
    {
        if (disposed) return;
        // Windows 10 can retain old balloons in Notification Center, but tray callbacks carry no notification ID.
        var target = shown && targetReliable && currentThread is { CanOpen: true } ? currentThread : null;
        Advance();
        if (target is null) openPanel();
        else openThread(target);
    }

    private void OnShowDeadline(object? sender, EventArgs e)
    {
        // Recover if the shell never acknowledges a notification, for example when notifications are disabled.
        targetReliable = false;
        Advance();
    }

    private void Advance()
    {
        if (!displaying) return;
        displaying = false;
        shown = false;
        currentThread = null;
        showDeadline.Stop();
        _ = showDeadline.Dispatcher.BeginInvoke(ShowNext, DispatcherPriority.Background);
    }

    public void Dispose()
    {
        disposed = true;
        icon.BalloonTipShown -= OnShown;
        icon.BalloonTipClosed -= OnClosed;
        icon.BalloonTipClicked -= OnClicked;
        showDeadline.Stop();
    }
}
