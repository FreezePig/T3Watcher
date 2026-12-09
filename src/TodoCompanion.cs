using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace T3Watcher;

internal sealed record TodoSessionDisplay(
    TodoSessionReference Reference, string? Status, ThreadGroup? Group, bool CanOpen, string? OpenUnavailableReason = null)
{
    public string ProjectName => Reference.Project?.Name ?? "无项目";
    public string StatusText => Status ?? Group switch
    {
        ThreadGroup.Running => "运行中",
        ThreadGroup.Processing => "处理中",
        ThreadGroup.Completed => "已完成",
        _ => "暂不在会话列表"
    };
    public string OpenHint => CanOpen ? $"在 T3 Code 中打开 · {Reference.Title}"
        : $"{Reference.Title} · {OpenUnavailableReason ?? "暂无可用的会话链接"}";
    public string UnlinkHint => $"取消关联 · {Reference.Title}";
}

internal sealed class TodoCompanion : IDisposable
{
    private const double PaneWidth = 298;
    private const double PaneGap = 10;
    private readonly Window owner;
    private readonly ContentControl inlineHost;
    private readonly TodoCompanionView linkedView;
    private readonly TodoCompanionView pickerView;
    private TodoItem? current;
    private TodoSessionDisplay[] candidates = [];
    private ContentControl? linkedHost;
    private ContentControl? pickerHost;
    private Window? firstWindow;
    private Window? secondWindow;
    private HwndSource? ownerSource;
    private DispatcherOperation? pendingLayout;
    private bool pickerOpen;
    private bool writing;
    private bool arranging;
    private bool disposed;

    internal TodoCompanion(Window owner, ContentControl inlineHost)
    {
        this.owner = owner;
        this.inlineHost = inlineHost;
        inlineHost.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        linkedView = new TodoCompanionView(owner, isPicker: false)
        {
            PickerRequested = ShowPicker,
            CloseRequested = () => CloseRequested?.Invoke(),
            OpenRequested = key => OpenRequested?.Invoke(key),
            UnlinkRequested = Unlink
        };
        pickerView = new TodoCompanionView(owner, isPicker: true)
        {
            CloseRequested = () => ClosePicker(),
            LinkRequested = Link
        };

        owner.LocationChanged += OnOwnerLayoutChanged;
        owner.SizeChanged += OnOwnerLayoutChanged;
        owner.StateChanged += OnOwnerLayoutChanged;
        owner.IsVisibleChanged += OnOwnerVisibilityChanged;
        owner.DpiChanged += OnOwnerLayoutChanged;
        owner.SourceInitialized += OnOwnerSourceInitialized;
        OnOwnerSourceInitialized(owner, EventArgs.Empty);
    }

    internal Action<TodoSessionKey>? OpenRequested { get; set; }
    internal Func<TodoItem, TodoSessionReference, Task<bool>>? LinkRequested { get; set; }
    internal Func<TodoItem, TodoSessionKey, Task<bool>>? UnlinkRequested { get; set; }
    internal Action? CloseRequested { get; set; }

    internal void SetData(TodoItem? selected, IReadOnlyList<TodoSessionDisplay> linked, IReadOnlyList<TodoSessionDisplay> source)
    {
        if (disposed) return;
        if (current?.Id != selected?.Id) pickerOpen = false;
        current = selected;
        if (selected is not null)
        {
            linkedView.SetLinks(selected.Title, linked);
            var linkedKeys = selected.Sessions.Select(session => session.Key).ToHashSet();
            candidates = source.Where(session => !linkedKeys.Contains(session.Reference.Key)).ToArray();
            if (pickerOpen) pickerView.SetCandidates(candidates);
        }
        else candidates = [];
        RefreshLayout();
    }

    internal void SetNotice(string? message)
    {
        linkedView.SetNotice(message);
        pickerView.SetNotice(message);
    }

    private void ShowPicker()
    {
        if (current is null || pickerOpen) return;
        pickerOpen = true;
        pickerView.SetCandidates(candidates);
        pickerView.BeginSearch();
        RefreshLayout();
        Focus(pickerView.SearchInput);
    }

    internal bool ClosePicker()
    {
        if (!pickerOpen || disposed) return false;
        pickerOpen = false;
        RefreshLayout();
        Focus(linkedView.PickerTrigger);
        return true;
    }

