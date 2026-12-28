using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using T3Watcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "src", "T3Watcher.csproj")))
            root = root.Parent ?? throw new InvalidOperationException("Run the tests inside the T3Watcher project.");
        string run = Path.Combine(root.FullName, ".temp-delete", "desktop-v058", "tests", Guid.NewGuid().ToString("N"));
        Console.WriteLine(run);
        TestCalendar(Path.Combine(run, "calendar.sqlite3"));
        if (!args.Contains("--desktop")) return 0;

        var app = new Application();
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", "1");
        var window = new MainWindow(run, monitor: false) { ShowActivated = false, Opacity = 0.01 };
        Check(Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE") is null,
            "T3 desktop protocol must not inherit Node mode");
        window.Loaded += async (_, _) =>
        {
            try
            {
                await TestDesktop(window, run).WaitAsync(TimeSpan.FromSeconds(35));
                Console.WriteLine("PASS WebView2, desktop clipping, editing, links, calendar and dock");
                if (args.Contains("--live"))
                {
                    var model = (MonitorViewModel)window.DataContext;
                    bool receivedSnapshot = false;
                    model.CatalogChanged += () => receivedSnapshot = true;
                    await model.StartAsync().WaitAsync(TimeSpan.FromSeconds(45));
                    Check(receivedSnapshot, "No live snapshot. " + model.FooterStatus);
                    int total = model.VisibleThreads.Count;
                    int identified = model.VisibleThreads.Count(t => t.SessionKey != null);
                    int bindable = model.VisibleThreads.Count(t => t.CanBind);
                    await Task.Delay(300);
                    var script = "threads.filter(t=>t.status!==3).length";
                    Check(await window.Surface.CoreWebView2.ExecuteScriptAsync(script) == total.ToString(), "catalog delivery");
                    if (bindable == 0)
                    {
                        Check(await window.Surface.CoreWebView2.ExecuteScriptAsync("""
                            (()=>{picker(chosen);const empty=!!$('.sessionPicker .empty')&&!$('.sessionChoice');
                                closeDialog();return empty})()
                            """) == "true", "no unsettled session candidates");
                    }
                    else
                    {
                        Check(identified == total, "missing environment identity");
                        var linked = await window.Surface.CoreWebView2.ExecuteScriptAsync("""
                            (()=>{
                                const t=threads.find(row=>row.linkable);
                                const item=data.tasks[0],slot=block(blockId);
                                associate(t.id,slot.id);
                                if(item.links.length||'links' in slot)return false;
                                associate(t.id,item.id);
                                const group=document.querySelectorAll('.linklist .thread');
                                return group.length===1 && group[0].dataset.owner===item.id &&
                                    group[0].querySelectorAll('[data-act=unlink]').length===1;
                            })()
                            """);
                        Check(linked == "true", "session links belong to the task only");
                        await Task.Delay(350);
                        var local = new TodoStore(Path.Combine(run, "todos.sqlite3")).LoadCalendar(new());
                        Check(local.Tasks.Single().Links.Length == 1 && local.Blocks.Length == 2, "link persistence");
                    }
                    Check(await window.Surface.CoreWebView2.ExecuteScriptAsync("threads.filter(t=>t.linkable).length") ==
                        bindable.ToString(), "binding eligibility");
                    Console.WriteLine($"PASS read-only T3 catalog, {bindable}/{total} linkable, {model.VisibleThreads.Count(t => t.CanOpen)} routes");
                }
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                app.Shutdown(1);
            }
        };
        return app.Run(window);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void TestCalendar(string file)
    {
        static bool Unsettled(string json, bool listed = true) =>
            MonitorData.IsUnsettledCandidate(JsonSerializer.Deserialize<JsonElement>(json), listed);
        Check(Unsettled("""{"settled":false}""") && Unsettled("""{"settledAt":null}""") &&
            !Unsettled("""{"settled":true,"settledAt":null}""") &&
            !Unsettled("""{"settled":false,"settledAt":"2026-12-27T10:00:00Z"}""") &&
            !Unsettled("""{"settled":false}""", listed: false) && !Unsettled("{}"),
            "only confirmed unsettled sessions from the current list are candidates");
        var legacy = new TodoStore(file);
        var old = legacy.Create("原有待办");
        var session = new TodoSessionReference(new("a", "thread"), "会话",
            new(new("a", "project"), "项目"), "https://app.t3.codes/threads/a/thread");
        legacy.Link(old.Id, old.Revision, session);
        var directory = new SessionDirectory();
        var store = new TodoStore(file);
        var initial = store.LoadCalendar(directory);
        var task = initial.Tasks.Single();
        Check(task.Id == old.Id && task.Project == "项目" && directory.Resolve(task.Links.Single()) == session, "legacy identity");
        var special = session with { Key = new("b", "thread"), Link = "https://app.t3.codes/threads/b/thread" };
        var key = directory.Remember(special);
        Check(key != task.Links[0], "same thread ID across environments");
        directory.Remember(session with { Link = null });
        Check(directory.TryResolve(task.Links[0], out var cached) &&
            MonitorData.ThreadLinks(cached.Link, cached.Key.ThreadId, cached.Key.EnvironmentId).Desktop?.AbsoluteUri ==
                "t3code://threads/a/thread", "missing live route keeps the saved route in the right environment");
        Check(MonitorData.ThreadLinks(session.Link, "thread", "b").Desktop is null, "route validation");
        const string child = "https://app.t3.codes/threads/a/agent%3Achild%3Arun";
        var route = MonitorData.ThreadLinks(child, "agent:child:run", "a");
        Check(route.Desktop?.AbsoluteUri == "t3code://threads/a/agent%3Achild%3Arun" &&
            route.Link?.AbsoluteUri == child, "subagent route");
        Check(MonitorData.ThreadLinks(child, "agent:other:run").Desktop is null &&
            MonitorData.ThreadLinks(child.Replace("%3A", "%2F"), "agent/child/run").Desktop is null &&
            MonitorData.ThreadLinks(child.Replace("%3A", "%253A"), "agent:child:run").Desktop is null, "reject mismatched routes");
        var first = new CalendarBlock(Guid.NewGuid(), task.Id, new(2027, 1, 31), 600, 660, false, "第一段", true);
        var second = first with { Id = Guid.NewGuid(), Date = first.Date.AddDays(1), Done = false };
        var next = initial with
        {
            Tasks = [task with { Description = "## 记录\n- 进度", Color = 2 }],
            Blocks = [first, second], View = 7,
            Widgets = new(initial.Widgets) { ["todo"] = new(0, false, true, false, [10, 20, 300, 420]) }
        };
        store.SaveCalendar(next, directory);
        // Simulate v0.5.3 data. The same session may already be attached to
        // the task, to several blocks, or to a thread in another environment.
        void SeedBlock(Guid id, string json)
        {
            using var db = new SqliteConnection($"Data Source={file};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE calendar_blocks SET sessions=$json WHERE id=$id";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$json", json);
            Check(command.ExecuteNonQuery() == 1, "legacy block fixture");
        }
        SeedBlock(first.Id, JsonSerializer.Serialize(new[] { session with { Title = "旧会话名" }, special }));
        SeedBlock(second.Id, "[null]");
        var before = legacy.Load().Single().Revision;
        try { new TodoStore(file).LoadCalendar(new()); throw new Exception("invalid block link was accepted"); }
        catch (TodoStoreException) { }
        Check(legacy.Load().Single().Sessions.Count == 1, "no partial import after a malformed block");
        SeedBlock(second.Id, JsonSerializer.Serialize(new[] { special }));
        var reopened = new TodoStore(file);
        var offline = new SessionDirectory();
        var state = reopened.LoadCalendar(offline);
        Check(state.View == 7 && state.Widgets["todo"].Alpha == 0 && state.Widgets["todo"].Box![3] == 420, "layout");
        Check(state.Tasks[0].Description == next.Tasks[0].Description && state.Tasks[0].Color == 2, "details");
        Check(state.Tasks[0].Links.Length == 2 && state.Tasks[0].Links.Select(offline.Resolve).ToHashSet().SetEquals([session, special]) &&
            legacy.Load().Single().Revision == before + 1 && state.Blocks.Length == 2 &&
            state.Blocks[0].Date == first.Date && state.Blocks[0].Done && !state.Tasks[0].Done, "independent blocks");
        var unbound = state with { Tasks = [state.Tasks[0] with { Links = [task.Links.Single()] }] };
        reopened.SaveCalendar(unbound, offline);
        Check(new TodoStore(file).LoadCalendar(new()).Tasks.Single().Links.Length == 1 &&
            legacy.Load().Single().Revision == before + 2, "unlinked sessions must not return on reload");
        reopened.SaveCalendar(state, offline);
        reopened.SaveCalendar(state with { Blocks = [] }, offline);
        Check(legacy.Load().Single().Sessions.Count == 2, "removing all slots preserves the parent links");
        reopened.SaveCalendar(state, offline);
        var bad = state with { View = 30, Tasks = [state.Tasks[0] with { Links = ["missing"] }] };
        try { reopened.SaveCalendar(bad, offline); throw new Exception("invalid session was accepted"); }
        catch (TodoStoreException) { }
        Check(new TodoStore(file).LoadCalendar(new()).View == 7, "transaction rollback");
        reopened.SaveCalendar(state with { Tasks = [], Blocks = [] }, offline);
        Check(legacy.Load().Count == 0, "delete");
        reopened.SaveCalendar(state, offline);
        Check(legacy.Load().Single().CreatedAt == old.CreatedAt && reopened.LoadCalendar(offline).Blocks.Length == 2, "undo");
        var current = legacy.Load().Single();
        legacy.Rename(current.Id, current.Revision, "另一个实例");
        try { reopened.SaveCalendar(state with { Blocks = [] }, offline); throw new Exception("lost update"); }
        catch (TodoConflictException) { }
        Check(legacy.Load().Single().Title == "另一个实例", "conflict");
        Console.WriteLine("PASS task-only migration, deduplication, unlink, scheduling, rollback, undo and conflict");
    }

    private static async Task CheckPanelDrag(MainWindow window, string folder)
    {
        var web = window.Surface.CoreWebView2;
        Task<string> Js(string code) => web.ExecuteScriptAsync(code);
        Task Mouse(string type, int x, int y) => web.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type, x, y, button = "left", buttons = type == "mouseReleased" ? 0 : 1, clickCount = 1 }));
        var hwnd = new WindowInteropHelper(window).Handle;
        double scale = JsonSerializer.Deserialize<double>(await Js("devicePixelRatio"));
        var region = CreateRectRgn(0, 0, 0, 0);
        bool Hit(int x, int y) => PtInRegion(region, (int)Math.Round(x * scale), (int)Math.Round(y * scale));
        var store = new TodoStore(Path.Combine(folder, "todos.sqlite3"));
        // The dock can overlap the sampled corner and resize handle on short
        // displays. Only the panel under test should contribute to the region.
        await Js("window.originalWidgets=clone(data.widgets);$('.dock').hidden=true");
        try
        {
            foreach (var (id, opacity) in new[] { ("todo", 75), ("cal", 100), ("mon", 0) })
            {
                await Js($$"""
                    for(const k of keys)Object.assign(data.widgets[k],{
                        hidden:k!=='{{id}}',alpha:{{opacity}},box:[80,10,400,320],viewport:[desk.clientWidth,desk.clientHeight]
                    });
                    draw();
                    """);
                await Task.Delay(120);
                await Mouse("mousePressed", 110, 36);
                await Mouse("mouseMoved", 124, 44);
                await Task.Delay(80);
                var firstClip = await Js("previousRegion");
                await Mouse("mouseMoved", 142, 46);
                await Task.Delay(100);
                Check(await Js($"drag?.active && drag.id==='{id}' && Math.round($('#{id}').getBoundingClientRect().x)===112 && data.widgets.{id}.box[0]===80") == "true",
                    id + " did not follow the pointer");
                // Web messages can reach the HWND before the WebView frame they describe.
                Check(firstClip == await Js("previousRegion") && GetWindowRgn(hwnd, region) == 3 &&
                    Hit(96, 180) && Hit(510, 180) && !Hit(1, 1),
                    id + " moving clip cut through successive frames or covered the desktop");
                await Mouse("mouseReleased", 146, 48);
                await Task.Delay(130);
                var widget = store.LoadCalendar(new()).Widgets[id];
                Check(widget.Box?.Select(v => Math.Round(v)).ToArray() is [116, 22, 400, 320] && widget.Viewport != null,
                    id + " release position was not saved");
                Check(GetWindowRgn(hwnd, region) == 3 && !Hit(96, 180) && Hit(118, 180) &&
                    !Hit(118, 24) && !Hit(514, 24) && !Hit(118, 340) && !Hit(514, 340), id + " rounded clip after drop");
                await Mouse("mousePressed", 146, 48);
                await Mouse("mouseMoved", 12, 64);
                await Task.Delay(90);
                Check(GetWindowRgn(hwnd, region) == 3 && Hit(5, 180) && Hit(514, 180) && !Hit(1, 1),
                    id + " lost a frame during a fast move");
                web.PostWebMessageAsJson("""{"type":"cancelDrag"}""");
                await Task.Delay(80);
                await Mouse("mouseReleased", 12, 64);
                Check(await Js($"!drag && Math.round($('#{id}').getBoundingClientRect().x)===116 && Math.round(boxFor('{id}')[1])===22") == "true",
                    id + " cancelled move");
            }
            await Mouse("mousePressed", 505, 331);
            await Mouse("mouseMoved", 525, 341);
            await Mouse("mouseReleased", 525, 341);
            Check(await Js("boxFor('mon').map(Math.round).join()==='116,22,420,330'") == "true", "rounded resize handle");
            await Js("data.widgets.mon.locked=true;draw()");
            await Mouse("mousePressed", 146, 48);
            await Mouse("mouseMoved", 180, 64);
            await Mouse("mouseReleased", 180, 64);
            Check(await Js("boxFor('mon').map(Math.round).join()==='116,22,420,330' && !$('.handle',mon)") == "true", "locked panel");
            // Simulate a short workspace where the default height is below 320.
            await Js("""
                layoutMap.mon=[80,10,400,302];
                Object.assign(data.widgets.mon,{locked:false,box:null,viewport:null});
                position('mon');renderMon();
                """);
            await Mouse("mousePressed", 469, 301);
            await Mouse("mouseMoved", 489, 301);
            await Mouse("mouseReleased", 489, 301);
            Check(await Js("boxFor('mon').map(Math.round).join()==='80,10,420,302'") == "true",
                "horizontal resize changed compact panel height");
        }
        finally
        {
            DeleteObject(region);
            await Js("data.widgets=originalWidgets;delete window.originalWidgets;$('.dock').hidden=false;draw();save()");
        }
        Console.WriteLine("PASS panel movement, captured frames, release, cancel and rounded native clips");
    }

    private static async Task TestDesktop(MainWindow window, string folder)
    {
        for (int i = 0; i < 100 && window.Surface.CoreWebView2 is null; i++) await Task.Delay(100);
        var web = window.Surface.CoreWebView2 ?? throw new Exception("WebView2 unavailable");
        async Task<string> Js(string code) => await web.ExecuteScriptAsync(code);
        for (int i = 0; i < 90; i++)
        {
            if (await Js("!!document.querySelector('#quick textarea')") == "true") break;
            await Task.Delay(100);
        }
        Check(await Js("!!document.querySelector('#quick textarea')") == "true",
            "Desktop did not initialize " + await Js("[location.href,document.body.innerText.slice(0,200),typeof PM,typeof post]"));
        await Task.Delay(450);
        var region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            Check(GetWindowRgn(new WindowInteropHelper(window).Handle, region) == 3 &&
                !PtInRegion(region, 1, 1), "Windows did not clip the gaps between cards");
        }
        finally { DeleteObject(region); }
        // WebView2 can report DOM readiness before WPF has received the first
        // composed calendar frame. Wait for visible content before sampling edges.
        var frame = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var pixels = new byte[4 * frame.PixelWidth * frame.PixelHeight];
        int alpha = 0;
        for (int i = 0; i < 20 && alpha == 0; i++)
        {
            if (i > 0) await Task.Delay(100);
            frame.Clear();
            frame.Render(window.Surface);
            frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
            alpha = pixels[4 * ((frame.PixelHeight / 2) * frame.PixelWidth + frame.PixelWidth / 2) + 3];
        }
        Check(pixels[3] == 0 && alpha is > 0 and < 255, $"unexpected card transparency {pixels[3]}, {alpha}");
        var dock = System.Text.Json.JsonSerializer.Deserialize<double[]>(await Js("""
            (()=>{
                const r=document.querySelector('.dock').getBoundingClientRect();
                return [r.left/innerWidth,r.top/innerHeight,r.bottom/innerHeight];
            })()
            """))!;
        int left = (int)Math.Round(dock[0] * frame.PixelWidth) + 1;
        int top = (int)Math.Round(dock[1] * frame.PixelHeight) + 1;
        int bottom = (int)Math.Round(dock[2] * frame.PixelHeight) - 2;
        int DockAlpha(int y) => pixels[4 * (y * frame.PixelWidth + left) + 3];
        Check(DockAlpha(top) == 0 && DockAlpha(bottom) == 0 && DockAlpha((top + bottom) / 2) > 0,
            $"dock edge opacity {DockAlpha(top)}, {DockAlpha((top + bottom) / 2)}, {DockAlpha(bottom)}");
        var corners = JsonSerializer.Deserialize<double[][]>(await Js("""
            $$('.widget').map(el=>{
                const r=el.getBoundingClientRect();
                return [(r.right-2)/innerWidth,(r.top+2)/innerHeight];
            })
            """))!;
        foreach (var corner in corners)
        {
            int x = (int)(corner[0] * frame.PixelWidth), y = (int)(corner[1] * frame.PixelHeight);
            int edge = pixels[4 * (y * frame.PixelWidth + x) + 3];
            Check(edge == 0, $"widget shadow outside rounded corner at {x},{y}: alpha {edge}");
        }
        await CheckPanelDrag(window, folder);
        Check(await Js("""
            (()=>{
                const groups=[...document.querySelectorAll('#mon [data-act=fold]')];
                return groups.map(el=>el.ariaExpanded).join()==='true,true,false' &&
                    ['运行中','处理中','已完成'].every((label,i)=>groups[i].textContent.includes(label));
            })()
            """) == "true", "session groups and initial collapse");
        Check(await Js("""
            (()=>{
                const fixture=[null,'完成','恢复'].map((review,status)=>({
                    id:'fixture'+status,name:'示例',project:'测试',agentName:'T3',agent:3,status,review,linkable:true,unread:status===1
                }));
                const initial={sessions:threads,projects,sortMode,waitingCount};
                try {
                    setCatalog({...initial,sessions:fixture});
                    function drop(source,selector){
                        const el=document.querySelector(selector);
                        el.scrollIntoView({block:'nearest'});
                        const r=el.getBoundingClientRect();
                        return dropInfo(r.left+r.width/2,r.top+r.height/2,{kind:'th',id:fixture[source].id});
                    }
                    const running='[data-group="0"] .section',work='[data-group="1"] .section',done='[data-group="2"] .section';
                    const pending=document.querySelector('[data-group="1"] .thread');
                    if(!pending.textContent.includes('待查看')||getComputedStyle(pending).boxShadow!=='none'||
                       pending.querySelectorAll('button').length!==1)return false;
                    return !document.querySelector('[title],#menu,[data-act=review]') &&
                        drop(1,done)?.review==='完成' && drop(2,work)?.review==='恢复' &&
                        !drop(0,work) && !drop(0,done) && !drop(1,running) && !drop(2,running) &&
                        !drop(2,done) && !drop(1,work) && !drop(1,'.timeline') && !drop(1,'.taskList');
                } finally {setCatalog(initial)}
            })()
            """) == "true", "only allow session changes between processing and completed");
        var model = (MonitorViewModel)window.DataContext;
        Check(!model.IsPinned, "must start at desktop level");
        await DesktopInput.CheckDesktopOrder(window);
        // Only the explicit tray override may raise the window for the input probes.
        model.IsPinned = true;
        await Task.Delay(100);
        DesktopInput.CheckMouseTarget(window);
        DesktopInput.CheckMouseTarget(window, center: true, expectWidget: true);
        await Js("desk.classList.add('dragging')");
        await Task.Delay(150);
        DesktopInput.CheckMouseTarget(window);
        await Js("desk.classList.remove('dragging')");
        await Js("document.querySelector('[data-act=newTask]').click()");
        await Task.Delay(150);
        DesktopInput.CheckMouseTarget(window);
        await Js("closeDialog();document.querySelector('[data-act=layout]').click()");
        await Task.Delay(200);
        Check(await Js("document.querySelectorAll('.widget:not([hidden])').length") == "0", "hide widgets");
        DesktopInput.CheckMouseTarget(window, center: true);
        window.Hide();
        await Task.Delay(180);
        DesktopInput.CheckMouseTarget(window, center: true);
        window.Show();
        await Task.Delay(250);
        DesktopInput.CheckMouseTarget(window, center: true);
        await Js("document.querySelector('[data-act=layout]').click()");
        await Task.Delay(150);
        Check(await Js("document.querySelectorAll('.widget:not([hidden])').length") == "3", "restore widgets");
        await DesktopInput.CheckDisplays(window, folder);
        DesktopInput.CheckMouseTarget(window);
        DesktopInput.CheckMouseTarget(window, center: true, expectWidget: true);
        model.IsPinned = false;
        await Task.Delay(100);
        await DesktopInput.CheckDesktopOrder(window);
        Check(await Js("""
            (()=>{
                document.querySelector('[data-act=settings]').click();
                const panel=id=>document.querySelector('[data-panel="'+id+'"]');
                if(document.querySelectorAll('.panelPrefs').length!==3 ||
                   document.querySelector('.panelPrefs button,[title],[data-act=menu],[data-act=help]'))return false;
                const set=(id,type,value)=>{
                    const field=panel(id).querySelector('[type='+type+']');
                    field.value=value;
                    for(const event of ['input','change'])field.dispatchEvent(new Event(event,{bubbles:true}));
                };
                set('todo','number','0');
                set('cal','range','42');
                panel('mon').querySelector('[name=pin]').click();
                panel('todo').querySelector('[name=locked]').click();
                panel('cal').querySelector('[name=hidden]').click();
                const ok=panel('todo').querySelector('[type=range]').value==='0' &&
                    panel('cal').querySelector('[type=number]').value==='42' &&
                    cal.hidden && todo.classList.contains('clear') && !todo.querySelector('.handle') &&
                    +mon.style.zIndex>+cal.style.zIndex;
                closeDialog();
                return ok;
            })()
            """) == "true", "unified panel settings");
        await Task.Delay(300);
        var prefs = new TodoStore(Path.Combine(folder, "todos.sqlite3")).LoadCalendar(new()).Widgets;
        Check(prefs["todo"] is { Alpha: 0, Locked: true } && prefs["cal"] is { Alpha: 42, Hidden: true } &&
            prefs["mon"] is { Alpha: 75, Pin: true }, "independent panel settings persisted");
        await Js("document.querySelector('[data-act=layout]').click()");
        Console.WriteLine("PASS session drag targets, tooltip removal and independent settings");
        var backspace = await Js("""
            (()=>{
                function press(key,repeat=false){
                    noteView.dom.dispatchEvent(new KeyboardEvent('keydown',{
                        key,keyCode:key==='Enter'?13:8,repeat,bubbles:true,cancelable:true
                    }));
                }
                const value=()=>document.querySelector('#taskForm').elements.description.value;
                try {
                    for(const [line,marker] of [['1. 步骤','2. '],['- 步骤','- '],['正文','']]){
                        taskForm({name:'退格验证',project:'个人',color:0,description:line});
                        noteView.dispatch(noteView.state.tr.setSelection(PM.TextSelection.atEnd(noteView.state.doc)));
                        press('Enter');
                        if(value()!==line+'\n'+marker)return 'newline '+value();
                        press('Backspace');
                        if(marker){
                            if(value()!==line+'\n')return 'remove marker '+value();
                            press('Backspace',true);
                        }
                        const {doc,selection}=noteView.state;
                        if(value()!==line||!selection.eq(PM.TextSelection.atEnd(doc)))return 'return to '+line+': '+doc;
                    }
                    const link='[乙](https://example.org/)';
                    taskForm({name:'退格验证',project:'个人',color:0,description:'3. 甲\n4. '+link+'\n5. 丙'});
                    const start=noteView.posAtDOM(noteView.dom.querySelector('li:nth-child(2) div'),0);
                    noteView.dispatch(noteView.state.tr.setSelection(PM.TextSelection.create(noteView.state.doc,start)));
                    press('Backspace');
                    press('Backspace',true);
                    if(value()!=='3. 甲'+link+'\n4. 丙'||noteView.state.selection.$cursor?.parentOffset!==1)
                        return 'merge middle item '+value();
                    if(!parseDescription(value()).eq(noteView.state.doc))return 'list changed on reopen';
                    return 'ok';
                } finally {closeDialog()}
            })()
            """);
        Check(backspace == "\"ok\"", "description Backspace " + backspace);
        Console.WriteLine("PASS description Backspace, cursor position, links and list numbering");
        var result = await Js("""
            (()=>{
              const input=document.querySelector('#quick textarea');
              input.value='待办验证\n## 记录\n- [链接](https://example.org/)';
              input.dispatchEvent(new Event('input',{bubbles:true}));
              input.form.requestSubmit();
              document.querySelector('[data-act=editTask]').click();
              if(!document.querySelector('.ProseMirror h2')||!document.querySelector('.ProseMirror a'))return 'markdown';
              if(document.querySelector('[title]'))return 'unexpected tooltip';
              document.querySelector('#taskForm').requestSubmit();
              document.querySelector('.taskname').click();
              if(document.querySelectorAll('#mon [data-act=pick]').length!==1)return 'duplicate binding action';
              for(let i=0;i<2;i++){
                document.querySelector('[data-act=schedule]').click();
                document.querySelector('#blockForm').requestSubmit();
              }
              if(document.querySelectorAll('#mon [data-act=pick]').length!==1||
                  /TODO\s*公共|时段专属/.test(document.querySelector('#mon').innerText))return 'block binding action';
              return document.querySelectorAll('.event').length;
            })()
            """);
        Check(result == "2", "UI schedule returned " + result + " " + await Js("document.body.innerText.slice(-300)"));
        await Js("""
            (()=>{
                const session={id:'click',name:'已绑定',project:'测试',agentName:'T3',agent:3,status:1,linkable:true};
                window.clickProbe={original:channel.postMessage,messages:[],catalog:{sessions:threads,projects,sortMode,waitingCount}};
                channel.postMessage=message=>clickProbe.messages.push(message);
                task(chosen).links=[session.id];
                setCatalog({...clickProbe.catalog,sessions:[session]});renderMon();
            })()
            """);
        async Task Click(string selector, string? update = null)
        {
            var point = JsonSerializer.Deserialize<double[]>(await Js($$"""
                (()=>{
                    const target=$({{JsonSerializer.Serialize(selector)}});
                    target.scrollIntoView({block:'nearest'});
                    const r=target.getBoundingClientRect();
                    return [r.x+r.width/2,r.y+r.height/2];
                })()
                """))!;
            async Task Mouse(string type, int buttons) => await web.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                JsonSerializer.Serialize(new { type, x = point[0], y = point[1], button = "left", buttons, clickCount = 1 }));
            await Mouse("mousePressed", 1);
            if (update != null)
            {
                web.PostWebMessageAsJson(await Js("({type:'catalog',projects,sortMode,sessions:[{...threads[0]," + update + "}]})"));
                for (int i = 0; i < 20 && await Js("!!pendingCatalog") != "true"; i++) await Task.Delay(20);
                Check(await Js("!!pendingCatalog") == "true", "defer refresh while pressing " + selector);
            }
            await Mouse("mouseReleased", 0);
            for (int i = 0; i < 20 && await Js("!!pendingCatalog") == "true"; i++) await Task.Delay(20);
            Check(await Js("!!pendingCatalog") == "false", "refresh after click " + selector);
        }
        const string opens = "clickProbe.messages.filter(m=>m.type==='open'&&m.id==='click').length";
        await Click(".linklist .tt");
        Check(await Js(opens) == "1", "plain linked session click");
        await Click(".linklist .tt", "name:'已更新',status:3,linkable:false");
        Check(await Js(opens) == "2" && await Js("$('.linklist .tt').textContent==='已更新'") == "true",
            "live click during refresh");
        await Click(".linklist .tt", "name:'离线'");
        Check(await Js(opens) == "3", "saved route click during refresh");
        await Click(".linklist [data-act=unlink]", "status:1,linkable:true");
        Check(await Js(opens) == "3" && await Js("task(chosen).links.length") == "0", "unlink without opening");
        await Js("picker(chosen)");
        await Click(".projectGroup summary", "name:'候选'");
        Check(await Js("$('.projectGroup').open") == "false", "collapse project during refresh");
        await Click(".projectGroup summary", "name:'更新候选'");
        await Click(".sessionChoice", "linkable:false");
        Check(await Js("!task(chosen).links.length&&!!$('.sessionPicker .empty')") == "true",
            "reject candidate settled during press");
        await Js("setCatalog({...clickProbe.catalog,sessions:[{...threads[0],linkable:true}]})");
        await Click(".sessionChoice", "name:'仍可绑定'");
        Check(await Js("task(chosen).links.join()") == "\"click\"", "bind valid candidate during refresh");
        await Js("""
            closeDialog();task(chosen).links=[];channel.postMessage=clickProbe.original;
            undoState=null;setCatalog(clickProbe.catalog);draw();delete window.clickProbe;
            """);
        await Js("$('.toast').hidden=true;sessionAction('open','unknown-session')");
        for (int i = 0; i < 20 && await Js("$('.toast').hidden") == "true"; i++) await Task.Delay(25);
        Check(await Js("!$('.toast').hidden&&$('.toast').textContent.includes('无法打开会话')&&errorBar.hidden") == "true",
            "missing session route shows a notice without a save error");
        var pickerResult = await Js("""
            (()=>{
                const item=task(chosen),original={sessions:threads,projects,sortMode,waitingCount};
                const session=(id,name,project,projectId,environmentId='local')=>({
                    id,name,project,projectId,environmentId,agentName:'T3',agent:3,status:2,linkable:true
                });
                const current=session('first','设计稿',item.project,'p1');
                const rows=[session('other','核对','同名','p2'),current,session('remote','核对','同名','p2','remote'),
                    {...current,id:'second',name:'设计复核',status:0},{...current,id:'linked'},
                    {...current,id:'settled',linkable:false},{...current,id:'offline',status:3,linkable:false}];
                const update=()=>setCatalog({...original,sessions:rows});
                const choices=()=>$$('.sessionChoice').map(b=>b.dataset.val);
                const search=value=>{const el=$('#linkSearch');el.value=value;el.dispatchEvent(new Event('input'))};
                const send=channel.postMessage;
                try {
                    channel.postMessage=()=>{};
                    setCatalog({...original,sessions:[]});picker(chosen);
                    if(!$('.sessionPicker .empty')||choices().length)return 'empty catalog';
                    setCatalog({...original,sessions:[session('a','甲','同名','project-01'),session('b','乙','同名','project-02')]});
                    const titles=$$('.projectGroup summary').map(el=>el.textContent);
                    if(titles.length!==2||titles[0]===titles[1])return 'ambiguous project prefix';
                    const many=Array.from({length:24},(_,i)=>({...current,id:'long'+i}));
                    setCatalog({...original,sessions:many});
                    const list=$('.sessionPicker');
                    $('.projectGroup summary').focus();list.scrollTop=500;
                    const y=list.scrollTop;
                    setCatalog({...original,sessions:many.slice(0,-1)});
                    if(!y||Math.abs(list.scrollTop-y)>1||!document.activeElement.matches('summary'))
                       return 'refresh scrolled back to the focused project';
                    closeDialog();
                    item.links=['linked','offline'];
                    update();renderMon();$('#mon [data-act=pick]').click();
                    const groups=$$('.projectGroup');
                    if(groups.length!==3||!groups[0].open||groups[1].open||groups[2].open||
                       choices().length!==4||choices().some(id=>['linked','settled','offline'].includes(id)))
                       return 'eligible projects';
                    if($('summary',groups[1]).textContent===$('summary',groups[2]).textContent)return 'ambiguous environment';
                    $('summary',groups[1]).click();update();
                    if(!$$('.projectGroup')[1].open)return 'lost expanded project';
                    search('同名');
                    if($$('.projectGroup[open]').length!==2||choices().length!==2)return 'project search';
                    $('.projectGroup summary').click();update();
                    if($$('.projectGroup[open]').length!==1)return 'lost search collapse';
                    search('核对');
                    if($$('.projectGroup[open]').length!==2)return 'new query must reveal results';
                    rows[0].linkable=false;update();
                    if(choices().join()!=='remote'||$('#linkSearch').value!=='核对')return 'settled during search';
                    search('找不到');
                    if(!$('.picker .empty')||choices().length)return 'empty filter';
                    search('设计');
                    $('.sessionChoice').focus();$('.sessionChoice').click();
                    if(!item.links.includes('first')||choices().join()!=='second'||document.activeElement.dataset.val!=='second')
                       return 'bind completed session and focus next';
                    $('.sessionChoice').click();
                    if(choices().length||!item.links.includes('second')||document.activeElement!==$('#linkSearch'))
                       return 'bind again';
                    closeDialog();
                    $('.linklist [data-act=unlink][data-val=offline]').click();
                    if(item.links.includes('offline')||item.links.length!==3)return 'offline unlink';
                    return 'ok';
                } finally {
                    closeDialog();channel.postMessage=send;item.links=[];undoState=null;setCatalog(original);draw();
                }
            })()
            """);
        Check(pickerResult == "\"ok\"", "session picker " + pickerResult);
        Console.WriteLine("PASS linked session clicks, refresh, project search, multiple bindings and offline unlink");
        var chipLayout = await Js("""
            (()=>{
                const original=data, style=cal.style.cssText;
                const label='WeeklyReview 项目排期与结果分析';
                try {
                    data={...original,tasks:[],blocks:[]};
                    const item=fresh(label);
                    makeSlot(item,data.anchor,540,true);
                    makeSlot(item,data.anchor,600);
                    cal.style.height='680px';
                    for(const view of [7,3,30]){
                        data.view=view;
                        cal.style.width='480px';
                        renderCal();
                        const chip=cal.querySelector('.chip'), title=chip.querySelector('.eventTitle');
                        const css=getComputedStyle(title);
                        if(!chip.querySelector('.dot').offsetWidth || !title.clientWidth ||
                           title.scrollWidth<=title.clientWidth ||
                           chip.scrollWidth>chip.clientWidth || css.whiteSpace!=='nowrap' ||
                           css.textOverflow!=='ellipsis' || css.overflowX!=='hidden')
                            return 'overflow in view '+view+': '+chip.scrollWidth+'/'+chip.clientWidth;
                        if(view===7 && getComputedStyle(cal.querySelector('.event .eventTitle')).whiteSpace!=='normal')
                            return 'timed event no longer wraps';
                        cal.style.width='1800px';
                        if(title.scrollWidth>title.clientWidth || title.textContent!==label ||
                           !chip.ariaLabel.includes(label))return 'lost title in view '+view;
                    }
                    return 'ok';
                } finally {data=original;cal.style.cssText=style;renderCal()}
            })()
            """);
        Check(chipLayout == "\"ok\"", "calendar chip layout " + chipLayout);
        await Task.Delay(400);
        var saved = new TodoStore(Path.Combine(folder, "todos.sqlite3")).LoadCalendar(new());
        Check(saved.Blocks.Length == 2 && saved.Tasks[0].Description.Contains("https://example.org/"), "native persistence");
        Check(await Js("!!document.querySelector('.avatarStage canvas')") == "true", "dock animation");
        await Js("window.initialFrame=document.querySelector('.avatarStage canvas').toDataURL()");
        await Task.Delay(420);
        Check(await Js("initialFrame!==document.querySelector('.avatarStage canvas').toDataURL()") == "true", "still dock frame");
    }

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint window, nint region);
}
