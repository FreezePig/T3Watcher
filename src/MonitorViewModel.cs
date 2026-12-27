using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace T3Watcher;

internal sealed partial class MonitorViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer themeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly LocalThemeWatcher themeWatcher;
    private readonly MonitorCommand connect;
    private readonly MonitorCommand refresh;
    private ThreadReviewState reviewState = new();
    private McpConnection? connection;
    private MonitorData? data;
    private IReadOnlyList<ThreadRow> threads = [];
    private ThemeSnapshot? theme;
    private DateTimeOffset? lastSync;
    private Uri? activeEndpoint;
    private bool started;
    private bool connecting;
    private bool refreshing;
    private TaskCompletionSource? connectAfterRefresh;
    private bool manualRefreshPending;
    private bool syncMissed;
    private bool readingTheme;
    private bool themeReadPending;
    private bool disposed;
    private bool isPinned;
    private string endpoint = LocalMcp.DiscoverEndpoint();
    private string connectionNotice = "尚未连接 T3 Code";
    private string syncStatus = "尚未同步";
    private string? authorizationNotice;
    private int sortMode;
    private int waitingCount;

    public MonitorViewModel()
    {
        connect = new(_ => { _ = ConnectAsync(); }, _ => !connecting && !disposed && !string.IsNullOrWhiteSpace(Endpoint));
        refresh = new(_ => RequestRefresh(), _ => connection is not null && !connecting && !disposed);
        OpenThreadCommand = new MonitorCommand(row => OpenThread((ThreadRow)row!), row => row is ThreadRow { CanOpen: true });
        ToggleReviewCommand = new MonitorCommand(row => ToggleReview((ThreadRow)row!), row => row is ThreadRow { HasReviewAction: true });
        timer.Tick += (_, _) => { _ = RefreshAsync(); };
        var dispatcher = Application.Current.Dispatcher;
        themeWatcher = new LocalThemeWatcher(() => dispatcher.BeginInvoke(new Action(() => { _ = ReadThemeAsync(); })));
        themeTimer.Tick += (_, _) =>
        {
            themeWatcher.EnsureWatching();
            _ = ReadThemeAsync();
        };

        ApplyTheme(LocalTheme.Fallback());
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ThemeChanged;
    public event Action<IReadOnlyList<ThreadRow>>? RunsFinished;
    public bool IsDarkTheme => theme?.IsDark ?? true;
    public ICommand ConnectCommand => connect;
    public ICommand RefreshCommand => refresh;
    public ICommand OpenThreadCommand { get; }
    public ICommand ToggleReviewCommand { get; }

    public bool IsPinned { get => isPinned; set => Set(ref isPinned, value); }
    public string Endpoint
    {
        get => endpoint;
        set
        {
            if (!Set(ref endpoint, value)) return;
            if (!connecting) AuthorizationNotice = null;
            connect.Update();
        }
    }
    public bool CanEditEndpoint => !connecting;

    public int SortMode
    {
        get => sortMode;
        set { if (value is 0 or 1 && Set(ref sortMode, value)) UpdateLists(); }
    }

    private string SyncMessage => connectionNotice.Length == 0
        ? syncStatus
        : lastSync is null ? connectionNotice : $"{connectionNotice} · {syncStatus}";

    public string ConnectionStatus => authorizationNotice ?? SyncMessage;
    public string FooterStatus => connecting ? ConnectionStatus
        : connection is null ? $"{SyncMessage} · 托盘 → 连接设置" : SyncMessage;

    private string? AuthorizationNotice
    {
        get => authorizationNotice;
        set { if (Set(ref authorizationNotice, value)) NotifyConnectionStatus(); }
    }

    private string ConnectionNotice
    {
        get => connectionNotice;
        set { if (Set(ref connectionNotice, value)) NotifyConnectionStatus(); }
    }

    private string SyncStatus
    {
        get => syncStatus;
        set { if (Set(ref syncStatus, value)) NotifyConnectionStatus(); }
    }

    private void NotifyConnectionStatus()
    {
        Notify(nameof(ConnectionStatus));
        Notify(nameof(FooterStatus));
    }
    internal IReadOnlyList<ThreadRow> VisibleThreads { get; private set; } = [];
    internal event Action? CatalogChanged;
    public int WaitingCount { get => waitingCount; private set => Set(ref waitingCount, value); }

    public async Task StartAsync()
    {
        if (started) return;
        started = true;
        timer.Start();
        themeWatcher.EnsureWatching();
        themeTimer.Start();

        var themeRead = ReadThemeAsync();
        var uri = LocalMcp.ParseEndpoint(Endpoint);
        if (LocalGrantStore.Load(uri) is { } grant)
        {
            Attach(uri, grant);
            ConnectionNotice = "正在连接 T3 Code";
            await RefreshAsync();
        }
        await themeRead;
    }

    private async Task ConnectAsync()
    {
        if (connecting || disposed) return;
        connecting = true;
        Notify(nameof(CanEditEndpoint));
        UpdateCommands();
        bool connected = false;
        string? persistenceNotice = null;
        try
        {
            var uri = LocalMcp.ParseEndpoint(Endpoint);
            if (refreshing)
            {
                AuthorizationNotice = "正在等待本轮同步结束";
                var pending = connectAfterRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await pending.Task;
                if (disposed) return;
            }
            AuthorizationNotice = "等待在浏览器确认 Read only";
            var grant = await LocalMcp.AuthorizeAsync(uri, lifetime.Token);
            if (disposed) return;
            try { LocalGrantStore.Save(uri, grant); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                persistenceNotice = "本次授权有效，下次启动需重新授权";
            }
            if (activeEndpoint is not null && activeEndpoint != uri)
            {
                reviewState = new();
                threads = [];
                projects = [];

                lastSync = null;
                UpdateLists();
            }
            Attach(uri, grant);
            ConnectionNotice = "正在连接 T3 Code";
            AuthorizationNotice = null;
            connected = true;
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (OperationCanceledException) { AuthorizationNotice = "授权等待超时，可重新连接"; }
        catch (IOException ex) { AuthorizationNotice = ex.Message; }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or Win32Exception or JsonException or InvalidOperationException)
        {
            AuthorizationNotice = "授权失败，请检查 T3 Code 和浏览器";
        }
        finally
        {
            connecting = false;
            Notify(nameof(FooterStatus));
            Notify(nameof(CanEditEndpoint));
            UpdateCommands();
        }
        if (connected)
        {
            await RefreshAsync();
            if (persistenceNotice is not null) SyncStatus += $" · {persistenceNotice}";
        }
    }

    private void Attach(Uri uri, OAuthGrant grant)
    {
        connection?.Dispose();
        connection = new McpConnection(uri, grant);
        data = new MonitorData(connection);

        activeEndpoint = uri;
        syncMissed = false;
        UpdateCommands();
    }

    private void RequestRefresh()
    {
        _ = ReadThemeAsync();
        if (refreshing) manualRefreshPending = true;
        else _ = RefreshAsync(refreshMetadata: true);
    }

    private async Task RefreshAsync(bool refreshMetadata = false)
    {
        if (connection is not { } client || data is not { } source || refreshing || connecting || disposed) return;
        refreshing = true;
        try
        {
            var token = lifetime.Token;
            var snapshot = await Task.Run(() => source.LoadAsync(token, refreshMetadata), token);
            if (disposed) return;
            projects = snapshot.Projects;
            threads = snapshot.Threads;

            var finished = reviewState.Observe(threads);
            UpdateLists();
            lastSync = DateTimeOffset.Now;
            syncMissed = false;
            ConnectionNotice = "";
            SyncStatus = LastSyncLabel();
            if (finished.Count != 0) RunsFinished?.Invoke(finished);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (McpAuthorizationRequiredException)
        {
            client.Dispose();
            connection = null;
            data = null;
            ConnectionNotice = "请重新授予 Read only 权限";
            SyncStatus = LastSyncLabel();
            refresh.Update();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or OperationCanceledException)
        {
            // An isolated automatic miss can recover at the next poll without a status flash.
            if (refreshMetadata || lastSync is null || syncMissed)
            {
                ConnectionNotice = lastSync is null ? "同步失败 · 将自动重试" : "同步失败 · 保留上次结果";
                SyncStatus = LastSyncLabel();
            }
            syncMissed = true;
        }
        finally
        {
            refreshing = false;
            var waiting = connectAfterRefresh;
            connectAfterRefresh = null;
            waiting?.SetResult();
            if (manualRefreshPending)
            {
                manualRefreshPending = false;
                _ = RefreshAsync(refreshMetadata: true);
            }
        }
    }

    private string LastSyncLabel() => lastSync is { } successful ? $"最后同步 {successful:MM-dd HH:mm:ss}" : "尚未同步";

    private void UpdateLists()
    {
        WaitingCount = threads.Count(row => row.Status == "waiting");
        var sorted = SortMode == 1
            ? threads.OrderBy(row => row.Project, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(row => row.UpdatedAt)
            : threads.OrderByDescending(row => row.UpdatedAt);
        VisibleThreads = sorted.ThenBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => row with { Group = reviewState.GroupFor(row), IsUnread = reviewState.IsUnread(row) })
            .Where(row => row.Group != ThreadGroup.Hidden)
            .ToArray();
        CatalogChanged?.Invoke();
    }

    private async Task ReadThemeAsync()
    {
        if (disposed) return;
        if (readingTheme)
        {
            themeReadPending = true;
            return;
        }
        readingTheme = true;
        try
        {
            do
            {
                themeReadPending = false;
                try
                {
                    var current = await Task.Run(LocalTheme.Read);
                    if (!disposed) ApplyTheme(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            } while (themeReadPending && !disposed);
        }
        finally { readingTheme = false; }
    }

    private void ApplyTheme(ThemeSnapshot current)
    {
        if (theme is not null && theme.Name == current.Name && theme.IsDark == current.IsDark &&
            theme.Colors.Count == current.Colors.Count && current.Colors.All(pair => theme.Colors.TryGetValue(pair.Key, out var old) && old == pair.Value))
            return;
        foreach (var (key, hex) in current.Colors)
        {
            if (ColorConverter.ConvertFromString(hex) is not Color color) continue;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Application.Current.Resources[key] = brush;
        }
        theme = current;
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OpenThread(ThreadRow row)
    {
        if (CurrentRow(row) is { } current) OpenSession(current);
    }

    public bool OpenSession(ThreadRow row)
    {
        if (row.DesktopUri is not { } desktop || !TryOpenSessionRoute(desktop, row.Link)) return false;
        if (CurrentRow(row) is { } current && reviewState.MarkViewed(current)) UpdateLists();
        return true;
    }

    private bool TryOpenSessionRoute(Uri desktop, Uri? link)
    {
        if (!TryOpenUri(desktop))
        {
            if (link is null || !TryOpenUri(link))
            {
                SyncStatus = "无法打开会话，请检查 T3 Code 的桌面协议注册";
                return false;
            }
            SyncStatus = "桌面跳转失败 · 已在浏览器打开会话";
        }
        return true;
    }

    private void ToggleReview(ThreadRow row)
    {
        if (CurrentRow(row) is { } current && row.Group == reviewState.GroupFor(current) && reviewState.Toggle(current))
            UpdateLists();
    }

    private ThreadRow? CurrentRow(ThreadRow row) =>
        threads.FirstOrDefault(item => item.Id == row.Id && item.RunKey == row.RunKey);

    private static bool TryOpenUri(Uri uri)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    private void UpdateCommands()
    {
        connect.Update();
        refresh.Update();
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(property);
        return true;
    }

    private void Notify(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        themeTimer.Stop();
        themeWatcher.Dispose();
        lifetime.Cancel();
        connection?.Dispose();
        lifetime.Dispose();
    }

    private sealed class MonitorCommand(Action<object?> execute, Predicate<object?> canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => canExecute(parameter);
        public void Execute(object? parameter) => execute(parameter);
        public void Update() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
