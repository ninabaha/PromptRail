using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using A = System.Windows.Automation.AutomationElement;

class Transcript {
    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(IntPtr window, uint id, ref Guid guid,
        [MarshalAs(UnmanagedType.Interface)] out object result);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    public static bool IsChat(IntPtr window) {
        int pid;
        GetWindowThreadProcessId(window, out pid);
        if (pid == 0) return false;
        using (var process = Process.GetProcessById(pid)) {
            string name = process.ProcessName;
            return name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Codex", StringComparison.OrdinalIgnoreCase);
        }
    }

    public class Turn {
        public string Text, Time;
        public double Top;
    }
    public List<Turn> Turns = new List<Turn>();
    public System.Windows.Rect Bounds;
    public int Active;
    public A Panel;
    public double Position, Range;
    static object accessibility;
    static IntPtr lastWindow;

    static string ReadText(A node) {
        var builder = new StringBuilder();
        if (node.Cached.ControlType == ControlType.Text) return node.Cached.Name ?? "";
        foreach (A child in node.CachedChildren) {
            string part = ReadText(child);
            if (part.Length > 0) builder.Append(part).Append(" ");
            if (builder.Length > 350) break;
        }
        return builder.ToString().Trim();
    }

    void Visit(A node) {
        bool afterBubble = false;
        foreach (A child in node.CachedChildren) {
            string cls = child.Cached.ClassName ?? "";
            if (cls.Contains("bg-user-message") && !child.Cached.BoundingRectangle.IsEmpty) {
                var text = ReadText(child);
                Turns.Add(new Turn { Text = text.Length == 0 ? "附件" : text,
                    Top = child.Cached.BoundingRectangle.Top });
                afterBubble = true;
            } else {
                if (afterBubble && cls.Contains("text-tertiary"))
                    Turns[Turns.Count-1].Time = ReadText(child);
                afterBubble = false;
                if (!cls.Contains("footer-")) Visit(child);
            }
        }
    }

    public static Transcript Scan(IntPtr window) {
        if (window != lastWindow || accessibility == null) {
            Guid guid = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
            AccessibleObjectFromWindow(window, 0xfffffffc, ref guid, out accessibility);
            lastWindow = window;
        }
        var root = A.FromHandle(window);
        var request = new CacheRequest();
        request.Add(A.ClassNameProperty);
        A panel = null;
        using (request.Activate()) {
            foreach (A group in root.FindAll(TreeScope.Descendants,
                new PropertyCondition(A.IsScrollPatternAvailableProperty, true))) {
                if ((group.Cached.ClassName ?? "").Contains("thread-scroll-container")
                    && !group.Current.IsOffscreen) { panel = group; break; }
            }
        }
        if (panel == null) return null;
        request.TreeFilter = Automation.RawViewCondition;
        // Only the scroll panel needs a live UIA reference.
        request.AutomationElementMode = AutomationElementMode.None;
        request.TreeScope = TreeScope.Subtree;
        request.Add(A.BoundingRectangleProperty);
        request.Add(A.NameProperty);
        request.Add(A.ControlTypeProperty);
        var snapshot = panel.GetUpdatedCache(request);
        var result = new Transcript { Panel = panel, Bounds = snapshot.Cached.BoundingRectangle };
        result.Visit(snapshot);
        var info = result.Scroller.Current;
        if (info.VerticallyScrollable && info.VerticalViewSize > 0) {
            result.Range = result.Bounds.Height * (100 / info.VerticalViewSize - 1);
            result.Position = result.Range * info.VerticalScrollPercent / 100;
        }
        foreach (var turn in result.Turns) turn.Top += result.Position - result.Bounds.Top;
        result.Merge(null, false);
        return result;
    }

    public void Merge(Transcript previous, bool scanning) {
        if (previous != null && Turns.Count > 0 && Bounds.Width == previous.Bounds.Width &&
            Automation.Compare(Panel,previous.Panel)) {
            bool overlap = Turns.Exists(t => previous.Turns.Exists(p =>
                t.Text == p.Text && t.Time == p.Time && Math.Abs(t.Top-p.Top) < 100));
            if (scanning || overlap) {
                double start = Turns[0].Top, end = Turns[Turns.Count-1].Top;
                foreach (var old in previous.Turns) {
                    if ((old.Top < start-40 || old.Top > end+40) &&
                        !Turns.Exists(t => t.Text == old.Text && t.Time == old.Time && Math.Abs(t.Top-old.Top)<100))
                        Turns.Add(old);
                }
                Turns.Sort((a,b) => a.Top.CompareTo(b.Top));
            }
        }
        Active = 0;
        for (int i=0; i<Turns.Count; i++)
            if (Turns[i].Top <= Position + 55) Active = i;
    }

