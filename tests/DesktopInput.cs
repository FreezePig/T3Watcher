using System.Runtime.InteropServices;
using System.IO;
using System.Text.Json;
using System.Text;
using System.Windows.Interop;
using Screen = System.Windows.Forms.Screen;
using T3Watcher;

internal static class DesktopInput
{
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Bounds { public int X, Y, Right, Bottom; }
    private delegate bool EnumProc(nint hwnd, nint parameter);
    private const uint NoMoveOrActivate = 0x213; // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER

    public static async Task CheckDisplays(MainWindow main, string folder)
    {
        var screens = Screen.AllScreens.OrderBy(s => s.Primary).ToArray();
        var hwnd = new WindowInteropHelper(main).Handle;
        Task<string> Js(string code) => main.Surface.CoreWebView2.ExecuteScriptAsync(code);
        await Js("""
            data.widgets.todo.box=[33,55,266,400];
            data.widgets.todo.viewport=[innerWidth,innerHeight];
            data.widgets.todo.locked=true;
            draw();
            document.querySelector('[data-act=settings]').click();
            document.querySelector('[data-act=identifyDisplays]').click();
            """);
        await Task.Delay(350);
        if (await Js("document.querySelectorAll('.displayChoice').length") != screens.Length.ToString())
            throw new Exception("Not all displays are selectable");
        var badges = new List<nint>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid != Environment.ProcessId || !IsWindowVisible(h)) return true;
            var name = new StringBuilder(80);
            GetWindowText(h, name, name.Capacity);
            if (name.ToString() == "T3Watcher.DisplayNumber") badges.Add(h);
            return true;
        }, 0);
        const int nonInteractive = 0x08000020;
        if (badges.Count != screens.Length || badges.Any(h => h == GetActiveWindow() ||
            (GetWindowLong(h, -20) & nonInteractive) != nonInteractive))
            throw new Exception($"Unexpected identification overlays: {badges.Count}");
        var identified = badges.Select(h => Screen.FromHandle(h).DeviceName).ToArray();
        var store = new TodoStore(Path.Combine(folder, "todos.sqlite3"));
        string? secondary = null;
        foreach (var screen in screens)
        {
            var area = screen.WorkingArea;
            if (!identified.Contains(screen.DeviceName))
                throw new Exception("Missing identification overlay for " + screen.DeviceName);
            string id = JsonSerializer.Serialize(screen.DeviceName);
            await Js($"[...document.querySelectorAll('.displayChoice')].find(el=>el.dataset.val==={id}).click()");
            bool ok = false;
            for (int i = 0; i < 24 && !ok; i++)
            {
                await Task.Delay(100);
                GetWindowRect(hwnd, out var r);
                if (r.X != area.Left || r.Y != area.Top || r.Right != area.Right || r.Bottom != area.Bottom) continue;
                ok = await Js($$"""
                    displays.current==={{id}} && Math.abs(innerWidth*devicePixelRatio-{{area.Width}})<3 &&
                    Math.abs(innerHeight*devicePixelRatio-{{area.Height}})<3 &&
                    [...document.querySelectorAll('.widget,.dock,#dialog')].every(el=>{
                        const r=el.getBoundingClientRect();
                        return r.width>0&&r.height>0&&r.left>=0&&r.top>=0&&r.right<=innerWidth+1&&r.bottom<=innerHeight+1;
                    })
                    """) == "true";
            }
            GetWindowRect(hwnd, out var actual);
            var metrics = await Js("[innerWidth,innerHeight,devicePixelRatio,displays.current]");
            Console.WriteLine($"Display {screen.DeviceName}: work={area} HWND={actual.X},{actual.Y},{actual.Right},{actual.Bottom} WebView={metrics}");
            if (!ok) throw new Exception("Display bounds, scale or settings incorrect");
            await Task.Delay(250);
            CheckMouseTarget(main);
            CheckMouseTarget(main, center: true, expectWidget: true);
            if (!screen.Primary && secondary == null)
            {
                store.LoadCalendar(new());
                secondary = store.PreferredDisplay;
            }
        }
        if (await Js("boxFor('todo').join()==='33,55,266,400'&&data.widgets.todo.locked")!="true")
            throw new Exception("A round trip changed manual panel geometry");
        var layout = store.LoadCalendar(new());
        if (screens.Length > 1)
        {
            var primary = store.PreferredDisplay;
            if (string.IsNullOrEmpty(secondary) || string.IsNullOrEmpty(primary) || secondary == primary ||
                layout.Widgets["todo"].Viewport == null)
                throw new Exception("Monitor selection or custom placement not saved");
            async Task ReloadOn(string key, Screen expected)
            {
                store.SaveDisplay(key);
                await Js("post('reload')");
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(100);
                    if (Screen.FromHandle(hwnd).DeviceName == expected.DeviceName &&
                        await Js("displays.current") == JsonSerializer.Serialize(expected.DeviceName)) return;
                }
                throw new Exception("Failed to restore display or fall back to primary");
            }
            await ReloadOn(secondary, screens[0]);
            await ReloadOn("disconnected-test-monitor", screens[^1]);
            store.SaveDisplay(primary);
        }
        for (int i = 0; i < 20 && badges.Any(IsWindowVisible); i++) await Task.Delay(100);
        if (badges.Any(IsWindowVisible)) throw new Exception("Identification overlays did not close");
        await Js("closeDialog();toggleLayout()");
        await Task.Delay(200);
        Console.WriteLine("PASS display selection, scaling, persistence, identification and round trip");
    }

    public static async Task CheckDesktopOrder(MainWindow main)
    {
        var host = new WindowInteropHelper(main).Handle;
        using var app = new HwndSource(new HwndSourceParameters("Normal application", 2, 2)
        {
            WindowStyle = unchecked((int)0x80000000), PositionX = -5000, PositionY = -5000
        });
        SetWindowPos(app.Handle, 0, 0, 0, 0, 0, NoMoveOrActivate | 0x40);
        // Request activation on this test thread only, without taking foreground
        // from the user. Also simulate the usual request to raise the window.
        SetActiveWindow(host);
        SetWindowPos(host, 0, 0, 0, 0, 0, NoMoveOrActivate);
        var focus = await main.Surface.CoreWebView2.ExecuteScriptAsync(
            "document.querySelector('#quick textarea').focus();document.activeElement.matches('#quick textarea')");
        await Task.Delay(150);
        var order = new List<nint>();
        EnumWindows((h, _) => { order.Add(h); return true; }, 0);
        int normal = order.IndexOf(app.Handle), panel = order.IndexOf(host), shell = order.IndexOf(GetShellWindow());
        if (focus != "true" || normal < 0 || panel <= normal || panel >= shell)
            throw new Exception($"Unexpected desktop stack app={normal}, panel={panel}, shell={shell}, focus={focus}");
        Console.WriteLine($"PASS keyboard focus and desktop order app={normal}, panel={panel}, shell={shell}");
    }

    // A small test HWND stands in for Explorer. Reproduce the capture window's
    // usual position directly above it. No system mouse movement or injection.
    public static void CheckMouseTarget(MainWindow main, bool center = false, bool expectWidget = false)
    {
        nint host = new WindowInteropHelper(main).Handle;
        GetWindowRect(host, out var area);
        var point = new NativePoint
        {
            X = center ? (area.Right + area.X) / 2 : area.X + 8,
            Y = center ? (area.Bottom + area.Y) / 2 : area.Y + 8
        };
        using var receiver = new HwndSource(new HwndSourceParameters("Desktop input test", 3, 3)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x8000080,
            PositionX = point.X - 1, PositionY = point.Y - 1
        });
        var target = receiver.Handle;
        int received = 0;
        receiver.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (msg is 0x201 or 0x202 or 0x204 or 0x205) { received++; handled = true; }
            return 0;
        });
        uint browser = (uint)main.Surface.CoreWebView2.BrowserProcessId;
        var helpers = new List<nint>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid != browser || !IsWindowVisible(h)) return true;
            var name = new StringBuilder(80);
            GetClassName(h, name, name.Capacity);
            GetWindowRect(h, out var bounds);
            if (name.ToString().StartsWith("Chrome_WidgetWin_") && bounds.X <= point.X && bounds.Y <= point.Y &&
                bounds.Right > point.X && bounds.Bottom > point.Y) helpers.Add(h);
            return true;
        }, 0);

        var oldOrder = new Stack<(nint Window, nint Previous)>();
        try
        {
            if (!SetWindowPos(target, -1, point.X - 1, point.Y - 1, 3, 3, 0x250) || WindowFromPoint(point) != target)
                throw new Exception($"Test receiver not ready {target} hit {WindowFromPoint(point)}");
            foreach (var h in helpers)
            {
                if (!GetLayeredWindowAttributes(h, out _, out var alpha, out _) || alpha != 0)
                    throw new Exception("Unexpected browser popup");
                oldOrder.Push((h, GetWindow(h, 3)));
                if (!SetWindowPos(h, -1, 0, 0, 0, 0, NoMoveOrActivate)) throw new Exception("Cannot establish test order");
            }
            if (main.IsVisible)
            {
                oldOrder.Push((host, GetWindow(host, 3)));
                if (!SetWindowPos(host, -1, 0, 0, 0, 0, NoMoveOrActivate)) throw new Exception("Cannot establish host order");
            }
            if (expectWidget)
            {
                if (WindowFromPoint(point) != host) throw new Exception("A visible component stopped receiving clicks");
                Console.WriteLine("PASS visible widget receives input");
                return;
            }
            // Check Windows routing before dispatching button messages to the
            // isolated receiver. Never send anything to an unrelated window.
            foreach (int msg in new[] { 0x201, 0x202, 0x204, 0x205 })
            {
                var hit = WindowFromPoint(point);
                if (hit != target) throw new Exception($"Desktop input intercepted by {GetAncestor(hit, 2)}");
                SendMessage(target, msg, 0, 0x00010001);
            }
            if (received != 4) throw new Exception("Button events did not reach the receiver");
            Console.WriteLine($"PASS desktop left/right, visible={main.IsVisible}, center={center}, browser overlays={helpers.Count}");
        }
        finally
        {
            foreach (var (hwnd, old) in oldOrder)
            {
                SetWindowPos(hwnd, -2, 0, 0, 0, 0, NoMoveOrActivate);
                if (old != target) SetWindowPos(hwnd, old, 0, 0, 0, 0, NoMoveOrActivate);
            }
        }
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(nint h, int index);
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint h, StringBuilder title, int size);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint h, StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint h, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out Bounds r);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint h, int kind);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint h, out uint color, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint h, int msg, nint w, nint l);
}
