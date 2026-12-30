using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

class Test {
    const int QS_ALLINPUT = 0x04FF;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_LAYERED = 0x00080000;
    const int WM_NCHITTEST = 0x0084;
    const int HTTRANSPARENT = -1;
    const int HTCLIENT = 1;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    sealed class BackdropForm : Form {
        protected override bool ShowWithoutActivation { get { return true; } }
    }

    static Form f;
    static Type t = Assembly.LoadFrom("FileBank.exe").GetType("Shelf");
    static BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

    static object Run(string name, params object[] args) { return t.GetMethod(name, flags).Invoke(f, args); }
    static object Get(string name) { return t.GetField(name, flags).GetValue(f); }
    static void Set(string name, object value) { t.GetField(name, flags).SetValue(f, value); }
    static int Prop(string name) { return (int)t.GetProperty(name, flags).GetValue(f, null); }

    static bool AnimEnabled() {
        object anim = Get("animation");
        return (bool)anim.GetType().GetProperty("Enabled", BindingFlags.Instance | BindingFlags.Public).GetValue(anim, null);
    }

    static Rectangle LiveBounds() {
        RECT r;
        if (!f.IsHandleCreated || !GetWindowRect(f.Handle, out r))
            return f.Bounds;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static void Check(bool success, string msg) {
        if (!success) throw new Exception(msg);
        Console.WriteLine(msg + " OK");
    }

    static IntPtr MakeLParam(int x, int y) {
        return (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
    }

    static int HitTestHwnd(IntPtr hwnd, Point screenPt) {
        return SendMessage(hwnd, WM_NCHITTEST, IntPtr.Zero, MakeLParam(screenPt.X, screenPt.Y)).ToInt32();
    }

    static IntPtr WindowAtScreen(Point screenPt) {
        return WindowFromPoint(new POINT { X = screenPt.X, Y = screenPt.Y });
    }

    static void CheckBlocksInput(Rectangle lb, Point clientPt, string label) {
        Point screenPt = new Point(lb.X + clientPt.X, lb.Y + clientPt.Y);
        IntPtr wfp = WindowAtScreen(screenPt);
        int ht = HitTestHwnd(f.Handle, screenPt);
        Check((bool)Run("ContainsShelfPoint", clientPt) && wfp == f.Handle && ht == HTCLIENT, label);
    }

    static void CheckPassesThrough(Rectangle lb, Point clientPt, IntPtr behindHandle, string label) {
        Point screenPt = new Point(lb.X + clientPt.X, lb.Y + clientPt.Y);
        IntPtr wfp = WindowAtScreen(screenPt);
        int shelfHt = HitTestHwnd(f.Handle, screenPt);
        Check(!(bool)Run("ContainsShelfPoint", clientPt) && shelfHt == HTTRANSPARENT && wfp == behindHandle && HitTestHwnd(wfp, screenPt) == HTCLIENT, label);
    }

    static void Pump(int ms) {
        var watch = Stopwatch.StartNew();
        while (true) {
            Application.DoEvents();
            long remaining = ms - watch.ElapsedMilliseconds;
            if (remaining <= 0) break;
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)remaining, QS_ALLINPUT);
        }
    }

