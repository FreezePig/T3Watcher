using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace T3Watcher;

public partial class MainWindow
{
    private sealed record Display(string Name, string Key, int Number, bool Primary, Bounds Screen, Bounds Work, int Dpi);
    private readonly DispatcherTimer displayDebounce = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer identifyTimeout = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly List<HwndSource> displayBadges = [];

    private void InitializeDisplays()
    {
        // The first WebView frame will load the saved output from the calendar store.
        Width = SystemParameters.WorkArea.Width;
        Height = SystemParameters.WorkArea.Height;
        displayDebounce.Tick += (_, _) =>
        {
            displayDebounce.Stop();
            if (!closed) RefreshDisplays();
        };
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source.AddHook(WatchDisplays);
            RefreshDisplays();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) QueueDisplayRefresh(); else ClearDisplayBadges(); };
        identifyTimeout.Tick += (_, _) => ClearDisplayBadges();
        Closed += (_, _) =>
        {
            displayDebounce.Stop();
            ClearDisplayBadges();
        };
    }

    private nint WatchDisplays(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int displayChange = 0x007E, settingChange = 0x001A, dpiChanged = 0x02E0;
        // Wait for Explorer's new working area and WPF's suggested DPI bounds.
        if (msg is displayChange or dpiChanged || (msg == settingChange && wParam == 0x002F))
            QueueDisplayRefresh();
        return 0;
    }

    private void QueueDisplayRefresh()
    {
        displayDebounce.Stop();
        displayDebounce.Start();
    }

    private static List<Display> GetDisplays()
    {
        var displays = new List<Display>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info) || info.Work.Right <= info.Work.Left ||
                info.Work.Bottom <= info.Work.Top) return true;
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            // The GDI name can be renumbered after unplugging a monitor. Keep
            // its device interface path native and send only the short name to JS.
            string key = EnumDisplayDevices(info.Name, 0, ref device, 1) && !string.IsNullOrEmpty(device.Id)
                ? device.Id : info.Name;
            string digits = new(info.Name.Where(char.IsAsciiDigit).ToArray());
            int number = int.TryParse(digits, out int id) ? id : displays.Count + 1;
            int dpi = GetDpiForMonitor(monitor, 0, out uint scale, out _) == 0 ? (int)scale : 96;
            displays.Add(new(info.Name, key, number, (info.Flags & 1) != 0, info.Screen, info.Work, dpi));
            return true;
        }, 0);
        return displays.OrderBy(d => d.Number).ToList();
    }

    private void RefreshDisplays(string? selected = null)
    {
        var screens = GetDisplays();
        if (screens.Count == 0) return;
        var requested = screens.Find(d => d.Name == selected);
        var target = requested ?? screens.Find(d => StringComparer.OrdinalIgnoreCase.Equals(d.Key, store.PreferredDisplay))
            ?? screens.Find(d => d.Primary) ?? screens[0];
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var area = target.Work;
        if (!GetWindowRect(hwnd, out var bounds) || !bounds.Equals(area))
        {
            Send(new { type = "cancelDrag" });
            if (!SetWindowPos(hwnd, 0, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top,
                    NoActivate | NoZOrder))
            {
                Notice("无法移动到所选显示屏，请检查显示设置。");
                return;
            }
            Dispatcher.InvokeAsync(RefreshDesktopInput, DispatcherPriority.Loaded);
        }
        if (requested != null && requested.Key != store.PreferredDisplay) store.SaveDisplay(requested.Key);
        Send(new
        {
            type = "displays", current = target.Name, version = GitHubReleaseUpdate.CurrentVersion.ToString(3),
            items = screens.Select(d => new
            {
                id = d.Name, d.Number, d.Primary, width = d.Screen.Right - d.Screen.Left,
                height = d.Screen.Bottom - d.Screen.Top, scale = (int)Math.Round(d.Dpi * 100.0 / 96)
            })
        });
    }

    private void IdentifyDisplays()
    {
        ClearDisplayBadges();
        foreach (var display in GetDisplays())
        {
            int Pixels(int value) => (int)Math.Round(value * display.Dpi / 96.0);
            const int noActivate = 0x08000000, toolWindow = 0x80, topmost = 8;
            // A raw popup avoids WPF Window.Show activating the last badge.
            var badge = new HwndSource(new HwndSourceParameters("T3Watcher.DisplayNumber", Pixels(104), Pixels(80))
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP
                ExtendedWindowStyle = Transparent | noActivate | toolWindow | topmost,
                PositionX = display.Work.Left + Pixels(32), PositionY = display.Work.Top + Pixels(32),
                UsesPerPixelOpacity = true
            })
            {
                SizeToContent = SizeToContent.Manual,
                RootVisual = new Border
                {
                    IsHitTestVisible = false, Opacity = Opacity,
                    Background = new SolidColorBrush(Color.FromArgb(235, 20, 39, 61)),
                    BorderBrush = Brushes.LightSkyBlue, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                    Child = new TextBlock
                    {
                        Text = display.Number.ToString(), FontSize = 42, FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
            displayBadges.Add(badge);
            const int show = 0x40;
            SetWindowPos(badge.Handle, -1, 0, 0, 0, 0, NoMove | NoSize | NoActivate | show);
        }
        identifyTimeout.Start();
    }

    private void ClearDisplayBadges()
    {
        identifyTimeout.Stop();
        foreach (var badge in displayBadges) badge.Dispose();
        displayBadges.Clear();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Screen, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string name, uint index, ref DisplayDevice device, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Bounds rect);
}