    public static Transcript Collect(IntPtr handle, bool test) {
        var current = Scan(handle);
        if (current == null || current.Range <= 0) return current;
        var scroll = current.Scroller;
        double original = scroll.Current.VerticalScrollPercent;
        var panel = current.Panel;
        try {
            for (double y = 0; y < current.Range; y += current.Bounds.Height * 1.2) {
                if (!test && GetForegroundWindow() != handle) break;
                if (current.Bounds.Height < 150 || !Automation.Compare(panel,current.Panel)) break;
                scroll.SetScrollPercent(-1,100*y/current.Range);
                Thread.Sleep(260);
                var visible = Scan(handle);
                if (visible == null || !Automation.Compare(panel, visible.Panel)) break;
                if (visible.Turns.Count == 0) continue;
                visible.Merge(current,true);
                current = visible;
            }
        } finally { scroll.SetScrollPercent(-1,original); }
        return current;
    }

    public ScrollPattern Scroller {
        get { return (ScrollPattern)Panel.GetCurrentPattern(ScrollPattern.Pattern); }
    }
    public void Jump(int index) {
        if (Range <= 0) return;
        double target = 100 * (Turns[index].Top - 32) / Range;
        Scroller.SetScrollPercent(-1, Math.Min(100, Math.Max(0, target)));
    }
}

class FloatingWindow : Form {
    public FloatingWindow() {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(43,46,55);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; }
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }
        base.WndProc(ref m);
    }
    protected override void OnResize(EventArgs e) {
        base.OnResize(e);
        if (Width < 16 || Height < 16) return;
        using (var shape = new GraphicsPath()) {
            shape.AddArc(0,0,16,16,180,90);
            shape.AddArc(Width-16,0,16,16,270,90);
            shape.AddArc(Width-16,Height-16,16,16,0,90);
            shape.AddArc(0,Height-16,16,16,90,90);
            shape.CloseFigure();
            Region = new Region(shape);
        }
    }
}

class Rail : FloatingWindow {
    readonly FloatingWindow preview = new FloatingWindow();
    readonly Label body = new Label(), caption = new Label();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    Transcript page;
    IntPtr window;
    int first, count, hover = -1;
    const int pitch = 21;
    delegate void WinEvent(IntPtr hook, uint kind, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEvent callback,
                                        uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr handle, uint flag);
    readonly WinEvent onEvent;
    readonly IntPtr foregroundHook;
    IntPtr contentHook;
    readonly Stopwatch clock = Stopwatch.StartNew();
    long due, firstChange = -1;
    long lastRead;
    bool checkPosition, contentChanged;
    int refreshes;
    bool inChat;
    bool scanning;

    void Schedule(int delay) {
        long target = clock.ElapsedMilliseconds + delay;
        timer.Stop();
        due = target;
        timer.Interval = Math.Max(1,delay);
        timer.Start();
    }

    void OnEvent(IntPtr hook, uint kind, IntPtr hwnd, int obj, int child, uint thread, uint time) {
        if (kind == 3) { // EVENT_SYSTEM_FOREGROUND
            if (hwnd != window) { contentChanged = true; Schedule(35); }
            return;
        }
        if (scanning || !inChat || hwnd == IntPtr.Zero || obj == -8) return;
        // Reorder, focus, location, name and value changes in the active app only.
        if (kind != 0x8004 && kind != 0x8005 && kind != 0x800B &&
            kind != 0x800C && kind != 0x800E) return;
        if (hwnd != window && GetAncestor(hwnd,2) != window) return;
        // Chromium also reports animation and elapsed-time label changes.
        // Probe scroll metrics before requesting a new accessibility tree.
        if (kind == 0x8004 || kind == 0x8005) contentChanged = true;
        else checkPosition = true;
        long now = clock.ElapsedMilliseconds;
        if (due <= now + 60) return;
        if (firstChange < 0) firstChange = now;
        // Wait for scrolling to settle. Bound refresh frequency during streaming.
        long next = Math.Min(firstChange + 2400, now + 330);
        if (Math.Abs(next-due) > 80) Schedule((int)(next-now));
    }