    static void PumpUntil(Func<bool> condition, int maxMs) {
        var watch = Stopwatch.StartNew();
        while (!condition()) {
            Application.DoEvents();
            if (condition()) break;
            long remaining = maxMs - watch.ElapsedMilliseconds;
            if (remaining <= 0) break;
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)Math.Min(remaining, 20), QS_ALLINPUT);
        }
    }

    static void Snap(string name) {
        Rectangle lb = LiveBounds();
        using (var bmp = new Bitmap(Math.Max(1, lb.Width), Math.Max(1, lb.Height), PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.Transparent);
                var rail = Get("railPath") as GraphicsPath;
                if (rail != null) g.SetClip(rail);
                Run("DrawShelf", g);
            }
            bmp.Save("work\\" + name + ".png");
        }
    }

    static void Open(string path) {
        f = (Form)Activator.CreateInstance(t, flags, null, new object[] { path }, null);
        f.Show();
        Application.DoEvents();
    }

    [STAThread] static void Main() {
        Application.EnableVisualStyles();
        string root = Path.GetFullPath(@"work\ui" + Guid.NewGuid().ToString("N"));
        Open(root);
        Rectangle a = Screen.PrimaryScreen.WorkingArea;
        Rectangle lb = LiveBounds();
        Console.WriteLine(lb);
        Check(f.IsHandleCreated && (GetWindowLong(f.Handle, GWL_EXSTYLE) & WS_EX_LAYERED) != 0, "Layered HWND");
        Check(f.Region == null, "No Win32 Region");
        Check(lb == (Rectangle)Get("lastRailRect"), "Live HWND matches lastRailRect");
        Check(lb.Width == 18 && lb.Height == 160 && lb.Right == a.Right, "Right rail 18x160");

        // Gentle-start expansion + continuous reversible close
        Run("Expand", true);
        Pump(45);
        double earlyOpen = (double)Get("openness");
        Check(AnimEnabled() && earlyOpen > 0.0 && earlyOpen < 0.25, "Gentle initial acceleration (" + earlyOpen.ToString("F3") + ")");
        Pump(100);
        lb = LiveBounds();
        double midOpen = (double)Get("openness");
        Check(lb.Width > 18 && lb.Width < 30 && lb.Right == a.Right, "Empty hover transition (" + lb.Width + ")");

        Run("Expand", false);
        double revStart = (double)Get("openness");
        Check(Math.Abs(revStart - midOpen) < 0.05, "Continuous reverse close start (" + revStart.ToString("F3") + ")");
        Pump(40);
        double revMid = (double)Get("openness");
        Check(revMid > 0.0 && revMid < revStart, "Continuous reverse close mid (" + revMid.ToString("F3") + ")");
        PumpUntil(() => !AnimEnabled(), 400);
        lb = LiveBounds();
        Check(!AnimEnabled() && (double)Get("openness") == 0.0 && lb.Width == 18 && lb.Height == 160, "Reversible close complete");

        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        lb = LiveBounds();
        Check(!AnimEnabled() && lb.Width >= 26 && lb.Width <= 40 && lb.Right == a.Right, "Slight empty expansion (" + lb.Width + ")");
        Snap("empty");

        Run("Expand", false);
        PumpUntil(() => !AnimEnabled(), 400);
        lb = LiveBounds();
        Check(lb.Width == 18 && lb.Height == 160, "Collapse");

        // Folder drop & expansion
        string folder = Directory.CreateDirectory(Path.Combine(root, "Trip photos")).FullName;
        var folderDrop = new DragEventArgs(new DataObject(DataFormats.FileDrop, new[] { folder }), 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        Run("OnDragEnter", folderDrop);
        Pump(140);
        lb = LiveBounds();
        Check(lb.Width > 18, "Folder drag transition (" + lb.Width + ")");
        Pump(420);
        lb = LiveBounds();
        Check(lb.Width > 18 && (bool)Get("dropping"), "Stays open during drag");
        Run("OnDragDrop", folderDrop);
        PumpUntil(() => ((FileSystemInfo[])Get("files")).Length > 0, 2000);
        PumpUntil(() => !AnimEnabled(), 500);
        lb = LiveBounds();
        Check(((FileSystemInfo[])Get("files")).Length == 1 && ((FileSystemInfo[])Get("files"))[0] is DirectoryInfo, "Folder drop");
        Check(lb.Width > 45 && Prop("CardCount") == 1, "Folder expanded (" + lb.Width + ")");
        Snap("folder");

        // 16-item import & wheel scroll
        string[] names = new string[15];
        for (int i = 0; i < names.Length; i++) {
            names[i] = Path.Combine(root, "Research notes " + i + ".txt");
            File.WriteAllText(names[i], "Contents " + i);
        }
        var data = new DataObject(DataFormats.FileDrop, names);
        var drop = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        Run("OnDragEnter", drop); Check(drop.Effect == DragDropEffects.Copy, "Drop copy");
        Run("OnDragDrop", drop);
        PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 16, 3000);
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Check(((FileSystemInfo[])Get("files")).Length == 16 && Prop("CardCount") == 3, "Import 16 items");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, -120));
        Check((int)Get("first") == 1, "Wheel scroll down 1");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, -120));
        Check((int)Get("first") == 2, "Wheel scroll down 2");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, 120));
        Check((int)Get("first") == 1, "Wheel scroll up 1");
        Snap("full");

        // Drag open background: smooth ~210ms shrink, retain grab offset, rapid release, retain file export
        lb = LiveBounds();
        int fullWidth = lb.Width;
        Point bgGrab = new Point(4, 14);
        Check((int)Run("Hit", bgGrab) == -1, "Background grab misses cards");
        Point screenGrab = new Point(lb.X + bgGrab.X, lb.Y + bgGrab.Y);
        double frac0 = (double)Get("fraction");
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, bgGrab.X, bgGrab.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, screenGrab.X - lb.X, screenGrab.Y + 14 - lb.Y, 0));
        lb = LiveBounds();
        double openAfterDragStart = (double)Get("openness");
        double deltaPx1 = ((double)Get("fraction") - frac0) * a.Height;
        Check(AnimEnabled() && openAfterDragStart > 0.70 && lb.Width > 100, "Drag open background starts smooth shrink (" + openAfterDragStart.ToString("F2") + ")");
        Check(Math.Abs(deltaPx1 - 14.0) <= 3.0, "Retain grab offset on first motion (" + deltaPx1.ToString("F1") + "px)");

        Pump(85);
        lb = LiveBounds();
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, screenGrab.X - lb.X, screenGrab.Y + 30 - lb.Y, 0));
        lb = LiveBounds();
        double openMidShrink = (double)Get("openness");
        double deltaPx2 = ((double)Get("fraction") - frac0) * a.Height;
        Check(openMidShrink > 0.10 && openMidShrink < 0.90 && lb.Width > 18 && lb.Width < fullWidth, "True shrink during drag (" + openMidShrink.ToString("F2") + ", w=" + lb.Width + ")");
        Check(Math.Abs(deltaPx2 - 30.0) <= 3.5, "Follows mouse preserving grab offset (" + deltaPx2.ToString("F1") + "px)");

        // Rapid release mid-shrink finishes shrink smoothly (and hover does not reopen mid-shrink)
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, screenGrab.X - lb.X, screenGrab.Y + 30 - lb.Y, 0));
        Run("OnMouseEnter", EventArgs.Empty);
        Check(AnimEnabled() && (double)Get("openness") > 0.05 && !(bool)Get("expanded"), "Rapid release keeps shrinking without hover reopen");
        PumpUntil(() => !AnimEnabled(), 400);
        lb = LiveBounds();
        Check(!AnimEnabled() && (double)Get("openness") == 0.0 && lb.Width == 18 && lb.Height == 160, "Rapid release completes shrink");

        // Rapid release immediately after grip drag start
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        lb = LiveBounds();
        Point gripGrab = new Point(lb.Width - 6, 22);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, gripGrab.X, gripGrab.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, gripGrab.X, gripGrab.Y + 12, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, gripGrab.X, gripGrab.Y + 12, 0));
        Check(AnimEnabled() && (double)Get("openness") > 0.70, "Immediate grip rapid release continues shrink");
        PumpUntil(() => !AnimEnabled(), 400);
        lb = LiveBounds();
        Check(!AnimEnabled() && (double)Get("openness") == 0.0 && lb.Width == 18, "Grip rapid release completes shrink");

        // File export mode retained (Hit & Mode.File without relying on physical mouse button state)
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Rectangle card0 = (Rectangle)Run("CardRect", 0);
        Point cardCenter = new Point(card0.X + card0.Width / 2, card0.Y + card0.Height / 2);
        Check((int)Run("Hit", cardCenter) >= 0, "Card hit retained");
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, cardCenter.X, cardCenter.Y, 0));
        Check(Get("mode").ToString() == "File", "Card press enters File export mode");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, cardCenter.X, cardCenter.Y, 0));

        Run("Expand", false);
        PumpUntil(() => !AnimEnabled(), 400);

        // Input blocking / pass-through & shorter hover-leave dismissal over an ordinary WinForms window behind Shelf
        bool dockRight = Cursor.Position.X < a.Left + a.Width / 2;
        Point dockPt = dockRight
            ? new Point(a.Right - 1, a.Top + a.Height / 2)
            : new Point(a.Left, a.Top + a.Height / 2);
        Run("MoveTo", dockPt);
        using (var behind = new BackdropForm()) {
            const int behindW = 240;
            behind.FormBorderStyle = FormBorderStyle.None;
            behind.ShowInTaskbar = false;
            behind.StartPosition = FormStartPosition.Manual;
            behind.Bounds = dockRight
                ? new Rectangle(a.Right - behindW, a.Top, behindW, a.Height)
                : new Rectangle(a.Left, a.Top, behindW, a.Height);
            behind.TopMost = true;
            behind.Show();
            SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            SetWindowPos(behind.Handle, f.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Application.DoEvents();

            lb = LiveBounds();
            Check(!lb.Contains(Cursor.Position), "Cursor outside collapsed shelf without moving mouse");
            CheckBlocksInput(lb, new Point(lb.Width / 2, lb.Height / 2), "Collapsed rail center blocks input");
            CheckPassesThrough(lb, new Point(dockRight ? 1 : lb.Width - 2, 1), behind.Handle, "Collapsed rail rounded corner passes through");
            Point outsideCollapsed = new Point(dockRight ? lb.Left - 24 : lb.Right + 24, lb.Top + lb.Height / 2);
            Check(WindowAtScreen(outsideCollapsed) == behind.Handle && HitTestHwnd(behind.Handle, outsideCollapsed) == HTCLIENT, "Backdrop receives input beside collapsed rail");

            // Corner-wrapped rail cutout passes input through to backdrop
            Run("MoveTo", new Point(dockRight ? a.Right - 1 : a.Left, a.Bottom - 1));
            lb = LiveBounds();
            CheckPassesThrough(lb, new Point(dockRight ? 4 : lb.Width - 5, 4), behind.Handle, "Collapsed corner cutout passes through");
            CheckBlocksInput(lb, new Point(dockRight ? lb.Width - 5 : 4, lb.Height - 5), "Collapsed corner rail blocks input");

            // Programmatic Expand stays open when cursor never entered
            Run("MoveTo", dockPt);
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Pump(100);
            lb = LiveBounds();
            Check((bool)Get("expanded") && !AnimEnabled() && (double)Get("openness") == 1.0, "Programmatic Expand stays open without mouse enter");
            Check(!lb.Contains(Cursor.Position), "Cursor outside expanded shelf without moving mouse");

            Rectangle expBody = (Rectangle)Get("body");
            Rectangle expRail = (Rectangle)Get("dragStrip");
            CheckBlocksInput(lb, new Point(expBody.X + expBody.Width / 2, expBody.Y + expBody.Height / 2), "Expanded body center blocks input");
            CheckBlocksInput(lb, new Point(expRail.X + expRail.Width / 2, expRail.Y + expRail.Height / 2), "Expanded rail blocks input");

            int visibleCards = Prop("CardCount");
            for (int slot = 0; slot < visibleCards; slot++) {
                Rectangle cr = (Rectangle)Run("CardRect", slot);
                CheckBlocksInput(lb, new Point(cr.X + cr.Width / 2, cr.Y + 50), "Expanded icon " + slot + " blocks input");
            }

            int outerBodyX = dockRight ? expBody.Left + 1 : expBody.Right - 2;
            int innerBodyX = dockRight ? expBody.Left + 12 : expBody.Right - 13;
            int flushBodyX = dockRight ? lb.Width - 2 : 1;
            CheckPassesThrough(lb, new Point(outerBodyX, expBody.Top + 1), behind.Handle, "Expanded top outer body corner passes through");
            CheckPassesThrough(lb, new Point(outerBodyX, expBody.Bottom - 2), behind.Handle, "Expanded bottom outer body corner passes through");
            CheckBlocksInput(lb, new Point(innerBodyX, expBody.Top + 12), "Expanded top inner body corner blocks input");
            CheckBlocksInput(lb, new Point(innerBodyX, expBody.Bottom - 13), "Expanded bottom inner body corner blocks input");
            CheckBlocksInput(lb, new Point(flushBodyX, 1), "Expanded top flush edge corner blocks input");
            CheckBlocksInput(lb, new Point(flushBodyX, lb.Height - 2), "Expanded bottom flush edge corner blocks input");

            // Shorter hover-leave dismissal via actual OnMouseLeave with cursor outside
            Point blockedBodyScreen = new Point(lb.X + expBody.X + expBody.Width / 2, lb.Y + expBody.Y + expBody.Height / 2);
            Run("OnMouseEnter", EventArgs.Empty);
            Run("OnMouseLeave", EventArgs.Empty);
            var dismissWatch = Stopwatch.StartNew();
            Pump(20);
            Check((bool)Get("expanded") && (double)Get("openness") == 1.0, "Hover leave keeps shelf open during brief delay");
            PumpUntil(() => !(bool)Get("expanded"), 220);
            long delayMs = dismissWatch.ElapsedMilliseconds;
            Check(!(bool)Get("expanded") && delayMs <= 220, "Shorter hover dismissal triggers (" + delayMs + "ms)");
            PumpUntil(() => !AnimEnabled(), 260);
            long totalDismissMs = dismissWatch.ElapsedMilliseconds;
            lb = LiveBounds();
            Check(!AnimEnabled() && (double)Get("openness") == 0.0 && lb.Width == 18 && lb.Height == 160, "Faster collapse completes (" + totalDismissMs + "ms)");
            Check(totalDismissMs >= 160 && totalDismissMs <= 420, "Total hover dismissal within shorter target (" + totalDismissMs + "ms)");
            Check(WindowAtScreen(blockedBodyScreen) == behind.Handle && HitTestHwnd(behind.Handle, blockedBodyScreen) == HTCLIENT, "Dismissed shelf unblocks backdrop");
        }

        // Edges & Corners (no Region, ContainsShelfPoint instead)
        Point[] edges = {
            new Point(a.Left, a.Top + a.Height / 2),
            new Point(a.Left + a.Width / 2, a.Top),
            new Point(a.Left + a.Width / 2, a.Bottom - 1),
            new Point(a.Right - 1, a.Top + a.Height / 2)
        };
        for (int idx = 0; idx < edges.Length; idx++) {
            Point pt = edges[idx];
            bool vert = idx == 0 || idx == 3;
            Run("MoveTo", pt);
            lb = LiveBounds();
            Check(lb.Contains(pt) && lb.Width == (vert ? 18 : 160) && lb.Height == (vert ? 160 : 18), "Dock edge " + pt);
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            lb = LiveBounds();
            Check(lb.Contains(pt) && a.Contains(lb) && lb == (Rectangle)Get("lastRailRect"), "Expanded fits " + pt);
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
        }

        Point[] corners = {
            new Point(a.Left, a.Top),
            new Point(a.Right - 1, a.Top),
            new Point(a.Left, a.Bottom - 1),
            new Point(a.Right - 1, a.Bottom - 1)
        };
        Point[] inCorner = {
            new Point(4, 4),
            new Point(-5, 4),
            new Point(4, -5),
            new Point(-5, -5)
        };
        Point[] outCorner = {
            new Point(-5, -5),
            new Point(4, -5),
            new Point(-5, 4),
            new Point(4, 4)
        };
        for (int idx = 0; idx < corners.Length; idx++) {
            Point pt = corners[idx];
            Run("MoveTo", pt);
            lb = LiveBounds();
            Check(f.Region == null && lb.Contains(pt) && lb.Width >= 65 && lb.Width <= 100 && lb.Height >= 65 && lb.Height <= 100, "Half-wrapped corner " + lb.Size + " at " + pt);
            Point inside = new Point(inCorner[idx].X < 0 ? lb.Width + inCorner[idx].X : inCorner[idx].X, inCorner[idx].Y < 0 ? lb.Height + inCorner[idx].Y : inCorner[idx].Y);
            Point outside = new Point(outCorner[idx].X < 0 ? lb.Width + outCorner[idx].X : outCorner[idx].X, outCorner[idx].Y < 0 ? lb.Height + outCorner[idx].Y : outCorner[idx].Y);
            Check((bool)Run("ContainsShelfPoint", inside) && !(bool)Run("ContainsShelfPoint", outside), "Corner shape ContainsShelfPoint " + pt);
            if (idx == 3) Snap("corner");
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            lb = LiveBounds();
            Check(lb.Contains(pt) && a.Contains(lb), "Corner expanded fits " + pt);
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
        }

        // Measure actual frame timings via live HWND over several expand/collapse cycles
        Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
        var cycleTimestamps = new List<long>();
        var intervalsMs = new List<double>();
        Action frameHook = delegate { cycleTimestamps.Add(Stopwatch.GetTimestamp()); };
        Set("onAnimationFrame", frameHook);

        const int Cycles = 4;
        for (int c = 0; c < Cycles; c++) {
            cycleTimestamps.Clear();
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 600);
            for (int k = 1; k < cycleTimestamps.Count; k++)
                intervalsMs.Add((cycleTimestamps[k] - cycleTimestamps[k - 1]) * 1000.0 / Stopwatch.Frequency);

            cycleTimestamps.Clear();
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 500);
            for (int k = 1; k < cycleTimestamps.Count; k++)
                intervalsMs.Add((cycleTimestamps[k] - cycleTimestamps[k - 1]) * 1000.0 / Stopwatch.Frequency);
        }

        // Verify no idle polling once animation finishes
        cycleTimestamps.Clear();
        Pump(120);
        int idleFrames = cycleTimestamps.Count;
        Set("onAnimationFrame", null);

        intervalsMs.Sort();
        double sumMs = 0.0;
        for (int k = 0; k < intervalsMs.Count; k++) sumMs += intervalsMs[k];
        double meanMs = intervalsMs.Count > 0 ? sumMs / intervalsMs.Count : 0.0;
        double medianMs = intervalsMs.Count > 0 ? intervalsMs[intervalsMs.Count / 2] : 0.0;
        double minMs = intervalsMs.Count > 0 ? intervalsMs[0] : 0.0;
        double p95Ms = intervalsMs.Count > 0 ? intervalsMs[(int)Math.Min(intervalsMs.Count - 1, Math.Floor(intervalsMs.Count * 0.95))] : 0.0;
        double maxMs = intervalsMs.Count > 0 ? intervalsMs[intervalsMs.Count - 1] : 0.0;
        Console.WriteLine(string.Format("Frame timings ({0} cycles, {1} intervals): mean={2:F2}ms median={3:F2}ms min={4:F2}ms p95={5:F2}ms max={6:F2}ms idle={7}",
            Cycles, intervalsMs.Count, meanMs, medianMs, minMs, p95Ms, maxMs, idleFrames));

        Check(intervalsMs.Count >= 80, "Live HWND frame count across cycles (" + intervalsMs.Count + ")");
        Check(meanMs >= 14.0 && meanMs <= 19.0, "Live HWND 60Hz mean frame interval (" + meanMs.ToString("F2") + "ms)");
        Check(medianMs >= 14.0 && medianMs <= 19.0, "Live HWND 60Hz median frame interval (" + medianMs.ToString("F2") + "ms)");
        Check(p95Ms < 20.0, "Live HWND 60Hz p95 frame interval (" + p95Ms.ToString("F2") + "ms)");
        Check(idleFrames == 0, "No idle polling after animation");

        f.Close();
        Open(root);
        Check(((FileSystemInfo[])Get("files")).Length == 16, "Restart");

        // Drag export confirmation & transferring gray state regression test
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        FileSystemInfo[] beforeFiles = (FileSystemInfo[])Get("files");
        int beforeCount = beforeFiles.Length;
        FileSystemInfo item = beforeFiles[0];
        Snap("export-before");

        Set("activeDragPath", item.FullName);
        Run("PresentFrame");
        Check((bool)Run("IsTransferring", item), "Active drag item marked transferring");
        Snap("export-while-gray");

        Set("activeDragPath", null);
        Run("PresentFrame");
        Check(!(bool)Run("IsTransferring", item), "Reset active drag clears transferring");

        object unconfirmedOutcome = Run("HandleDragExportOutcome", item, false, DragDropEffects.Copy, false);
        FileSystemInfo[] afterUnconfirmed = (FileSystemInfo[])Get("files");
        Check(unconfirmedOutcome.ToString() == "None" && afterUnconfirmed.Length == beforeCount, "Unconfirmed Copy drag retains all items");

        object canceledOutcome = Run("HandleDragExportOutcome", item, false, DragDropEffects.None, false);
        FileSystemInfo[] afterCanceled = (FileSystemInfo[])Get("files");
        Check(canceledOutcome.ToString() == "None" && afterCanceled.Length == beforeCount, "Canceled None drag retains all items");

        object confirmedOutcome = Run("HandleDragExportOutcome", item, false, DragDropEffects.Copy, true);
        FileSystemInfo[] afterConfirmed = (FileSystemInfo[])Get("files");
        bool itemStillPresent = Array.Exists(afterConfirmed, x => StringComparer.OrdinalIgnoreCase.Equals(x.FullName, item.FullName));
        Check(confirmedOutcome.ToString() == "ArchiveExport" && afterConfirmed.Length == beforeCount - 1 && !itemStillPresent, "Confirmed Copy drag removes only exported item");
        Snap("export-after");

        // Free 2D dragging: no snapping, grab offset retention, no center orientation flip, available-space opening, persistence
        Run("Expand", false);
        PumpUntil(() => !AnimEnabled(), 400);
        Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
        lb = LiveBounds();
        Point freeGrabClient = new Point(4, 24);
        Point freeGrabScreen = new Point(lb.X + freeGrabClient.X, lb.Y + freeGrabClient.Y);
        int origCenterX = lb.X + lb.Width / 2;
        int origCenterY = lb.Y + lb.Height / 2;
        int expectedOffX = origCenterX - freeGrabScreen.X;
        int expectedOffY = origCenterY - freeGrabScreen.Y;

        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, freeGrabClient.X, freeGrabClient.Y, 0));
        Point centerTargetScreen = new Point(a.Left + a.Width / 2 - expectedOffX, a.Top + a.Height / 2 - expectedOffY);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, centerTargetScreen.X - lb.X, centerTargetScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Width == 18 && lb.Height == 160, "Free drag to center keeps vertical orientation (" + lb.Size + ")");
        Check(Math.Abs((lb.X + lb.Width / 2) - (a.Left + a.Width / 2)) <= 1 && Math.Abs((lb.Y + lb.Height / 2) - (a.Top + a.Height / 2)) <= 1,
            "Free drag in center follows pointer with grab offset (" + lb.Location + ")");
        Check((bool)Run("ContainsShelfPoint", new Point(9, 80)) && !(bool)Run("ContainsShelfPoint", new Point(1, 1)),
            "Free center pill has rounded shape");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, centerTargetScreen.X - LiveBounds().X, centerTargetScreen.Y - LiveBounds().Y, 0));
        lb = LiveBounds();
        Check(Math.Abs((lb.X + lb.Width / 2) - (a.Left + a.Width / 2)) <= 1 && Math.Abs((lb.Y + lb.Height / 2) - (a.Top + a.Height / 2)) <= 1,
            "Released bar stays in middle without snapping");

        // Near-edge release (6px from right edge): no invisible magnet zone
        Point nearEdgeClient = new Point(lb.Width / 2, lb.Height / 2);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, nearEdgeClient.X, nearEdgeClient.Y, 0));
        Point nearRightScreen = new Point(a.Right - 15, a.Top + a.Height / 2);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearRightScreen.X - lb.X, nearRightScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, nearRightScreen.X - LiveBounds().X, nearRightScreen.Y - LiveBounds().Y, 0));
        lb = LiveBounds();
        Check(lb.Right == a.Right - 6, "Near-edge release stays 6px away with no snapping (right=" + lb.Right + ")");

        // Left half free bar opens toward right (available space), keeps smooth shrink on 2D drag
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width / 2, lb.Height / 2, 0));
        Point leftHalfScreen = new Point(a.Left + a.Width / 4, a.Top + a.Height / 3);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, leftHalfScreen.X - lb.X, leftHalfScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, leftHalfScreen.X - LiveBounds().X, leftHalfScreen.Y - LiveBounds().Y, 0));
        Rectangle collapsedLeftHalf = LiveBounds();
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        lb = LiveBounds();
        Rectangle bodyLeftHalf = (Rectangle)Get("body");
        Rectangle stripLeftHalf = (Rectangle)Get("dragStrip");
        Check(lb.Left == collapsedLeftHalf.Left && bodyLeftHalf.Left > stripLeftHalf.Left && bodyLeftHalf == (Rectangle)Run("FixedExpandedBodyRect"),
            "Free bar in left half opens rightward and matches FixedExpandedBodyRect");
        Rectangle freeCard0 = (Rectangle)Run("CardRect", 0);
        Check((int)Run("Hit", new Point(freeCard0.X + freeCard0.Width / 2, freeCard0.Y + freeCard0.Height / 2)) >= 0, "Free expanded card hit works");

        // Smooth shrink on 2D drag from expanded free bar
        Point expGrab = new Point(bodyLeftHalf.X + 4, bodyLeftHalf.Y + 14);
        Check((int)Run("Hit", expGrab) == -1, "Open free bar background grab misses cards");
        Point expGrabScreen = new Point(lb.X + expGrab.X, lb.Y + expGrab.Y);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, expGrab.X, expGrab.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, expGrabScreen.X + 40 - lb.X, expGrabScreen.Y + 25 - lb.Y, 0));
        Check(AnimEnabled() && (double)Get("openness") > 0.70, "2D drag of open free bar starts smooth shrink");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, expGrabScreen.X + 40 - LiveBounds().X, expGrabScreen.Y + 25 - LiveBounds().Y, 0));
        PumpUntil(() => !AnimEnabled(), 400);

        // Visibility clamping & deliberate top-boundary orientation + detach without snap
        lb = LiveBounds();
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width / 2, lb.Height / 2, 0));
        Point nearLeftClampScreen = new Point(a.Left + 2, a.Top + a.Height / 2);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearLeftClampScreen.X - lb.X, nearLeftClampScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Left == a.Left && lb.Width == 18 && lb.Height == 160, "Dragging against left boundary clamps only for visibility");
        Point nearRightClampScreen = new Point(a.Right - 2, a.Top + a.Height / 2);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearRightClampScreen.X - lb.X, nearRightClampScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Right == a.Right && lb.Width == 18 && lb.Height == 160, "Dragging against right boundary clamps only for visibility");
        Point topBoundaryScreen = new Point(a.Left + a.Width / 2, a.Top);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, topBoundaryScreen.X - lb.X, topBoundaryScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Top == a.Top && lb.Width == 160 && lb.Height == 18, "Deliberate push to top boundary takes horizontal edge shape");
        Point freeHorizScreen = new Point(a.Left + 345, a.Top + 267);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, freeHorizScreen.X - lb.X, freeHorizScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, freeHorizScreen.X - LiveBounds().X, freeHorizScreen.Y - LiveBounds().Y, 0));
        Rectangle savedFreeRect = LiveBounds();
        Check(savedFreeRect.Width == 160 && savedFreeRect.Height == 18 && Math.Abs((savedFreeRect.X + savedFreeRect.Width / 2) - freeHorizScreen.X) <= 1 && Math.Abs((savedFreeRect.Y + savedFreeRect.Height / 2) - (freeHorizScreen.Y + 9)) <= 1,
            "Detached horizontal bar stays free at exact release point (" + savedFreeRect + ")");

        // Persist free 2D position across restart
        f.Close();
        Open(root);
        lb = LiveBounds();
        Check(lb == savedFreeRect, "Free 2D position persists across restart (" + lb + " == " + savedFreeRect + ")");

        // Corner wrap only on direct boundary contact within half-rail of corner (never merely nearby)
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width / 2, lb.Height / 2, 0));
        Point nearCornerNoContact = new Point(a.Right - 12, a.Top + 12);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearCornerNoContact.X - lb.X, nearCornerNoContact.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Width == 160 && lb.Height == 18, "Near corner without boundary contact stays free (no corner wrap): " + lb);

        // Direct boundary contact via MoveFollowingPointer within half-rail of corner triggers corner wrap & persists
        Point cornerEdgeScreen = new Point(a.Right - 1, a.Top + 20);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, cornerEdgeScreen.X - lb.X, cornerEdgeScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Width >= 40 && lb.Width <= 120 && lb.Height >= 40 && lb.Height <= 140 && !(bool)Run("ContainsShelfPoint", new Point(4, lb.Height - 5)),
            "MoveFollowingPointer on boundary near corner wraps corner: " + lb);
        Point exactCornerScreen = new Point(a.Right - 1, a.Top);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, exactCornerScreen.X - lb.X, exactCornerScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, exactCornerScreen.X - LiveBounds().X, exactCornerScreen.Y - LiveBounds().Y, 0));
        Rectangle cornerWrapRect = LiveBounds();
        Check(cornerWrapRect.Width >= 65 && cornerWrapRect.Width <= 100 && cornerWrapRect.Height >= 65 && cornerWrapRect.Height <= 100,
            "Direct corner release retains half-wrapped corner (" + cornerWrapRect + ")");

        f.Close();
        Open(root);
        lb = LiveBounds();
        Check(Math.Abs(lb.Width - cornerWrapRect.Width) <= 1 && Math.Abs(lb.Height - cornerWrapRect.Height) <= 1 && lb.Right == a.Right && lb.Top == a.Top,
            "Corner wrap persists across restart (" + lb + ")");

        // Detach from corner wrap into free 2D middle
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width - 5, 5, 0));
        Point detachTarget = new Point(a.Left + 500, a.Top + 400);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, detachTarget.X - lb.X, detachTarget.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, detachTarget.X - LiveBounds().X, detachTarget.Y - LiveBounds().Y, 0));
        lb = LiveBounds();
        Check(lb.Left > a.Left + 100 && lb.Right < a.Right - 100 && lb.Top > a.Top + 100 && lb.Bottom < a.Bottom - 100,
            "Detaching from corner wrap moves freely to interior (" + lb + ")");

        f.Close();
    }
}
