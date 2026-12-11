using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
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
    private bool installingRelease;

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
        if (installingRelease || exiting) return;
        if (!checkingRelease && availableRelease is { } release) _ = OfferReleaseAsync(release);
        else _ = CheckReleaseAsync(interactive: true);
    }

    private async Task CheckReleaseAsync(bool interactive = false)
    {
        if (exiting || installingRelease || releaseChecker is not { } checker || releaseLifetime is not { } lifetime ||
            trayMenu is not TrayContextMenu menu) return;

        showReleaseResult |= interactive;
        if (checkingRelease) return;
        checkingRelease = true;
        menu.ShowUpdateStatus(true, null, false);
        var cancellationToken = lifetime.Token;
        try
        {
            var result = await checker.CheckAsync(cancellationToken);
            if (exiting || cancellationToken.IsCancellationRequested) return;

            if (result.Status == GitHubUpdateStatus.Available && result.LatestVersion is { } version)
            {
                availableRelease = result;
                if (showReleaseResult)
                {
                    notifiedVersion = version;
                    await OfferReleaseAsync(result);
                }
                else if (notifiedVersion != version)
                {
                    notifiedVersion = version;
                    runNotification?.PublishUpdate(ReleaseLabel(version), OnUpdateMenuClick);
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
                RefreshUpdateMenu();
        }
    }

    private async Task OfferReleaseAsync(GitHubUpdateResult release)
    {
        if (exiting || installingRelease || trayMenu is not TrayContextMenu menu ||
            releaseChecker is not { } checker || releaseLifetime is not { } lifetime) return;
        var cancellationToken = lifetime.Token;
        installingRelease = true;
        try
        {
            if (!PortableUpdate.IsSupported || release.Asset is not { } asset || release.LatestVersion is not { } version)
            {
                if (release.ReleasePage is { } page &&
                    ShowUpdateMessage(release.Message + "\n\n此版本可在 GitHub 发布页查看。现在打开？",
                        MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    OpenReleasePage(page);
                return;
            }

            double sizeMiB = asset.Size / (1024d * 1024);
            if (ShowUpdateMessage($"{release.Message}\n下载大小约 {sizeMiB:0} MB。现在安装？安装后应用会自动重启。",
                MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;

            menu.ShowUpdateProgress("正在下载更新…");
            using var update = new PortableUpdate();
            var progress = new Progress<int>(percent =>
            {
                if (installingRelease && !exiting)
                    menu.ShowUpdateProgress(percent < 100 ? $"正在下载更新 {percent}%…" : "正在验证更新…");
            });
            await update.PrepareAsync(checker, asset, version, progress, cancellationToken);
            if (exiting || cancellationToken.IsCancellationRequested) return;
            menu.ShowUpdateProgress("正在安装更新…");
            update.Start();
            exiting = true;
            Shutdown();
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested) ShowInstallFailure("下载更新超时，请稍后重试。");
        }
        catch (UnauthorizedAccessException)
        {
            ShowInstallFailure("当前安装目录无法写入。请检查目录权限后重试。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            Win32Exception or BadImageFormatException)
        {
            ShowInstallFailure("无法安装更新。\n\n" + error.Message);
        }
        finally
        {
            installingRelease = false;
            if (!exiting && !cancellationToken.IsCancellationRequested) RefreshUpdateMenu();
        }
    }

    private void ShowInstallFailure(string message)
    {
        if (exiting) return;
        availableRelease = null;
        ShowUpdateMessage(message, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RefreshUpdateMenu()
    {
        if (trayMenu is TrayContextMenu menu)
            menu.ShowUpdateStatus(checkingRelease,
                availableRelease?.LatestVersion is { } version ? ReleaseLabel(version) : null,
                PortableUpdate.IsSupported && availableRelease?.Asset is not null);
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
