using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace T3Watcher;

public partial class App
{
    private readonly DispatcherTimer releaseTimer = new() { Interval = TimeSpan.FromHours(6) };
    private GitHubReleaseUpdate? releaseChecker;
    private CancellationTokenSource? releaseLifetime;
    private GitHubUpdateResult? availableRelease;
    private Version? notifiedVersion;
    private bool checkingRelease;
    private bool showReleaseResult;

    private void StartReleaseChecks()
    {
        releaseChecker = new GitHubReleaseUpdate();
        releaseLifetime = new CancellationTokenSource();
        releaseTimer.Tick += OnReleaseTimer;
        releaseTimer.Start();
        _ = CheckReleaseAsync();
    }

    private void OnReleaseTimer(object? sender, EventArgs args) => _ = CheckReleaseAsync();

    private void OnUpdateMenuClick()
    {
        if (availableRelease?.ReleasePage is { } page) OpenReleasePage(page);
        else _ = CheckReleaseAsync(interactive: true);
    }

    private async Task CheckReleaseAsync(bool interactive = false)
    {
        if (exiting || releaseChecker is not { } checker || releaseLifetime is not { } lifetime ||
            trayMenu is not TrayContextMenu menu) return;

        showReleaseResult |= interactive;
        if (checkingRelease) return;
        checkingRelease = true;
        menu.ShowUpdateStatus(true, null);
        var cancellationToken = lifetime.Token;
        try
        {
            var result = await checker.CheckAsync(cancellationToken);
            if (exiting || cancellationToken.IsCancellationRequested) return;

            if (result.Status == GitHubUpdateStatus.Available && result.LatestVersion is { } version && result.ReleasePage is { } page)
            {
                availableRelease = result;
                if (showReleaseResult)
                {
                    notifiedVersion = version;
                    if (ShowUpdateMessage(result.Message + "\n\n前往 GitHub 查看新版？", MessageBoxButton.YesNo, MessageBoxImage.Information)
                        == MessageBoxResult.Yes)
                        OpenReleasePage(page);
                }
                else if (notifiedVersion != version)
                {
                    notifiedVersion = version;
                    runNotification?.PublishUpdate(ReleaseLabel(version), () => OpenReleasePage(page));
                }
            }
            else
            {
                if (result.Status == GitHubUpdateStatus.Current) availableRelease = null;
                if (showReleaseResult) ShowUpdateMessage(result.Message, MessageBoxButton.OK,
                    result.Status == GitHubUpdateStatus.Failed ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            checkingRelease = false;
            showReleaseResult = false;
            if (!exiting && !cancellationToken.IsCancellationRequested)
                menu.ShowUpdateStatus(false, availableRelease?.LatestVersion is { } latest ? ReleaseLabel(latest) : null);
        }
    }

    private static string ReleaseLabel(Version version) => "v" + GitHubReleaseUpdate.FormatVersion(version);

    private MessageBoxResult ShowUpdateMessage(string message, MessageBoxButton buttons, MessageBoxImage image)
    {
        const string title = "T3Watcher · 检查更新";
        return MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized } window
            ? MessageBox.Show(window, message, title, buttons, image)
            : MessageBox.Show(message, title, buttons, image);
    }

    private void OpenReleasePage(Uri page)
    {
        if (exiting) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            ShowUpdateMessage("无法打开浏览器。可在 GitHub 的 FreezePig/T3Watcher 仓库查看 Releases。",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopReleaseChecks()
    {
        releaseTimer.Stop();
        releaseTimer.Tick -= OnReleaseTimer;
        releaseLifetime?.Cancel();
        releaseChecker?.Dispose();
        releaseLifetime?.Dispose();
    }
}