    public Rail() {
        body.SetBounds(16,14,348,84);
        body.Font = new Font("Microsoft YaHei UI", 11);
        body.AutoEllipsis = true;
        body.UseMnemonic = false;
        body.ForeColor = Color.WhiteSmoke;
        caption.SetBounds(16,104,348,25);
        caption.Font = new Font("Microsoft YaHei UI", 9);
        caption.ForeColor = Color.LightSteelBlue;
        preview.Size = new Size(380,138);
        preview.Controls.AddRange(new Control[] { body, caption });
        var menu = new ContextMenuStrip();
        menu.Items.Add("扫描整段对话（自动滚动）", null, async delegate {
            if (scanning || page == null) return;
            scanning = true;
            preview.Hide();
            var target = window;
            try {
                await System.Threading.Tasks.Task.Delay(220);
                page = await System.Threading.Tasks.Task.Run(() => Transcript.Collect(target,false));
            } catch (Exception) { ClearRail(); }
            finally { scanning = false; Schedule(150); }
        });
        menu.Items.Add("重新读取当前区域", null, delegate { ClearRail(); Schedule(100); });
        menu.Closed += delegate { Schedule(150); };
        menu.Items.Add("退出提问导航", null, delegate { Application.Exit(); });
        ContextMenuStrip = menu;
        tray.Icon = SystemIcons.Information;
        tray.Text = "提问导航 · 前台打开 ChatGPT 对话后显示";
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        MouseLeave += delegate { hover = -1; preview.Hide(); Invalidate(); };
        onEvent = OnEvent;
        foregroundHook = SetWinEventHook(3,3,IntPtr.Zero,onEvent,0,0,2);
        timer.Tick += delegate {
            timer.Stop();
            firstChange = -1;
            UpdateRail();
        };
        Schedule(50);
        Application.ApplicationExit += delegate {
            timer.Dispose();
            if (contentHook != IntPtr.Zero) UnhookWinEvent(contentHook);
            if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
            tray.Dispose();
            preview.Dispose();
        };
    }

    void ClearRail() {
        preview.Hide(); Hide(); page = null; hover = -1;
    }

    bool SameViewport() {
        if (page == null || !Visible || clock.ElapsedMilliseconds - lastRead >= 30000) return false;
        if (page.Panel.Current.BoundingRectangle != page.Bounds) return false;
        var info = page.Scroller.Current;
        if (!info.VerticallyScrollable) return page.Range == 0;
        if (info.VerticalViewSize <= 0) return false;
        double range = page.Bounds.Height * (100 / info.VerticalViewSize - 1);
        return Math.Abs(range - page.Range) < 1 &&
            Math.Abs(range * info.VerticalScrollPercent / 100 - page.Position) < 1;
    }

    void UpdateRail() {
        if (scanning || ContextMenuStrip.Visible) return;
        try {
            IntPtr handle = Transcript.GetForegroundWindow();
            if (handle != window) {
                ClearRail();
                if (contentHook != IntPtr.Zero) UnhookWinEvent(contentHook);
                contentHook = IntPtr.Zero;
                window = handle;
                inChat = Transcript.IsChat(window);
                if (inChat) {
                    uint pid;
                    GetWindowThreadProcessId(window,out pid);
                    if (pid != 0) contentHook = SetWinEventHook(0x8004,0x800E,IntPtr.Zero,onEvent,pid,0,2);
                }
            }
            if (foregroundHook == IntPtr.Zero) Schedule(1500);
            if (!inChat) return;
            // Slow recovery for dropped events or a replaced Chromium renderer.
            bool probe = checkPosition && !contentChanged && window == handle;
            checkPosition = contentChanged = false;
            Schedule(contentHook == IntPtr.Zero || foregroundHook == IntPtr.Zero ? 1500 : 30000);
            if (probe && SameViewport()) {
                Schedule((int)Math.Max(1,30000-(clock.ElapsedMilliseconds-lastRead)));
                return;
            }
            lastRead = clock.ElapsedMilliseconds;
            Text = "PromptRail " + (++refreshes);
            var latest = Transcript.Scan(window);
            if (latest == null && page == null && refreshes == 1) Schedule(850);
            if (latest == null || latest.Bounds.Height < 170 ||
                Transcript.GetForegroundWindow() != window) { ClearRail(); return; }
            if (latest.Turns.Count == 0) {
                if (page == null || !Automation.Compare(page.Panel,latest.Panel) || Math.Abs(page.Range-latest.Range)>100) {
                    ClearRail(); return;
                }
                latest.Turns.AddRange(page.Turns);
            }
            latest.Merge(page,false);
            var area = latest.Bounds;
            bool changed = page == null || page.Turns.Count != latest.Turns.Count ||
                page.Turns[0].Text != latest.Turns[0].Text;
            count = Math.Min(latest.Turns.Count, (int)(area.Height - 130)/pitch);
            if (changed || (hover < 0 && page.Active != latest.Active))
                first = Math.Max(0, Math.Min(latest.Active-count/2, latest.Turns.Count-count));
            first = Math.Min(first, latest.Turns.Count-count);
            page = latest;
            int height = pitch*count+12;
            SetBounds((int)area.Right-45, (int)(area.Top+(area.Height-height)/2), 26, height);
            if (!Visible) Show();
            ShowPreview(PointToClient(Cursor.Position));
            Invalidate();
        } catch (Exception) { ClearRail(); Schedule(3000); }
    }