    private async void Link(TodoSessionReference session)
    {
        if (writing || current is not { } task || LinkRequested is not { } action ||
            task.Sessions.Any(linked => linked.Key == session.Key)) return;
        writing = true;
        try { await action(task, session); }
        finally { writing = false; }
    }

    private async void Unlink(TodoSessionKey key)
    {
        if (writing || current is not { } task || UnlinkRequested is not { } action) return;
        writing = true;
        try { await action(task, key); }
        finally { writing = false; }
    }

    internal void RefreshLayout()
    {
        if (disposed || arranging) return;
        arranging = true;
        try
        {
            if (current is null || !owner.IsVisible || owner.WindowState == WindowState.Minimized)
            {
                SetHosts(null, null);
                Hide(firstWindow);
                Hide(secondWindow);
                return;
            }

            var placement = ReadPlacement(new WindowInteropHelper(owner).Handle);
            if (placement is not { } work || work.RoomOnRight < work.PanePixels)
            {
                SetHosts(pickerOpen ? null : inlineHost, pickerOpen ? inlineHost : null);
                Hide(firstWindow);
                Hide(secondWindow);
                return;
            }

            var first = firstWindow ??= CreateWindow();
            bool showBoth = pickerOpen && work.RoomOnRight >= 2 * work.PanePixels + work.GapPixels;
            if (showBoth)
            {
                var second = secondWindow ??= CreateWindow();
                SetHosts(first, second);
                Show(first, work, work.FirstLeft);
                Show(second, work, work.FirstLeft + work.PanePixels + work.GapPixels);
            }
            else
            {
                SetHosts(pickerOpen ? null : first, pickerOpen ? first : null);
                Show(first, work, work.FirstLeft);
                Hide(secondWindow);
            }
        }
        finally { arranging = false; }
    }

