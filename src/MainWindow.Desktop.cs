using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace T3Watcher;

public partial class MainWindow
{
    private void InitializeDesktop()
    {
        InitializeDesktopOrder();
        InitializeDisplays();
        // Keep a drag across the gaps working without expanding the window's region.
        Surface.AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && Mouse.Captured is null)
                Surface.CaptureMouse();
        }), true);
        Surface.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && Surface.IsMouseCaptured)
                Surface.ReleaseMouseCapture();
        }), true);
        Surface.LostMouseCapture += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed) Send(new { type = "cancelDrag" });
        };
        Deactivated += (_, _) => Surface.ReleaseMouseCapture();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) Surface.ReleaseMouseCapture();
            Dispatcher.InvokeAsync(RefreshDesktopInput, DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) => Dispatcher.InvokeAsync(RefreshDesktopInput, DispatcherPriority.Loaded);
        var activity = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        uint? last = null;
        activity.Tick += (_, _) =>
        {
            // The compositor can recreate its surface even when the tray hides the host.
            EnsureBrowserPassThrough();
            if (!ready || !IsVisible) return;
            var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
            if (!GetLastInputInfo(ref input) || input.Tick == last || !GetCursorPos(out var cursor)) return;
            last = input.Tick;
            var local = PointFromScreen(new Point(cursor.X, cursor.Y));
            Send(new { type = "input", x = local.X, y = local.Y });
        };
        activity.Start();
        Closed += (_, _) => activity.Stop();
    }

    // WebView2CompositionControl forwards WPF input to the browser. On some runtimes
    // its capture source is a separate, zero-opacity top-level HWND above Explorer.
    // SetWindowRgn on our WPF window cannot affect that HWND or its renderer child.
    private const int ExStyle = -20, Transparent = 0x20;
    private const int CaptureStyles = 0x08000000 | 0x00080000 | 0x80; // NOACTIVATE | LAYERED | TOOLWINDOW
    private uint browserPid;
    private nint captureWindow;
    private JsonElement? lastRegions;

    private void EnsureBrowserPassThrough()
    {
        if (closed || browserPid == 0) return;
        if (captureWindow != 0 && MakeCaptureTransparent(captureWindow)) return;
        captureWindow = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!MakeCaptureTransparent(hwnd)) return true;
            captureWindow = hwnd;
            return false;
        }, 0);
    }

    private bool MakeCaptureTransparent(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid != browserPid) return false;
        int style = GetWindowLong(hwnd, ExStyle);
        if ((style & CaptureStyles) != CaptureStyles) return false;
        if (hwnd == captureWindow && (style & Transparent) != 0) return true;

        // Leave browser menus, date pickers, other WebViews and the WPF host alone.
        const uint UseAlpha = 2;
        if (!GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) ||
            (flags & UseAlpha) == 0 || alpha != 0) return false;
        var name = new StringBuilder(64);
        if (GetClassName(hwnd, name, name.Capacity) == 0 ||
            !name.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return false;
        return (style & Transparent) != 0 || SetWindowLong(hwnd, ExStyle, style | Transparent) != 0;
    }

    private void RefreshDesktopInput()
    {
        if (closed) return;
        EnsureBrowserPassThrough();
        PlaceOnDesktop();
        if (IsVisible && lastRegions is { } regions) ApplyRegions(regions);
    }

    // Only visible components should receive Windows input. A transparent web
    // surface alone can still consume clicks in the gaps on a layered window.
    private void SetRegions(JsonElement message)
    {
        lastRegions = message.Clone();
        ApplyRegions(message);
    }

    private void ApplyRegions(JsonElement message)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        double w = message.GetProperty("width").GetDouble(), h = message.GetProperty("height").GetDouble();
        if (w <= 0 || h <= 0 || !GetClientRect(hwnd, out var bounds)) return;
        double sx = bounds.Right / w, sy = bounds.Bottom / h;
        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) return;
        try
        {
            foreach (var r in message.GetProperty("rects").EnumerateArray())
            {
                double x = r[0].GetDouble(), y = r[1].GetDouble();
                int left = (int)Math.Floor(x * sx), top = (int)Math.Floor(y * sy);
                int right = (int)Math.Ceiling((x + r[2].GetDouble()) * sx);
                int bottom = (int)Math.Ceiling((y + r[3].GetDouble()) * sy);
                double radius = r.GetArrayLength() > 4 ? r[4].GetDouble() : 0;
                var card = radius <= 0 ? CreateRectRgn(left, top, right, bottom)
                    : CreateRoundRectRgn(left, top, right + 1, bottom + 1,
                        (int)(2 * radius * sx), (int)(2 * radius * sy));
                if (card == 0) return;
                try { if (CombineRgn(region, region, card, 2) == 0) return; } // RGN_OR
                finally { DeleteObject(card); }
            }
            if (SetWindowRgn(hwnd, region, true) != 0) region = 0; // ownership transferred to Windows
        }
        finally { if (region != 0) DeleteObject(region); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    private delegate bool EnumWindowProc(nint hwnd, nint param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint color,
        out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Bounds rect);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom,
        int ellipseWidth, int ellipseHeight);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint target, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