    void ShowPreview(Point pt) {
        if (page == null || !ClientRectangle.Contains(pt)) { preview.Hide(); hover=-1; return; }
        hover = first + Math.Min(count-1, Math.Max(0,(pt.Y-6)/pitch));
        var turn = page.Turns[hover];
        body.Text = turn.Text;
        caption.Text = (hover+1)+" / "+page.Turns.Count+"     "+turn.Time+"     ·   右键扫描整段对话";
        var screen = Screen.FromControl(this).WorkingArea;
        preview.Location = new Point(Math.Max(screen.Left,Left-preview.Width-10),
            Math.Max(screen.Top, Math.Min(screen.Bottom-preview.Height,Top+pt.Y-68)));
        if (!preview.Visible) preview.Show();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e) { ShowPreview(e.Location); }
    protected override void OnMouseWheel(MouseEventArgs e) {
        if (page == null) return;
        first = Math.Max(0, Math.Min(page.Turns.Count-count, first-Math.Sign(e.Delta)*3));
        ShowPreview(e.Location);
    }
    protected override void OnMouseDown(MouseEventArgs e) {
        if (scanning) return;
        if (e.Button != MouseButtons.Left || page == null) return;
        ShowPreview(e.Location);
        if (hover < 0) return;
        try {
            var fresh = Transcript.Scan(window);
            if (fresh != null) {
                if (fresh.Turns.Count == 0 && Automation.Compare(page.Panel,fresh.Panel) &&
                    Math.Abs(page.Range-fresh.Range)<100) fresh.Turns.AddRange(page.Turns);
                fresh.Merge(page,false);
            }
            if (fresh != null && Transcript.GetForegroundWindow() == window &&
                fresh.Turns.Count == page.Turns.Count && fresh.Turns[hover].Text == page.Turns[hover].Text)
                fresh.Jump(hover);
        } catch (Exception) { ClearRail(); }
        Schedule(350);
    }
    protected override void OnPaint(PaintEventArgs e) {
        if (page == null) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i=0; i<count; i++) {
            int n = first+i;
            int radius = n == hover || n == page.Active ? 6 : 4;
            Brush color = n == hover ? Brushes.White : n == page.Active ? Brushes.LightSkyBlue : Brushes.SlateGray;
            e.Graphics.FillEllipse(color,13-radius,16+i*pitch-radius,2*radius,2*radius);
        }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [STAThread]
    static void Main(string[] args) {
        SetProcessDpiAwarenessContext((IntPtr)(-4));
        Application.EnableVisualStyles();
        if (args.Length > 0 && args[0] == "--test") {
            var handle = Transcript.GetForegroundWindow();
            if (args.Length == 2) handle = new IntPtr(int.Parse(args[1]));
            if (!Transcript.IsChat(handle)) { Console.WriteLine("No active chat"); return; }
            Transcript.Scan(handle);
            Thread.Sleep(850);
            var page = Transcript.Collect(handle,true);
            Thread.Sleep(400);
            if (page == null) { Console.WriteLine("No scroll area"); return; }
            Console.WriteLine("Turns: "+page.Turns.Count);
            foreach(var turn in page.Turns) Console.WriteLine("Length={0} time={1}",turn.Text.Length,turn.Time);
            double original = page.Scroller.Current.VerticalScrollPercent;
            try {
                page.Jump(0);
                Thread.Sleep(600);
                var updated = Transcript.Scan(handle);
                Console.WriteLine("Scroll: {0} -> {1}",original,updated.Scroller.Current.VerticalScrollPercent);
                foreach(var t in updated.Turns) Console.WriteLine("Length={0} Offset={1}",t.Text.Length,t.Top-updated.Position);
            } finally { if (original >= 0) page.Scroller.SetScrollPercent(-1,original); }
            return;
        }
        bool created;
        using(var mutex = new Mutex(true, "Local\\PromptRail_local_01", out created)) {
            if (!created) return;
            using(var rail = new Rail()) Application.Run();
        }
    }
}
