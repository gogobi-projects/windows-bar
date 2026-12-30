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
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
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
    static Assembly asm = Assembly.LoadFrom("FileBank.exe");
    static Type t = asm.GetType("Shelf");
    static BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

    static object Run(string name, params object[] args) { return t.GetMethod(name, flags).Invoke(f, args); }
    static object StaticRun(string name, params object[] args) { return t.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, args); }
    static object Get(string name) { return t.GetField(name, flags).GetValue(f); }
    static void Set(string name, object value) { t.GetField(name, flags).SetValue(f, value); }
    static int Prop(string name) { return (int)t.GetProperty(name, flags).GetValue(f, null); }
    static Form GetZoomForm() { return Get("pictureZoom") as Form; }
    static object ZoomProp(Form z, string name) { return z.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(z, null); }
    static void ZoomRun(Form z, string name, params object[] args) { z.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(z, args); }

    static bool SendCmdKey(Keys key) {
        Message msg = Message.Create(f.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
        object[] args = new object[] { msg, key };
        return (bool)t.GetMethod("ProcessCmdKey", flags).Invoke(f, args);
    }

    static Rectangle LiveFormBounds(Form form) {
        RECT r;
        if (form == null || !form.IsHandleCreated || !GetWindowRect(form.Handle, out r))
            return form == null ? Rectangle.Empty : form.Bounds;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static void SnapZoomComposite(string name, Form zoomForm) {
        Rectangle shelfLb = LiveBounds();
        Rectangle zoomLb = LiveFormBounds(zoomForm);
        Rectangle union = Rectangle.Union(shelfLb, zoomLb);
        const int pad = 16;
        int w = Math.Max(1, union.Width + pad * 2);
        int h = Math.Max(1, union.Height + pad * 2);
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.FromArgb(24, 26, 32));
                int sx = shelfLb.X - union.X + pad;
                int sy = shelfLb.Y - union.Y + pad;
                GraphicsState shelfState = g.Save();
                g.TranslateTransform(sx, sy);
                var rail = Get("railPath") as GraphicsPath;
                if (rail != null) {
                    using (var clipped = (GraphicsPath)rail.Clone()) {
                        g.SetClip(clipped);
                        Run("DrawShelf", g);
                    }
                } else {
                    Run("DrawShelf", g);
                }
                g.Restore(shelfState);

                if (zoomForm != null && zoomForm.Visible && !zoomLb.IsEmpty) {
                    int zx = zoomLb.X - union.X + pad;
                    int zy = zoomLb.Y - union.Y + pad;
                    GraphicsState zoomState = g.Save();
                    g.TranslateTransform(zx, zy);
                    ZoomRun(zoomForm, "DrawPreviewContent", g, zoomLb.Width, zoomLb.Height);
                    g.Restore(zoomState);
                }
            }
            bmp.Save("work\\" + name + ".png");
        }
    }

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

        // Original nearest-edge snapping: snaps to closest edge, wraps corners, persists 3-line edge format
        Run("Expand", false);
        PumpUntil(() => !AnimEnabled(), 400);
        Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
        lb = LiveBounds();
        Check(lb.Right == a.Right && lb.Width == 18 && lb.Height == 160, "Start docked on right edge (" + lb + ")");

        // Pointer closer to left edge snaps to left edge
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width / 2, lb.Height / 2, 0));
        Point nearLeftScreen = new Point(a.Left + 6, a.Top + a.Height / 2);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearLeftScreen.X - lb.X, nearLeftScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Left == a.Left && lb.Width == 18 && lb.Height == 160 && Get("edge").ToString() == "Left",
            "Dragging closer to left edge snaps to left edge (" + lb + ")");

        // Pointer closer to top edge snaps to top edge
        Point nearTopScreen = new Point(a.Left + a.Width / 2, a.Top + 6);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearTopScreen.X - lb.X, nearTopScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Top == a.Top && lb.Width == 160 && lb.Height == 18 && Get("edge").ToString() == "Top",
            "Dragging closer to top edge snaps to top edge (" + lb + ")");

        // Slide smoothly into top-right corner and release
        Point cornerEdgeScreen = new Point(a.Right - 1, a.Top + 20);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, cornerEdgeScreen.X - lb.X, cornerEdgeScreen.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(lb.Right == a.Right && lb.Top == a.Top && lb.Width >= 40 && lb.Width <= 120 && lb.Height >= 40 && lb.Height <= 140 && !(bool)Run("ContainsShelfPoint", new Point(4, lb.Height - 5)),
            "Dragging into top-right corner wraps smoothly (" + lb + ")");
        Point exactCornerScreen = new Point(a.Right - 1, a.Top);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, exactCornerScreen.X - lb.X, exactCornerScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, exactCornerScreen.X - LiveBounds().X, exactCornerScreen.Y - LiveBounds().Y, 0));
        Rectangle cornerWrapRect = LiveBounds();
        Check(cornerWrapRect.Width >= 65 && cornerWrapRect.Width <= 100 && cornerWrapRect.Height >= 65 && cornerWrapRect.Height <= 100,
            "Corner release retains half-wrapped corner (" + cornerWrapRect + ")");

        f.Close();
        Open(root);
        lb = LiveBounds();
        Check(Math.Abs(lb.Width - cornerWrapRect.Width) <= 1 && Math.Abs(lb.Height - cornerWrapRect.Height) <= 1 && lb.Right == a.Right && lb.Top == a.Top,
            "Corner wrap persists across restart (" + lb + ")");

        // Pointer closer to bottom edge snaps to bottom edge
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, lb.Width - 5, 5, 0));
        Point nearBottomScreen = new Point(a.Left + a.Width / 2, a.Bottom - 6);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, nearBottomScreen.X - lb.X, nearBottomScreen.Y - lb.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, nearBottomScreen.X - LiveBounds().X, nearBottomScreen.Y - LiveBounds().Y, 0));
        lb = LiveBounds();
        Check(lb.Bottom == a.Bottom && lb.Width == 160 && lb.Height == 18 && Get("edge").ToString() == "Bottom",
            "Dragging closer to bottom edge snaps to bottom edge (" + lb + ")");

        // Legacy free-format dock.txt falls back cleanly to edge position
        f.Close();
        string dockFile = Path.Combine(root, "dock.txt");
        File.WriteAllLines(dockFile, new[] { "3", "4000", Screen.PrimaryScreen.DeviceName, "free", "600", "500" });
        Open(root);
        lb = LiveBounds();
        Check(lb.Bottom == a.Bottom && lb.Width == 160 && lb.Height == 18 && Get("edge").ToString() == "Bottom",
            "Legacy free dock.txt loads docked on edge (" + lb + ")");

        // Dragging open shelf toward bottom stays on bottom edge while shrinking smoothly
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        lb = LiveBounds();
        Point openGrab = new Point(10, lb.Height - 10);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, openGrab.X, openGrab.Y, 0));
        Point pullSlightlyUp = new Point(a.Left + a.Width / 2, a.Bottom - 100);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, pullSlightlyUp.X - lb.X, pullSlightlyUp.Y - lb.Y, 0));
        lb = LiveBounds();
        Check(AnimEnabled() && lb.Bottom == a.Bottom && Get("edge").ToString() == "Bottom",
            "Dragging open bottom shelf snaps to nearest edge while shrinking (" + lb + ")");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, pullSlightlyUp.X - lb.X, pullSlightlyUp.Y - lb.Y, 0));
        PumpUntil(() => !AnimEnabled(), 400);
        lb = LiveBounds();
        Check(lb.Bottom == a.Bottom && lb.Width == 160 && lb.Height == 18,
            "Open bottom shelf finishes shrinking onto bottom edge (" + lb + ")");

        // Saved settings stay strictly 3-line edge format (never "free")
        string[] savedLines = File.ReadAllLines(dockFile);
        Check(savedLines.Length == 3, "Saved dock.txt uses 3-line edge format (lines=" + savedLines.Length + ")");

        // Picture thumbnail + multi-level inward zoom + dismissal + normal scrolling + Ctrl-drag text-only guard
        f.Close();
        string picRoot = Path.GetFullPath(@"work\pic" + Guid.NewGuid().ToString("N"));
        string picSrcDir = Directory.CreateDirectory(Path.Combine(picRoot, "src")).FullName;
        string testImgPath = Path.Combine(picSrcDir, "landscape-sample.png");
        using (var img = new Bitmap(320, 180, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(img)) {
                g.Clear(Color.FromArgb(20, 90, 180));
                using (var b1 = new SolidBrush(Color.FromArgb(240, 180, 40)))
                    g.FillRectangle(b1, 0, 0, 160, 90);
                using (var b2 = new SolidBrush(Color.FromArgb(220, 70, 90)))
                    g.FillRectangle(b2, 160, 90, 160, 90);
                using (var b3 = new SolidBrush(Color.White))
                    g.FillEllipse(b3, 120, 50, 80, 80);
            }
            img.Save(testImgPath, ImageFormat.Png);
        }
        string noteA = Path.Combine(picSrcDir, "alpha.txt");
        string noteB = Path.Combine(picSrcDir, "bravo.txt");
        string noteC = Path.Combine(picSrcDir, "charlie.txt");
        string noteD = Path.Combine(picSrcDir, "delta.txt");
        File.WriteAllText(noteA, "Alpha plain text");
        File.WriteAllText(noteB, "Bravo plain text");
        File.WriteAllText(noteC, "Charlie plain text");
        File.WriteAllText(noteD, "Delta plain text");

        Open(picRoot);
        Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
        var picDrop = new DragEventArgs(
            new DataObject(DataFormats.FileDrop, new[] { noteA, testImgPath, noteB, noteC, noteD }),
            0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        Run("OnDragEnter", picDrop);
        Run("OnDragDrop", picDrop);
        PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 5, 3000);
        // Remove source copy after bank import to ensure shelf renders from its own disposable copy
        try { File.Delete(testImgPath); } catch { }

        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        FileSystemInfo[] picFiles = (FileSystemInfo[])Get("files");
        int imgIdx = Array.FindIndex(picFiles, x => x.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        Check(imgIdx >= 0 && (bool)StaticRun("IsPictureFile", picFiles[imgIdx]), "Picture file imported and recognized");
        int txtIdx = Array.FindIndex(picFiles, x => x.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        Check(txtIdx >= 0 && !(bool)StaticRun("IsPictureFile", picFiles[txtIdx]), "Text file is not a picture file");

        // Ensure picture file is visible in a visible slot, and start at first=1 if needed so scroll-up would visibly change first
        if (imgIdx > 2) {
            Set("first", Math.Max(0, imgIdx - 1));
            Run("PresentFrame");
        } else if (imgIdx == 0 && picFiles.Length > 3) {
            // Scroll down once then back or test from slot 0; test both!
        }

        // Wait for off-UI real thumbnail bitmap to populate cache for the picture item
        PumpUntil(() => {
            Bitmap cached = (Bitmap)Run("GetCachedIcon", picFiles[imgIdx]);
            return cached != null && (cached.Width > 38 || cached.Height > 44 || cached.GetPixel(cached.Width / 2, cached.Height / 2).A > 0);
        }, 2000);
        Pump(150);

        int imgSlot = imgIdx - (int)Get("first");
        Rectangle imgCard = (Rectangle)Run("CardRect", imgSlot);
        Point imgIconPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 45);
        Point imgLabelPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 90);
        Point imgMarginPt = new Point(imgCard.X + 6, imgCard.Y + 40);

        // If another slot has a non-image, keep its icon point
        int txtSlot = -1;
        for (int s = 0; s < Prop("CardCount"); s++) {
            int fIdx = (int)Get("first") + s;
            if (fIdx != imgIdx) { txtSlot = s; break; }
        }
        Point nonImgIconPt = txtSlot >= 0
            ? new Point(((Rectangle)Run("CardRect", txtSlot)).X + 62, ((Rectangle)Run("CardRect", txtSlot)).Y + 45)
            : Point.Empty;

        // 1) Normal scrolling when zooming is closed: downward wheel over picture icon scrolls shelf
        int firstBefore = (int)Get("first");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        int firstAfterDown = (int)Get("first");
        Check(firstAfterDown == Math.Min(picFiles.Length - Prop("CardCount"), firstBefore + 1), "Wheel down when closed scrolls shelf normally (" + firstAfterDown + ")");
        imgSlot = imgIdx - firstAfterDown;
        if (imgSlot < 0 || imgSlot >= Prop("CardCount")) {
            Set("first", Math.Max(0, imgIdx));
            Run("PresentFrame");
            imgSlot = imgIdx - (int)Get("first");
        }
        imgCard = (Rectangle)Run("CardRect", imgSlot);
        imgIconPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 45);
        imgLabelPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 90);
        imgMarginPt = new Point(imgCard.X + 6, imgCard.Y + 40);

        // 2) Wheel up over picture icon opens level 1 without scrolling shelf
        int stableFirst = (int)Get("first");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        Form pz = GetZoomForm();
        Check(pz != null && (bool)ZoomProp(pz, "IsOpen") && (int)ZoomProp(pz, "Level") == 1, "Wheel up over picture icon opens zoom level 1");
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        Check(pz.Visible && (int)Get("first") == stableFirst, "Level 1 preview visible and keeps pointer on original thumbnail");
        Check(Form.ActiveForm == null && (GetWindowLong(pz.Handle, GWL_EXSTYLE) & (WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT)) == (WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT),
            "Preview window is layered, transparent, and non-activating");

        lb = LiveBounds();
        Rectangle pz1 = LiveFormBounds(pz);
        Check(a.Contains(pz1) && pz1.Right <= lb.Left, "Level 1 preview placed beside shelf on inward side within monitor (" + pz1 + ")");
        double aspect1 = (double)(pz1.Width - 20) / Math.Max(1, pz1.Height - 20);
        Check(Math.Abs(aspect1 - (320.0 / 180.0)) < 0.08, "Level 1 preview preserves aspect ratio (" + aspect1.ToString("F2") + ")");

        // 3) Multiple zoom levels
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        Check((int)ZoomProp(pz, "Level") == 2 && (int)Get("first") == stableFirst, "Second wheel up reaches level 2 without scrolling");
        PumpUntil(() => !(bool)ZoomProp(pz, "IsAnimating"), 1000);
        Rectangle pz2 = LiveFormBounds(pz);
        Check(pz2.Width > pz1.Width && pz2.Height > pz1.Height && a.Contains(pz2) && pz2.Right <= lb.Left,
            "Level 2 preview enlarges inward within monitor (" + pz2 + ")");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        Check((int)ZoomProp(pz, "Level") == 3, "Third wheel up reaches level 3");
        PumpUntil(() => !(bool)ZoomProp(pz, "IsAnimating"), 1000);
        Rectangle pz3 = LiveFormBounds(pz);
        Check(pz3.Width > pz2.Width && pz3.Height > pz2.Height && a.Contains(pz3) && pz3.Right <= lb.Left,
            "Level 3 preview enlarges further (" + pz3 + ")");
        double aspect3 = (double)(pz3.Width - 20) / Math.Max(1, pz3.Height - 20);
        Check(Math.Abs(aspect3 - (320.0 / 180.0)) < 0.08, "Level 3 preview preserves aspect ratio (" + aspect3.ToString("F2") + ")");

        SnapZoomComposite("picture-zoom", pz);

        // 4) Downward wheel reduces then dismisses without scrolling on the dismissing notch
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check((int)ZoomProp(pz, "Level") == 2 && (int)Get("first") == stableFirst, "Wheel down reduces level 3 -> 2");
        PumpUntil(() => !(bool)ZoomProp(pz, "IsAnimating"), 1000);
        Rectangle pzBack2 = LiveFormBounds(pz);
        Check(pzBack2.Width < pz3.Width && pzBack2.Height < pz3.Height, "Reduced preview shrinks smoothly (" + pzBack2 + ")");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check((int)ZoomProp(pz, "Level") == 1, "Wheel down reduces level 2 -> 1");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check(!(bool)ZoomProp(pz, "IsOpen") && !pz.Visible && (int)Get("first") == stableFirst, "Wheel down at level 1 dismisses without scrolling");

        // 5) Normal scrolling on labels, margins, non-images
        Set("first", 1);
        Run("PresentFrame");
        imgSlot = imgIdx - 1;
        if (imgSlot >= 0 && imgSlot < Prop("CardCount")) {
            Rectangle rc = (Rectangle)Run("CardRect", imgSlot);
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + rc.Width / 2, rc.Y + 92, 120));
            Check((int)Get("first") == 0 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel up on card label scrolls normally without opening zoom");

            Set("first", 1);
            Run("PresentFrame");
            rc = (Rectangle)Run("CardRect", imgIdx - 1);
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + 6, rc.Y + 40, 120));
            Check((int)Get("first") == 0 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel up on card margin scrolls normally without opening zoom");
        }
        for (int s = 0; s < Prop("CardCount"); s++) {
            int fIdx = (int)Get("first") + s;
            if (!((bool)StaticRun("IsPictureFile", picFiles[fIdx]))) {
                Rectangle nrc = (Rectangle)Run("CardRect", s);
                int beforeNonImg = (int)Get("first");
                Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, nrc.X + nrc.Width / 2, nrc.Y + 45, -120));
                Check((int)Get("first") == beforeNonImg + 1 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel on non-image icon scrolls normally");
                break;
            }
        }

        // 6) Dismissal triggers: Esc, Leave, Collapse, Drag, plus Left-edge inward placement
        Set("first", Math.Max(0, imgIdx));
        Run("PresentFrame");
        imgSlot = imgIdx - (int)Get("first");
        imgCard = (Rectangle)Run("CardRect", imgSlot);
        imgIconPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 45);

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        Check(SendCmdKey(Keys.Escape) && !(bool)ZoomProp(pz, "IsOpen") && !pz.Visible && (bool)Get("expanded"), "Esc closes zoom while leaving shelf open");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        Run("OnMouseLeave", EventArgs.Empty);
        Check(!(bool)ZoomProp(pz, "IsOpen") && !pz.Visible, "Mouse leave closes zoom");

        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        Run("Expand", false);
        Check(!(bool)ZoomProp(pz, "IsOpen") && !pz.Visible, "Collapse closes zoom");
        PumpUntil(() => !AnimEnabled(), 400);

        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 4, 14, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, 4, 28, 0));
        Check(!(bool)ZoomProp(pz, "IsOpen") && !pz.Visible, "Drag closes zoom");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 4, 28, 0));
        PumpUntil(() => !AnimEnabled(), 400);

        // Left-edge inward placement check
        Run("MoveTo", new Point(a.Left, a.Top + a.Height / 2));
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        imgCard = (Rectangle)Run("CardRect", imgIdx - (int)Get("first"));
        imgIconPt = new Point(imgCard.X + imgCard.Width / 2, imgCard.Y + 45);
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, 120));
        PumpUntil(() => pz.Visible && !(bool)ZoomProp(pz, "IsAnimating"), 1500);
        lb = LiveBounds();
        Rectangle pzLeft = LiveFormBounds(pz);
        Check(a.Contains(pzLeft) && pzLeft.Left >= lb.Right, "Left-edge preview placed beside shelf on inward side (" + pzLeft + ")");
        Run("Expand", false);
        PumpUntil(() => !AnimEnabled(), 400);

        // Ctrl-drag .txt text-only helper & OnQueryContinueDrag guard
        Type dropType = asm.GetType("ConfirmedDropData");
        MethodInfo createTextOnly = dropType.GetMethod("CreateTextOnly", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Check(createTextOnly != null, "ConfirmedDropData.CreateTextOnly exists");
        var txtObj = createTextOnly.Invoke(null, new object[] { picFiles[txtIdx].FullName }) as DataObject;
        Check(txtObj != null && txtObj.GetDataPresent(DataFormats.UnicodeText) && !txtObj.GetDataPresent(DataFormats.FileDrop),
            "CreateTextOnly provides plain text without FileDrop");
        var missingObj = createTextOnly.Invoke(null, new object[] { Path.Combine(picRoot, "missing.txt") }) as DataObject;
        Check(missingObj == null, "CreateTextOnly returns null when unavailable");

        // Ctrl+drag on unreadable/oversized .txt must cancel explicitly without falling back to FileDrop
        string oversizedTxt = Path.Combine(picSrcDir, "oversized.txt");
        File.WriteAllText(oversizedTxt, new string('A', (1024 * 1024) + 64));
        MethodInfo createExportDragData = t.GetMethod("CreateExportDragData", BindingFlags.Static | BindingFlags.NonPublic);
        object[] ctrlBlockedArgs = new object[] { new FileInfo(oversizedTxt), true, null, false, false };
        object blockedResult = createExportDragData.Invoke(null, ctrlBlockedArgs);
        Check(blockedResult == null && ctrlBlockedArgs[2] == null && !(bool)ctrlBlockedArgs[3] && (bool)ctrlBlockedArgs[4],
            "Ctrl+drag on >1MiB .txt cancels explicitly with no FileDrop fallback");

        object[] normalFallbackArgs = new object[] { new FileInfo(oversizedTxt), false, null, false, false };
        object normalResult = createExportDragData.Invoke(null, normalFallbackArgs);
        Check(normalResult is DataObject && normalFallbackArgs[2] != null && !(bool)normalFallbackArgs[3] && !(bool)normalFallbackArgs[4],
            "Ordinary drag on >1MiB .txt still uses ConfirmedDropData file fallback");

        object[] ctrlValidArgs = new object[] { picFiles[txtIdx], true, null, false, false };
        object ctrlValidResult = createExportDragData.Invoke(null, ctrlValidArgs);
        Check(ctrlValidResult is DataObject && ctrlValidArgs[2] == null && (bool)ctrlValidArgs[3] && !(bool)ctrlValidArgs[4],
            "Ctrl+drag on valid .txt uses text-only DataObject");

        int countBeforeGuard = ((FileSystemInfo[])Get("files")).Length;
        Set("mode", Enum.Parse(t.GetNestedType("Mode", BindingFlags.NonPublic), "Export"));
        Set("textOnlyExport", true);
        Set("desktopDrop", false);
        Set("lastDragEffect", DragDropEffects.Copy);
        var qc = new QueryContinueDragEventArgs(0, false, DragAction.Drop);
        Run("OnQueryContinueDrag", qc);
        Check(!(bool)Get("desktopDrop") && qc.Action == DragAction.Drop && ((FileSystemInfo[])Get("files")).Length == countBeforeGuard,
            "OnQueryContinueDrag text-only guard prevents Desktop copy and item removal");
        Set("textOnlyExport", false);
        Set("mode", Enum.Parse(t.GetNestedType("Mode", BindingFlags.NonPublic), "Idle"));

        f.Close();
    }
}
