using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace T3Watcher;

public partial class MainWindow : Window
{
    private const int UseImmersiveDarkMode = 20;
    private const string Origin = "https://desktop.t3watcher.invalid/";
    private const string Page = Origin + "index.html";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly MonitorViewModel model = new();
    private readonly SessionDirectory directory = new();
    private readonly Dictionary<string, ThreadRow> live = [];
    private readonly TodoStore store;
    private readonly string profile;
    private CoreWebView2? browser;
    private bool ready, closed;
    private string? lastCatalog;

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "T3Watcher"), true) { }

    internal MainWindow(string folder, bool monitor)
    {
        // ShellExecute inherits our process environment. When launched from an Electron
        // tool, this flag makes the t3code: handler run as Node and discard the link.
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null, EnvironmentVariableTarget.Process);
        InitializeComponent();
        store = new TodoStore(Path.Combine(folder, "todos.sqlite3"));
        profile = Path.Combine(folder, "WebView2");
        DataContext = model;
        InitializeDesktop();
        model.RunsFinished += rows => RunsFinished?.Invoke(rows);
        model.CatalogChanged += SendCatalog;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.FooterStatus)) SendStatus();
        };
        Surface.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        Loaded += Start;
        Closed += (_, _) =>
        {
            closed = true;
            ready = false;
            model.Dispose();
            Surface.Dispose();
        };

        async void Start(object sender, RoutedEventArgs args)
        {
            Loaded -= Start;
            if (monitor) _ = model.StartAsync();
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                if (closed) return;
                await Surface.EnsureCoreWebView2Async(environment);
                if (closed) return;
                ConfigureBrowser(Surface.CoreWebView2);
            }
            catch (Exception ex)
            {
                if (!closed) MessageBox.Show(this, $"无法启动桌面日历。请检查 Microsoft Edge WebView2 运行时及本机数据目录。\n{ex.Message}",
                    "T3Watcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    internal event Action<IReadOnlyList<ThreadRow>>? RunsFinished;

    internal void OpenRunNotification(ThreadRow row) => model.OpenSession(row);

    private void ConfigureBrowser(CoreWebView2 web)
    {
        browser = web;
        browserPid = (uint)web.BrowserProcessId;
        EnsureBrowserPassThrough();
        Surface.AllowExternalDrop = false;
        var settings = web.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsStatusBarEnabled = false;
        web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        web.WebResourceRequested += (_, e) =>
        {
            const string headers = "\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store" +
                "\r\nContent-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' blob: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            var url = e.Request.Uri;
            string file = url.StartsWith(Origin, StringComparison.Ordinal) ? url[Origin.Length..] : "";
            var content = typeof(MainWindow).Assembly.GetManifestResourceStream("Desktop/" + file);
            var mime = Path.GetExtension(file) switch
            {
                ".js" => "text/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".png" => "image/png",
                _ => "text/html; charset=utf-8",
            };
            e.Response = content is null
                ? web.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                : web.Environment.CreateWebResourceResponse(content, 200, "OK", "Content-Type: " + mime + headers);
        };
        web.NavigationStarting += (_, e) =>
        {
            e.Cancel = e.Uri != Page;
            if (!e.Cancel) ready = false;
        };
        web.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!e.IsUserInitiated || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return;
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception) { Notice("无法打开链接，请检查默认浏览器"); }
        };
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.WebMessageReceived += OnMessage;
        web.Navigate(Page);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (closed || args.Source != Page) return;
        try
        {
            using var input = JsonDocument.Parse(args.WebMessageAsJson);
            var msg = input.RootElement;
            string? type = msg.GetProperty("type").GetString();
            string id = msg.TryGetProperty("id", out var key) ? key.GetString() ?? "" : "";
            var row = live.GetValueOrDefault(id);
            switch (type)
            {
                case "ready":
                case "reload":
                    EnsureBrowserPassThrough();
                    ready = true;
                    var state = store.LoadCalendar(directory);
                    RefreshDisplays();
                    lastCatalog = null;
                    SendCatalog();
                    SendStatus();
                    Send(new { type = "state", state });
                    break;
                case "display" when ready:
                    RefreshDisplays(id);
                    break;
                case "identifyDisplays" when ready:
                    IdentifyDisplays();
                    break;
                case "save" when ready:
                    var next = msg.GetProperty("state").Deserialize<CalendarState>(Json);
                    store.SaveCalendar(next ?? throw new JsonException(), directory);
                    Send(new { type = "saved" });
                    break;
                case "regions":
                    SetRegions(msg);
                    break;
                case "open":
                    var opened = row?.CanOpen == true ? model.OpenSession(row)
                        : directory.TryResolve(id, out var saved) && model.OpenTodoSession(saved);
                    if (!opened) Notice("无法打开会话，请检查 T3 Code 连接和会话链接");
                    break;
                case "review" when row?.HasReviewAction == true &&
                    msg.GetProperty("action").GetString() == row.ReviewActionLabel:
                    model.ToggleReviewCommand.Execute(row);
                    break;
                case "sort": model.SortMode = 1 - model.SortMode; break;
                case "refresh":
                    if (model.RefreshCommand.CanExecute(null)) model.RefreshCommand.Execute(null);
                    else Notice("请先在连接设置中连接 T3 Code");
                    break;
                case "connect": ((App)Application.Current).ShowConnectionSettings(); break;
                case "hide": Hide(); break;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            Send(new { type = "failure", text = $"本机数据未同步。{ex.Message}" });
        }
    }

    private void Send(object message)
    {
        if (ready) browser!.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private void SendStatus() => Send(new { type = "status", text = model.FooterStatus });
    private void Notice(string text) => Send(new { type = "notice", text });

    private void SendCatalog()
    {
        if (!ready) return;
        live.Clear();
        var sessions = new List<object>();
        foreach (var row in model.VisibleThreads)
        {
            var id = row.SessionKey != null ? directory.Remember(MonitorViewModel.Reference(row))
                : "local-" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(row.Id));
            live[id] = row;
            sessions.Add(new
            {
                id, name = row.Title, row.Project, row.ProjectId, environmentId = row.SessionKey?.EnvironmentId,
                agentName = row.Agent,
                agent = row.AgentKey.ToLowerInvariant() switch { "codex" => 0, "claude" or "claude-code" => 1, "gemini" => 2, _ => 3 },
                status = row.Group switch { ThreadGroup.Running => 0, ThreadGroup.Processing => 1, _ => 2 },
                row.StatusLabel,
                elapsed = row.UpdatedLabel, unread = row.IsUnread,
                review = row.ReviewActionLabel, linkable = row.CanBind,
                outcome = row.Status switch { "failed" => "失败", "cancelled" => "已取消", _ => "" },
                activity = row.ActivityLabel,
            });
        }
        foreach (var (id, saved) in directory.Entries)
        {
            if (live.ContainsKey(id)) continue;
            sessions.Add(new
            {
                id, name = saved.Title, project = saved.Project?.Name ?? "本地关联", agentName = "T3", agent = 3,
                status = 3, statusLabel = "不在当前会话列表中", elapsed = "", linkable = false
            });
        }
        var json = JsonSerializer.Serialize(new
        {
            type = "catalog", sessions, projects = model.ProjectNames, model.SortMode, model.WaitingCount
        }, Json);
        if (json == lastCatalog) return;
        lastCatalog = json;
        browser!.PostWebMessageAsJson(json);
    }

    internal static void ApplyTitleBar(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
}
