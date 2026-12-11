using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace T3Watcher;

public partial class App : Application
{
    private Forms.NotifyIcon? trayIcon;
    private Forms.ContextMenuStrip? trayMenu;
    private Drawing.Icon? trayImage;
    private Stream? trayImageStream;
    private RunNotification? runNotification;
    private ConnectionSettingsWindow? connectionSettings;
    private SingleInstance? singleInstance;
    private bool exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (PortableUpdate.TryApply(e.Args, out var updateError))
        {
            if (updateError is not null) ShowUpdateMessage(updateError, MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(updateError is null ? 0 : 1);
            return;
        }

        singleInstance = SingleInstance.StartOrActivate("T3Watcher", () =>
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ShowMainPanel)));
        if (singleInstance is null)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var iconUri = new Uri("/T3Watcher;component/Assets/T3Watcher.ico", UriKind.Relative);
        var iconResource = GetResourceStream(iconUri)
            ?? throw new InvalidOperationException("The T3Watcher icon resource is missing.");
        trayImageStream = iconResource.Stream;
        trayImage = new Drawing.Icon(trayImageStream, Forms.SystemInformation.SmallIconSize);

        trayMenu = new TrayContextMenu(ShowMainPanel, ShowConnectionSettings, OnUpdateMenuClick, () =>
        {
            exiting = true;
            Shutdown();
        });

        var window = new MainWindow();
        MainWindow = window;
        window.Closing += HideMainPanel;

        trayIcon = new Forms.NotifyIcon
        {
            Text = "T3Watcher",
            Icon = trayImage,
            ContextMenuStrip = trayMenu,
            Visible = true,
        };
        trayIcon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) ShowMainPanel();
        };

        runNotification = new RunNotification(trayIcon, window.OpenRunNotification, ShowMainPanel);
        window.RunsFinished += runNotification.Publish;
        window.Show();
        PortableUpdate.Finish(e.Args);
        StartReleaseChecks();
    }

    private void HideMainPanel(object? sender, CancelEventArgs e)
    {
        if (exiting || sender is not Window window) return;

        e.Cancel = true;
        window.Hide();
    }

    private void ShowMainPanel()
    {
        if (exiting || MainWindow is not { } window) return;

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
    }

    private void ShowConnectionSettings()
    {
        if (exiting || MainWindow is not MainWindow panel) return;
        if (connectionSettings is { } existing)
        {
            existing.Activate();
            return;
        }

        var settings = new ConnectionSettingsWindow(panel);
        connectionSettings = settings;
        settings.Closed += (_, _) => connectionSettings = null;
        settings.Show();
        settings.Activate();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel) exiting = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        StopReleaseChecks();
        runNotification?.Dispose();
        if (trayIcon is not null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
        }
        trayMenu?.Dispose();
        trayImage?.Dispose();
        trayImageStream?.Dispose();
        singleInstance?.Dispose();
        base.OnExit(e);
    }
}