    private void SetHosts(ContentControl? newLinkedHost, ContentControl? newPickerHost)
    {
        if (ReferenceEquals(linkedHost, newLinkedHost) && ReferenceEquals(pickerHost, newPickerHost)) return;
        bool inlinePreviously = ReferenceEquals(linkedHost, inlineHost) || ReferenceEquals(pickerHost, inlineHost);
        FrameworkElement? focused = Keyboard.FocusedElement as FrameworkElement;
        bool restoreFocus = focused is not null &&
            ((newLinkedHost is not null && !ReferenceEquals(linkedHost, newLinkedHost) && linkedView.IsAncestorOf(focused)) ||
             (newPickerHost is not null && !ReferenceEquals(pickerHost, newPickerHost) && pickerView.IsAncestorOf(focused)));

        if (linkedHost is not null && !ReferenceEquals(linkedHost, newLinkedHost)) linkedHost.Content = null;
        if (pickerHost is not null && !ReferenceEquals(pickerHost, newPickerHost)) pickerHost.Content = null;
        if (newLinkedHost is not null && !ReferenceEquals(linkedHost, newLinkedHost)) newLinkedHost.Content = linkedView;
        if (newPickerHost is not null && !ReferenceEquals(pickerHost, newPickerHost)) newPickerHost.Content = pickerView;
        linkedHost = newLinkedHost;
        pickerHost = newPickerHost;

        bool inline = ReferenceEquals(linkedHost, inlineHost) || ReferenceEquals(pickerHost, inlineHost);
        inlineHost.SetCurrentValue(UIElement.VisibilityProperty, inline ? Visibility.Visible : Visibility.Collapsed);
        if (inline && !inlinePreviously)
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!disposed && inlineHost.IsVisible) inlineHost.BringIntoView();
            }));
        if (restoreFocus) Focus(focused!);
    }

    private void Focus(FrameworkElement target) => owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
    {
        if (disposed || !target.IsVisible || !target.IsEnabled) return;
        if (Window.GetWindow(target) is { IsActive: false } window) window.Activate();
        Keyboard.Focus(target);
    }));

    private Window CreateWindow()
    {
        var window = new Window
        {
            Owner = owner,
            Title = "T3Watcher · 关联会话",
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height,
            Width = PaneWidth,
        };
        window.SetBinding(Window.TopmostProperty, new Binding(nameof(Window.Topmost)) { Source = owner });
        window.SizeChanged += OnOwnerLayoutChanged;
        window.DpiChanged += OnOwnerLayoutChanged;
        window.Closing += OnCompanionClosing;
        window.Closed += OnCompanionClosed;
        return window;
    }

    private void OnCompanionClosing(object? sender, CancelEventArgs args)
    {
        if (disposed || sender is not Window window) return;
        args.Cancel = true;
        bool isPicker = ReferenceEquals(window.Content, pickerView);
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (disposed) return;
            if (isPicker) ClosePicker();
            else CloseRequested?.Invoke();
        }));
    }

    private void OnCompanionClosed(object? sender, EventArgs args)
    {
        if (ReferenceEquals(firstWindow, sender)) firstWindow = null;
        if (ReferenceEquals(secondWindow, sender)) secondWindow = null;
    }

    private static void Hide(Window? window)
    {
        if (window is { IsVisible: true }) window.Hide();
    }

    private static void Show(Window window, Placement work, int left)
    {
        double maxHeight = (work.Area.Bottom - work.Area.Top) / work.Scale;
        if (window.MaxHeight != maxHeight) window.MaxHeight = maxHeight;
        var handle = new WindowInteropHelper(window).EnsureHandle();
        Position(handle, work, left);
        if (!window.IsVisible) window.Show();
        Position(handle, work, left);
    }

    private static void Position(nint handle, Placement work, int left)
    {
        if (!GetWindowRect(handle, out var current)) return;
        int height = current.Bottom - current.Top;
        int top = Math.Clamp(work.Owner.Top, work.Area.Top, Math.Max(work.Area.Top, work.Area.Bottom - height));
        // GetWindowRect and SetWindowPos use the same screen coordinates, including monitors left of the primary.
        if (current.Left != left || current.Top != top)
            _ = SetWindowPos(handle, 0, left, top, 0, 0, 0x0215); // keep size and z-order, without activation
    }

    private void OnOwnerLayoutChanged(object? sender, EventArgs args) => ScheduleLayout();
    private void OnOwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => ScheduleLayout();

    private void ScheduleLayout()
    {
        if (disposed || pendingLayout is not null) return;
        pendingLayout = owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pendingLayout = null;
            RefreshLayout();
        }));
    }

    private void OnOwnerSourceInitialized(object? sender, EventArgs args)
    {
        if (ownerSource is null && PresentationSource.FromVisual(owner) is HwndSource source)
        {
            ownerSource = source;
            ownerSource.AddHook(WatchWorkArea);
        }
    }

    private nint WatchWorkArea(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is 0x007E or 0x001A) ScheduleLayout(); // display or work-area settings changed
        return 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pendingLayout?.Abort();
        pendingLayout = null;
        owner.LocationChanged -= OnOwnerLayoutChanged;
        owner.SizeChanged -= OnOwnerLayoutChanged;
        owner.StateChanged -= OnOwnerLayoutChanged;
        owner.IsVisibleChanged -= OnOwnerVisibilityChanged;
        owner.DpiChanged -= OnOwnerLayoutChanged;
        owner.SourceInitialized -= OnOwnerSourceInitialized;
        if (ownerSource is { IsDisposed: false }) ownerSource.RemoveHook(WatchWorkArea);
        ownerSource = null;
        SetHosts(null, null);
        firstWindow?.Close();
        secondWindow?.Close();
    }

    private static Placement? ReadPlacement(nint handle)
    {
        if (handle == 0 || !GetWindowRect(handle, out var bounds)) return null;
        var monitor = MonitorFromWindow(handle, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return null;
        uint dpi = GetDpiForWindow(handle);
        return new Placement(bounds, info.WorkArea, dpi == 0 ? 1d : dpi / 96d);
    }

    private readonly record struct Placement(NativeRect Owner, NativeRect Area, double Scale)
    {
        public int PanePixels => (int)Math.Ceiling(PaneWidth * Scale);
        public int GapPixels => (int)Math.Ceiling(PaneGap * Scale);
        public int FirstLeft => Owner.Right + GapPixels;
        public int RoomOnRight => Area.Right - FirstLeft;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds;
        public NativeRect WorkArea;
        public int Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect bounds);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
