using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace T3Watcher;

public partial class MainWindow
{
    private const int WindowPosChanging = 0x0046, WindowPosChanged = 0x0047;
    private const uint NoSize = 1, NoMove = 2, NoZOrder = 4, NoActivate = 0x10;
    private const uint PreviousWindow = 3;
    private static readonly nint NotTopmost = -2;
    private bool placing;
    private nint desktopHost;

    private void InitializeDesktopOrder()
    {
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source.AddHook(KeepDesktopOrder);
        };
        // Focus must still reach the editor, so WS_EX_NOACTIVATE is unsuitable.
        Activated += (_, _) => Dispatcher.InvokeAsync(PlaceOnDesktop, DispatcherPriority.Loaded);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.IsPinned) && !model.IsPinned)
                Dispatcher.InvokeAsync(PlaceOnDesktop, DispatcherPriority.Loaded);
        };
    }

    private nint KeepDesktopOrder(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg is not (WindowPosChanging or WindowPosChanged) || placing || model.IsPinned || lParam == 0) return 0;
        var pos = Marshal.PtrToStructure<WindowPosition>(lParam);
        if ((pos.Flags & NoZOrder) != 0) return 0;
        if (msg == WindowPosChanged)
        {
            Dispatcher.InvokeAsync(PlaceOnDesktop, DispatcherPriority.Loaded);
            return 0;
        }
        // Prevent activation from raising the whole desktop above other apps.
        // Allow WPF to leave the topmost band when the tray option is unchecked.
        if (pos.After != NotTopmost)
        {
            pos.Flags |= NoZOrder;
            Marshal.StructureToPtr(pos, lParam, false);
        }
        return 0;
    }

    private void PlaceOnDesktop()
    {
        if (placing || closed || model.IsPinned || !IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        // Explorer hosts its icons in Progman or in a WorkerW, depending on
        // the shell version. Stay immediately above that window, never behind it.
        if (desktopHost == 0 || FindWindowEx(desktopHost, 0, "SHELLDLL_DefView", null) == 0)
        {
            desktopHost = GetShellWindow();
            if (desktopHost != 0 && FindWindowEx(desktopHost, 0, "SHELLDLL_DefView", null) == 0)
            {
                nint worker = 0;
                while ((worker = FindWindowEx(0, worker, "WorkerW", null)) != 0)
                {
                    if (FindWindowEx(worker, 0, "SHELLDLL_DefView", null) == 0) continue;
                    desktopHost = worker;
                    break;
                }
            }
        }
        nint above = desktopHost == 0 ? 0 : GetWindow(desktopHost, PreviousWindow);
        // WPF gives a taskbar-hidden window a hidden owner. The owned panel
        // must stay above that owner when Explorer reorders the desktop.
        const uint owner = 4;
        if (above != 0 && above == GetWindow(hwnd, owner)) above = GetWindow(above, PreviousWindow);
        if (above == 0 || above == hwnd) return;
        placing = true;
        try
        {
            const uint flags = NoMove | NoSize | NoActivate;
            if ((GetWindowLong(hwnd, ExStyle) & 8) != 0)
                SetWindowPos(hwnd, NotTopmost, 0, 0, 0, 0, flags);
            SetWindowPos(hwnd, above, 0, 0, 0, 0, flags);
        }
        finally { placing = false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Hwnd, After;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y,
        int width, int height, uint flags);
}
