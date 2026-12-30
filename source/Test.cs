using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

class Test {
    const int QS_ALLINPUT = 0x04FF;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOPMOST = 0x00000008;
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
    const uint SWP_NOOWNERZORDER = 0x0200;
    const uint GW_HWNDNEXT = 2;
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

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern IntPtr GetFocus();

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(IntPtr filename, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close_v2(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, IntPtr zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr pStmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr pStmt);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    sealed class BackdropForm : Form {
        protected override bool ShowWithoutActivation { get { return true; } }
    }

    sealed class FakeUsageMonitorForm : Form {
        public readonly TextBox InputBox = new TextBox();
        public int ShownCount;
        public int HiddenCount;
        public int RefreshUsageCount;
        public int SizeChangedCount;
        bool hasShownOnce;

        public FakeUsageMonitorForm() {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Size = new Size(342, 230);
            Text = "Usage";
            InputBox.Dock = DockStyle.Bottom;
            Controls.Add(InputBox);
        }

        public void RefreshUsage() {
            RefreshUsageCount++;
        }

        protected override void OnSizeChanged(EventArgs e) {
            base.OnSizeChanged(e);
            if (hasShownOnce) SizeChangedCount++;
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (Visible) {
                hasShownOnce = true;
                ShownCount++;
            } else if (hasShownOnce) {
                HiddenCount++;
            }
        }
    }

    sealed class FakeCodexCompletionWatcher : IDisposable {
        public Action Callback;
        public bool Disposed;

        public FakeCodexCompletionWatcher(Action callback) {
            Callback = callback;
        }

        public void FireFromBackgroundThread() {
            var thread = new System.Threading.Thread(delegate() {
                if (!Disposed && Callback != null)
                    Callback();
            });
            thread.IsBackground = true;
            thread.Start();
            thread.Join(2000);
        }

        public void Dispose() {
            Disposed = true;
        }
    }

    sealed class FakeAgentCompletionWatcher : IDisposable {
        public Action<string, string> Callback;
        public bool Disposed;

        public FakeAgentCompletionWatcher(Action<string, string> callback) {
            Callback = callback;
        }

        public void FireFromBackgroundThread(string provider, string preview) {
            var thread = new System.Threading.Thread(delegate() {
                if (!Disposed && Callback != null)
                    Callback(provider, preview);
            });
            thread.IsBackground = true;
            thread.Start();
            thread.Join(2000);
        }

        public void Dispose() {
            Disposed = true;
        }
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
    static object GetAny(string name) { return t.GetField(name, flags | BindingFlags.Public).GetValue(f); }
    static void SetAny(string name, object value) { t.GetField(name, flags | BindingFlags.Public).SetValue(f, value); }
    static bool BoolProp(string name) { return (bool)t.GetProperty(name, flags | BindingFlags.Public).GetValue(f, null); }
    static object RunAny(string name, params object[] args) { return t.GetMethod(name, flags | BindingFlags.Public).Invoke(f, args); }
    static Form GetZoomForm() { return Get("pictureZoom") as Form; }
    static object ZoomProp(Form z, string name) { return z.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(z, null); }
    static void ZoomRun(Form z, string name, params object[] args) { z.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(z, args); }
    static Form GetBubbleForm() { return Get("completionBubble") as Form; }
    static object BubbleProp(Form b, string name) { return b.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(b, null); }
    static object BubbleField(Form b, string name) { return b.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(b); }
    static void SetBubbleField(Form b, string name, object value) { b.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(b, value); }

    static Rectangle ScrollTrack() {
        MethodInfo m = t.GetMethod("ScrollTrackRect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Check(m != null, "Shelf.ScrollTrackRect() method exists");
        return (Rectangle)m.Invoke(f, null);
    }

    static Rectangle ScrollThumb() {
        MethodInfo m = t.GetMethod("ScrollThumbRect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Check(m != null, "Shelf.ScrollThumbRect() method exists");
        return (Rectangle)m.Invoke(f, null);
    }

    static Point RectCenter(Rectangle r) {
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    static int AxisStart(Rectangle r, bool vertical) {
        return vertical ? r.Top : r.Left;
    }

    static Point TrackPointAt(Rectangle track, bool vertical, double tPos) {
        double clamped = Math.Max(0.0, Math.Min(1.0, tPos));
        if (vertical) {
            int y = track.Top + (int)Math.Round((track.Height - 1) * clamped);
            return new Point(track.X + track.Width / 2, Math.Max(track.Top, Math.Min(track.Bottom - 1, y)));
        }
        int x = track.Left + (int)Math.Round((track.Width - 1) * clamped);
        return new Point(Math.Max(track.Left, Math.Min(track.Right - 1, x)), track.Y + track.Height / 2);
    }

    static Point TrackStartClickPoint(Rectangle track, bool vertical) {
        if (vertical) {
            int y = Math.Min(track.Bottom - 1, track.Top + Math.Min(1, Math.Max(0, track.Height / 4)));
            return new Point(track.X + track.Width / 2, y);
        }
        int x = Math.Min(track.Right - 1, track.Left + Math.Min(1, Math.Max(0, track.Width / 4)));
        return new Point(x, track.Y + track.Height / 2);
    }

    static Point TrackEndClickPoint(Rectangle track, bool vertical) {
        if (vertical) {
            int y = Math.Max(track.Top, track.Bottom - 1 - Math.Min(1, Math.Max(0, track.Height / 4)));
            return new Point(track.X + track.Width / 2, y);
        }
        int x = Math.Max(track.Left, track.Right - 1 - Math.Min(1, Math.Max(0, track.Width / 4)));
        return new Point(x, track.Y + track.Height / 2);
    }

    static Point TrackOvershootPoint(Rectangle track, bool vertical, int delta) {
        if (vertical) {
            int y = delta < 0 ? track.Top + delta : track.Bottom - 1 + delta;
            return new Point(track.X + track.Width / 2, y);
        }
        int x = delta < 0 ? track.Left + delta : track.Right - 1 + delta;
        return new Point(x, track.Y + track.Height / 2);
    }

    static Point PointOutsideTrack(Rectangle track, Rectangle bounds) {
        Point c = new Point(bounds.Width / 2, bounds.Height / 2);
        if (!track.Contains(c)) return c;
        Point shifted = new Point(Math.Max(1, track.Left - 20), Math.Max(1, track.Top - 20));
        return !track.Contains(shifted) ? shifted : new Point(track.Right + 20, track.Bottom + 20);
    }

    static void AssertWheelNeverChangesFirst(string label, params Point[] points) {
        int[] deltas = { -120, -120, 120, -60, -60, 240 };
        int before = (int)Get("first");
        for (int p = 0; p < points.Length; p++) {
            Point pt = points[p];
            for (int d = 0; d < deltas.Length; d++) {
                Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, pt.X, pt.Y, deltas[d]));
                Check((int)Get("first") == before,
                    label + " wheel delta " + deltas[d] + " at (" + pt.X + "," + pt.Y + ") never changes first");
            }
        }
    }

    static void VerifyScrollbarLayout(Rectangle a, bool vertical, string label) {
        Rectangle track = ScrollTrack();
        Rectangle thumb = ScrollThumb();
        Rectangle lb = LiveBounds();
        Rectangle clientRect = new Rectangle(0, 0, lb.Width, lb.Height);
        Check(!track.IsEmpty && !thumb.IsEmpty, label + " scrollbar rects non-empty");
        Check(track.Contains(thumb), label + " thumb contained inside track");
        Check(clientRect.Contains(track), label + " track inside shelf client bounds");
        int count = Prop("CardCount");
        for (int s = 0; s < count; s++) {
            Rectangle cr = (Rectangle)Run("CardRect", s);
            Check(!track.IntersectsWith(cr), label + " track disjoint from card slot " + s);
        }
        Check(a.Contains(lb), label + " shelf inside working area");
        if (vertical) {
            Check(track.Height > track.Width && thumb.Height < track.Height && thumb.Height >= 4,
                label + " vertical scrollbar proportions");
        } else {
            Check(track.Width > track.Height && thumb.Width < track.Width && thumb.Width >= 4,
                label + " horizontal scrollbar proportions");
        }
        Check((bool)Run("ContainsShelfPoint", RectCenter(track)) && (bool)Run("ContainsShelfPoint", RectCenter(thumb)),
            label + " scrollbar centers pass ContainsShelfPoint");
    }

    static void VerifyVisibleSlotMapping(bool musicPinned, int expectedFirst, string label) {
        int count = Prop("CardCount");
        int fileStart = musicPinned ? 1 : 0;
        if (musicPinned) {
            Rectangle mc = (Rectangle)Run("CardRect", 0);
            Check((int)Run("Hit", RectCenter(mc)) == -1, label + " slot 0 stays pinned music");
        }
        for (int slot = fileStart; slot < count; slot++) {
            Rectangle cr = (Rectangle)Run("CardRect", slot);
            int expectedFile = expectedFirst + (slot - fileStart);
            Check((int)Run("Hit", RectCenter(cr)) == expectedFile,
                label + " slot " + slot + " hits file " + expectedFile);
        }
    }

    static void VerifyScrollbarNavigation(Rectangle a, bool vertical, bool musicPinned, int maxFirst, string label) {
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Run("Expand", true);
        Check((int)Get("first") == 0, label + " starts at first=0");
        VerifyScrollbarLayout(a, vertical, label);

        Rectangle lb0 = LiveBounds();
        Rectangle track = ScrollTrack();
        Rectangle thumb0 = ScrollThumb();
        int firstFileSlot = musicPinned ? 1 : 0;
        Rectangle cardSlot0 = (Rectangle)Run("CardRect", firstFileSlot);
        Point cardMarginPt = new Point(cardSlot0.X + 4, cardSlot0.Y + 4);
        AssertWheelNeverChangesFirst(label + " at first=0", RectCenter(track), cardMarginPt);

        // Drag thumb from start through midpoint to maxFirst (+ overshoot), then release outside track
        Point thumbStart = RectCenter(thumb0);
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, thumbStart.X, thumbStart.Y, 0));
        Check(LiveBounds() == lb0 && (bool)Get("expanded") && !AnimEnabled() &&
              Get("mode").ToString() != "File" && Get("mode").ToString() != "Moving",
            label + " thumb press stays stationary without file/move mode");

        Rectangle thumbMid = thumb0;
        if (maxFirst >= 2) {
            Point midPt = TrackPointAt(track, vertical, 0.5);
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, midPt.X, midPt.Y, 0));
            int firstMid = (int)Get("first");
            thumbMid = ScrollThumb();
            Check(firstMid > 0 && firstMid <= maxFirst, label + " thumb mid drag advances first (" + firstMid + ")");
            Check(AxisStart(thumbMid, vertical) > AxisStart(thumb0, vertical) && track.Contains(thumbMid),
                label + " thumb mid drag advances thumb inside track");
            Check(LiveBounds() == lb0 && (bool)Get("expanded") && !AnimEnabled(), label + " thumb mid drag keeps shelf open");
        }

        Point endDragPt = TrackPointAt(track, vertical, 1.0);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, endDragPt.X, endDragPt.Y, 0));
        Point overEndPt = TrackOvershootPoint(track, vertical, 16);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, overEndPt.X, overEndPt.Y, 0));
        int firstEnd = (int)Get("first");
        Rectangle thumbEnd = ScrollThumb();
        Check(firstEnd == maxFirst && track.Contains(thumbEnd) && AxisStart(thumbEnd, vertical) >= AxisStart(thumbMid, vertical),
            label + " thumb end drag clamps at maxFirst=" + maxFirst);
        VerifyVisibleSlotMapping(musicPinned, maxFirst, label + " at maxFirst");
        AssertWheelNeverChangesFirst(label + " at maxFirst", RectCenter(track), cardMarginPt);

        Point releaseOut = PointOutsideTrack(track, lb0);
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, releaseOut.X, releaseOut.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, thumbStart.X, thumbStart.Y, 0));
        Check((int)Get("first") == maxFirst && Get("mode").ToString() == "Idle",
            label + " release ends thumb drag and ignores unpressed move");

        // Track click backward from maxFirst
        Rectangle thumbAtMax = ScrollThumb();
        Point nearClick = TrackStartClickPoint(track, vertical);
        Check(track.Contains(nearClick) && !thumbAtMax.Contains(nearClick), label + " near track click is outside thumb");
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, nearClick.X, nearClick.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, nearClick.X, nearClick.Y, 0));
        int firstAfterBackClick = (int)Get("first");
        Check(firstAfterBackClick < maxFirst && firstAfterBackClick >= 0,
            label + " near track click scrolls backward (" + firstAfterBackClick + ")");
        Check(AxisStart(ScrollThumb(), vertical) < AxisStart(thumbAtMax, vertical),
            label + " near track click moves thumb toward start");
        Check(LiveBounds() == lb0 && (bool)Get("expanded") && !AnimEnabled(), label + " near track click keeps shelf open");

        // Drag thumb back to 0 (with negative overshoot) and release
        Point curThumbCenter = RectCenter(ScrollThumb());
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, curThumbCenter.X, curThumbCenter.Y, 0));
        Point startDragPt = TrackPointAt(track, vertical, 0.0);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, startDragPt.X, startDragPt.Y, 0));
        Point overStartPt = TrackOvershootPoint(track, vertical, -16);
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, overStartPt.X, overStartPt.Y, 0));
        Check((int)Get("first") == 0 && track.Contains(ScrollThumb()), label + " drag back clamps at first=0");
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, releaseOut.X, releaseOut.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, endDragPt.X, endDragPt.Y, 0));
        Check((int)Get("first") == 0 && Get("mode").ToString() == "Idle", label + " drag-back release stays at 0");

        // Track click forward from 0 and release
        Rectangle thumbReset = ScrollThumb();
        Point farClick = TrackEndClickPoint(track, vertical);
        Check(track.Contains(farClick) && !thumbReset.Contains(farClick), label + " far track click is outside thumb");
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, farClick.X, farClick.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, farClick.X, farClick.Y, 0));
        int firstAfterFwdClick = (int)Get("first");
        Check(firstAfterFwdClick > 0 && firstAfterFwdClick <= maxFirst,
            label + " far track click scrolls forward (" + firstAfterFwdClick + ")");
        Check(AxisStart(ScrollThumb(), vertical) > AxisStart(thumbReset, vertical),
            label + " far track click moves thumb toward end");
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, nearClick.X, nearClick.Y, 0));
        Check((int)Get("first") == firstAfterFwdClick && Get("mode").ToString() == "Idle",
            label + " far track click release stays idle");
        VerifyVisibleSlotMapping(musicPinned, firstAfterFwdClick, label + " after forward click");

        // Return to first=0 via thumb drag
        Point fwdThumbCenter = RectCenter(ScrollThumb());
        Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, fwdThumbCenter.X, fwdThumbCenter.Y, 0));
        Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, startDragPt.X, startDragPt.Y, 0));
        Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, startDragPt.X, startDragPt.Y, 0));
        Check((int)Get("first") == 0 && Get("mode").ToString() == "Idle", label + " reset to first=0");
    }

    static bool SendCmdKey(Keys key) {
        Message msg = Message.Create(f.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
        object[] args = new object[] { msg, key };
        return (bool)t.GetMethod("ProcessCmdKey", flags).Invoke(f, args);
    }

    static bool SendCmdKeyRepeat(Keys key) {
        Message msg = Message.Create(f.Handle, 0x0100, (IntPtr)key, new IntPtr(0x40000001));
        object[] args = new object[] { msg, key };
        return (bool)t.GetMethod("ProcessCmdKey", flags).Invoke(f, args);
    }

    static void SendHotkeyMsg(int id) {
        Message msg = Message.Create(f.Handle, 0x0312, (IntPtr)id, IntPtr.Zero);
        object[] args = new object[] { msg };
        t.GetMethod("WndProc", flags).Invoke(f, args);
    }

    static bool HotkeyRegistered(string slotField) {
        object slot = Get(slotField);
        return (bool)slot.GetType().GetField("Registered", BindingFlags.Instance | BindingFlags.Public).GetValue(slot);
    }

    static bool TryProbeRegisterHotkey(IntPtr probeHwnd, int id, uint modifiers, uint vk) {
        if (!RegisterHotKey(probeHwnd, id, modifiers, vk))
            return false;
        UnregisterHotKey(probeHwnd, id);
        return true;
    }

    static bool TryProbeRegisterDeleteHotkey(IntPtr probeHwnd) {
        const uint modNoRepeat = 0x4000;
        return TryProbeRegisterHotkey(probeHwnd, 0x7777, modNoRepeat, (uint)Keys.Delete);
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
        Set("mouseButtonsProvider", (Func<MouseButtons>)(() => MouseButtons.None));
        f.Show();
        Application.DoEvents();
    }

    [STAThread] static void Main() {
        Application.EnableVisualStyles();
        Environment.SetEnvironmentVariable("FILEBANK_NO_REAL_MUSIC", "1");
        FieldInfo disableMusicField = t.GetField("disableRealMusic", BindingFlags.Static | BindingFlags.NonPublic);
        if (disableMusicField != null) disableMusicField.SetValue(null, true);
        Environment.SetEnvironmentVariable("FILEBANK_NO_REAL_CODEX_WATCHER", "1");
        FieldInfo disableWatcherField = t.GetField("disableRealCodexWatcher", BindingFlags.Static | BindingFlags.NonPublic);
        if (disableWatcherField != null) disableWatcherField.SetValue(null, true);
        string root = Path.GetFullPath(@"work\ui" + Guid.NewGuid().ToString("N"));
        Open(root);
        Check(Get("music") == null, "Tests isolated from real Apple Music");
        Check(Get("codexWatcher") == null, "Tests isolated from real Codex completion watcher");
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

        // 16-item import & scrollbar / wheel regression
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

        VerifyScrollbarLayout(a, true, "16-item right edge");
        Rectangle card0Init = (Rectangle)Run("CardRect", 0);
        AssertWheelNeverChangesFirst("16-item first=0", new Point(40, 80), RectCenter(card0Init), RectCenter(ScrollTrack()));
        VerifyScrollbarNavigation(a, true, false, 13, "16-item right edge");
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
        Run("Expand", true);
        lb = LiveBounds();
        Rectangle gripTrack = ScrollTrack();
        int gripY = gripTrack.IsEmpty ? 8 : Math.Max(4, Math.Min(10, gripTrack.Top / 3));
        Point gripGrab = new Point(lb.Width - 6, gripY);
        Check(gripTrack.IsEmpty || !gripTrack.Contains(gripGrab), "Grip grab outside scroll track (" + gripGrab + ")");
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

        // Picture thumbnail + multi-level inward zoom + dismissal + wheel never scrolls + Ctrl-drag text-only guard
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

        // Ensure picture file is visible in a visible slot, preferring first=1 when imgIdx is 1..3 so both +/- wheel would be in bounds
        if (imgIdx >= 1 && imgIdx <= 3) {
            Set("first", 1);
            Run("PresentFrame");
        } else if (imgIdx > 3) {
            Set("first", Math.Max(0, imgIdx - 2));
            Run("PresentFrame");
        }

        // Wait for off-UI real thumbnail bitmap to populate cache for the picture item
        PumpUntil(() => {
            Bitmap cached = (Bitmap)Run("GetCachedIcon", picFiles[imgIdx]);
            return cached != null && (cached.Width > 38 || cached.Height > 44 || cached.GetPixel(cached.Width / 2, cached.Height / 2).A > 0);
        }, 2000);
        Pump(150);

        // Refresh programmatic linger after thumbnail setup wait so shelf stays open for wheel/zoom tests
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Run("Expand", true);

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

        // 1) Wheel NEVER changes first even when zooming is closed (downward wheel over picture icon does neither)
        int firstBefore = (int)Get("first");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -60));
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -60));
        Form pzBeforeZoom = GetZoomForm();
        Check((int)Get("first") == firstBefore && (pzBeforeZoom == null || !(bool)ZoomProp(pzBeforeZoom, "IsOpen")),
            "Wheel down when closed never changes first and does not open zoom (" + firstBefore + ")");

        // 2) Wheel up over picture icon opens level 1 without changing first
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
        Check((int)ZoomProp(pz, "Level") == 3 && (int)Get("first") == stableFirst, "Third wheel up reaches level 3 without scrolling");
        PumpUntil(() => !(bool)ZoomProp(pz, "IsAnimating"), 1000);
        Rectangle pz3 = LiveFormBounds(pz);
        Check(pz3.Width > pz2.Width && pz3.Height > pz2.Height && a.Contains(pz3) && pz3.Right <= lb.Left,
            "Level 3 preview enlarges further (" + pz3 + ")");
        double aspect3 = (double)(pz3.Width - 20) / Math.Max(1, pz3.Height - 20);
        Check(Math.Abs(aspect3 - (320.0 / 180.0)) < 0.08, "Level 3 preview preserves aspect ratio (" + aspect3.ToString("F2") + ")");

        SnapZoomComposite("picture-zoom", pz);

        // 4) Downward wheel reduces then dismisses without changing first on or after dismissing notch
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check((int)ZoomProp(pz, "Level") == 2 && (int)Get("first") == stableFirst, "Wheel down reduces level 3 -> 2");
        PumpUntil(() => !(bool)ZoomProp(pz, "IsAnimating"), 1000);
        Rectangle pzBack2 = LiveFormBounds(pz);
        Check(pzBack2.Width < pz3.Width && pzBack2.Height < pz3.Height, "Reduced preview shrinks smoothly (" + pzBack2 + ")");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check((int)ZoomProp(pz, "Level") == 1 && (int)Get("first") == stableFirst, "Wheel down reduces level 2 -> 1");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check(!(bool)ZoomProp(pz, "IsOpen") && !pz.Visible && (int)Get("first") == stableFirst, "Wheel down at level 1 dismisses without scrolling");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, imgIconPt.X, imgIconPt.Y, -120));
        Check(!(bool)ZoomProp(pz, "IsOpen") && (int)Get("first") == stableFirst, "Extra wheel down after dismissal keeps first unchanged");

        // 5) Wheel never changes first on labels, margins, non-images, or scrollbar
        Run("Expand", true);
        PumpUntil(() => !AnimEnabled(), 500);
        Run("Expand", true);
        Set("first", 1);
        Run("PresentFrame");
        imgSlot = imgIdx - 1;
        if (imgSlot >= 0 && imgSlot < Prop("CardCount")) {
            Rectangle rc = (Rectangle)Run("CardRect", imgSlot);
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + rc.Width / 2, rc.Y + 92, 120));
            Check((int)Get("first") == 1 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel up on card label never changes first or opens zoom");
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + rc.Width / 2, rc.Y + 92, -120));
            Check((int)Get("first") == 1 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel down on card label never changes first");

            rc = (Rectangle)Run("CardRect", imgIdx - 1);
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + 6, rc.Y + 40, 120));
            Check((int)Get("first") == 1 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel up on card margin never changes first or opens zoom");
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, rc.X + 6, rc.Y + 40, -120));
            Check((int)Get("first") == 1 && !(bool)ZoomProp(pz, "IsOpen"), "Wheel down on card margin never changes first");
        }
        for (int s = 0; s < Prop("CardCount"); s++) {
            int fIdx = (int)Get("first") + s;
            if (!((bool)StaticRun("IsPictureFile", picFiles[fIdx]))) {
                Rectangle nrc = (Rectangle)Run("CardRect", s);
                AssertWheelNeverChangesFirst("Non-image icon", new Point(nrc.X + nrc.Width / 2, nrc.Y + 45));
                Check(!(bool)ZoomProp(pz, "IsOpen"), "Wheel on non-image icon never opens zoom");
                break;
            }
        }
        AssertWheelNeverChangesFirst("Picture bank scrollbar track", RectCenter(ScrollTrack()));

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

        // Export drag selection (.txt default plain-text, Shift file, Ctrl strict text, .fbnote never file) & OnQueryContinueDrag guard
        Type dropType = asm.GetType("ConfirmedDropData");
        MethodInfo createTextOnly = dropType.GetMethod("CreateTextOnly", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Check(createTextOnly != null, "ConfirmedDropData.CreateTextOnly exists");
        var txtObj = createTextOnly.Invoke(null, new object[] { picFiles[txtIdx].FullName }) as DataObject;
        Check(txtObj != null && txtObj.GetDataPresent(DataFormats.UnicodeText) && txtObj.GetDataPresent(DataFormats.Text) &&
              !txtObj.GetDataPresent(DataFormats.FileDrop) && !txtObj.GetDataPresent("System.String"),
            "CreateTextOnly provides plain Unicode/ANSI text without FileDrop or System.String");
        var missingObj = createTextOnly.Invoke(null, new object[] { Path.Combine(picRoot, "missing.txt") }) as DataObject;
        Check(missingObj == null, "CreateTextOnly returns null when unavailable");

        MethodInfo createExportDragData = t.GetMethod("CreateExportDragData", BindingFlags.Static | BindingFlags.NonPublic);
        Check(createExportDragData != null, "Shelf.CreateExportDragData exists");

        // Default readable .txt offers ONLY plain text (no FileDrop, no System.String)
        object[] defaultTxtArgs = new object[] { picFiles[txtIdx], Keys.None, null, false, false };
        var defaultTxtResult = createExportDragData.Invoke(null, defaultTxtArgs) as DataObject;
        Check(defaultTxtResult != null && defaultTxtArgs[2] == null && (bool)defaultTxtArgs[3] && !(bool)defaultTxtArgs[4] &&
              defaultTxtResult.GetDataPresent(DataFormats.UnicodeText) && !defaultTxtResult.GetDataPresent(DataFormats.FileDrop) &&
              !defaultTxtResult.GetDataPresent("System.String"),
            "Default drag on readable .txt uses text-only DataObject without FileDrop or System.String");

        // Shift+drag .txt offers file (ConfirmedDropData with FileDrop)
        object[] shiftTxtArgs = new object[] { picFiles[txtIdx], Keys.Shift, null, false, false };
        var shiftTxtResult = createExportDragData.Invoke(null, shiftTxtArgs) as DataObject;
        Check(shiftTxtResult != null && shiftTxtArgs[2] != null && !(bool)shiftTxtArgs[3] && !(bool)shiftTxtArgs[4] &&
              shiftTxtResult.GetDataPresent(DataFormats.FileDrop),
            "Shift+drag on .txt offers ConfirmedDropData file export");

        // Ctrl+drag on valid .txt uses text-only DataObject
        object[] ctrlValidArgs = new object[] { picFiles[txtIdx], Keys.Control, null, false, false };
        var ctrlValidResult = createExportDragData.Invoke(null, ctrlValidArgs) as DataObject;
        Check(ctrlValidResult != null && ctrlValidArgs[2] == null && (bool)ctrlValidArgs[3] && !(bool)ctrlValidArgs[4] &&
              ctrlValidResult.GetDataPresent(DataFormats.UnicodeText) && !ctrlValidResult.GetDataPresent(DataFormats.FileDrop),
            "Ctrl+drag on valid .txt uses text-only DataObject");

        // Oversized/binary .txt: default falls back to file, Ctrl blocks without FileDrop fallback
        string oversizedTxt = Path.Combine(picSrcDir, "oversized.txt");
        File.WriteAllText(oversizedTxt, new string('A', (1024 * 1024) + 64));
        object[] ctrlBlockedArgs = new object[] { new FileInfo(oversizedTxt), Keys.Control, null, false, false };
        object blockedResult = createExportDragData.Invoke(null, ctrlBlockedArgs);
        Check(blockedResult == null && ctrlBlockedArgs[2] == null && !(bool)ctrlBlockedArgs[3] && (bool)ctrlBlockedArgs[4],
            "Ctrl+drag on >1MiB .txt cancels explicitly with no FileDrop fallback");

        object[] ctrlShiftBlockedArgs = new object[] { new FileInfo(oversizedTxt), Keys.Control | Keys.Shift, null, false, false };
        object ctrlShiftBlockedResult = createExportDragData.Invoke(null, ctrlShiftBlockedArgs);
        Check(ctrlShiftBlockedResult == null && ctrlShiftBlockedArgs[2] == null && !(bool)ctrlShiftBlockedArgs[3] && (bool)ctrlShiftBlockedArgs[4],
            "Ctrl+Shift+drag on >1MiB .txt cancels explicitly with no FileDrop fallback");

        object[] normalFallbackArgs = new object[] { new FileInfo(oversizedTxt), Keys.None, null, false, false };
        object normalResult = createExportDragData.Invoke(null, normalFallbackArgs);
        Check(normalResult is DataObject && normalFallbackArgs[2] != null && !(bool)normalFallbackArgs[3] && !(bool)normalFallbackArgs[4],
            "Default drag on >1MiB .txt falls back to ConfirmedDropData file export");

        // .fbnote (including >1MiB): default, Ctrl, and Shift offer ONLY plain text and NEVER export as file
        string largeNote = Path.Combine(picSrcDir, "large-note.fbnote");
        File.WriteAllText(largeNote, new string('N', (1024 * 1024) + 2048), System.Text.Encoding.UTF8);
        object[] noteDefaultArgs = new object[] { new FileInfo(largeNote), Keys.None, null, false, false };
        var noteDefaultResult = createExportDragData.Invoke(null, noteDefaultArgs) as DataObject;
        Check(noteDefaultResult != null && noteDefaultArgs[2] == null && (bool)noteDefaultArgs[3] && !(bool)noteDefaultArgs[4] &&
              noteDefaultResult.GetDataPresent(DataFormats.UnicodeText) && !noteDefaultResult.GetDataPresent(DataFormats.FileDrop) &&
              !noteDefaultResult.GetDataPresent("System.String"),
            "Default drag on >1MiB .fbnote offers text-only DataObject without FileDrop");

        object[] noteShiftArgs = new object[] { new FileInfo(largeNote), Keys.Shift, null, false, false };
        var noteShiftResult = createExportDragData.Invoke(null, noteShiftArgs) as DataObject;
        Check(noteShiftResult != null && noteShiftArgs[2] == null && (bool)noteShiftArgs[3] && !(bool)noteShiftArgs[4] &&
              !noteShiftResult.GetDataPresent(DataFormats.FileDrop),
            "Shift+drag on .fbnote never exports as file");

        string badNote = Path.Combine(picSrcDir, "bad-note.fbnote");
        File.WriteAllBytes(badNote, new byte[] { 0xC3, 0x28, 0x80, 0xFF });
        object[] badNoteArgs = new object[] { new FileInfo(badNote), Keys.Shift, null, false, false };
        object badNoteResult = createExportDragData.Invoke(null, badNoteArgs);
        Check(badNoteResult == null && badNoteArgs[2] == null && !(bool)badNoteArgs[3] && (bool)badNoteArgs[4],
            "Unreadable/invalid .fbnote blocks drag instead of exporting as file");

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

        // Delete key on hover of actual visible card (unactivated hotkey + focused ProcessCmdKey, safety & cleanup)
        string delRoot = Path.GetFullPath(@"work\del" + Guid.NewGuid().ToString("N"));
        string delOrigDir = Directory.CreateDirectory(Path.Combine(delRoot, "orig")).FullName;
        string origA = Path.Combine(delOrigDir, "alpha.txt");
        string origB = Path.Combine(delOrigDir, "bravo.txt");
        string origC = Path.Combine(delOrigDir, "charlie.txt");
        string origD = Path.Combine(delOrigDir, "delta.txt");
        File.WriteAllText(origA, "Original A");
        File.WriteAllText(origB, "Original B");
        File.WriteAllText(origC, "Original C");
        File.WriteAllText(origD, "Original D");

        Open(delRoot);
        try {
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            var delDrop = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { origA, origB, origC, origD }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", delDrop);
            Run("OnDragDrop", delDrop);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 4, 3000);
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            FileSystemInfo[] delFiles = (FileSystemInfo[])Get("files");
            Check(delFiles.Length == 4 && Prop("CardCount") == 3, "Delete test imported 4 items");

            const int deleteHotkeyId = 0x4643;
            const int wmActivateApp = 0x001C;
            const uint modControl = 0x0002;
            const uint modNoRepeat = 0x4000;
            Point virtualCursor = Point.Empty;
            Set("cursorPositionProvider", (Func<Point>)(() => virtualCursor));

            using (var probeWin = new Form()) {
                probeWin.FormBorderStyle = FormBorderStyle.None;
                probeWin.ShowInTaskbar = false;
                probeWin.StartPosition = FormStartPosition.Manual;
                probeWin.Bounds = new Rectangle(-10000, -10000, 10, 10);
                probeWin.Show();
                Application.DoEvents();
                bool canOwnOsDeleteHotkey = TryProbeRegisterDeleteHotkey(probeWin.Handle);
                bool canOwnOsPasteHotkey = TryProbeRegisterHotkey(probeWin.Handle, 0x7778, modControl | modNoRepeat, (uint)Keys.V);

                // Hover card slot 1 without activation
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Run("Expand", true);
                SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                Rectangle card1 = (Rectangle)Run("CardRect", 1);
                Point card1Client = new Point(card1.X + card1.Width / 2, card1.Y + card1.Height / 2);
                lb = LiveBounds();
                virtualCursor = new Point(lb.X + card1Client.X, lb.Y + card1Client.Y);
                bool shelfUncoveredAtCursor = WindowAtScreen(virtualCursor) == f.Handle;
                Run("OnMouseEnter", EventArgs.Empty);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, card1Client.X, card1Client.Y, 0));
                Check(!f.ContainsFocus && (int)Get("hover") == 1, "Unactivated card 1 hovered");
                if (shelfUncoveredAtCursor && canOwnOsDeleteHotkey) {
                    Check(HotkeyRegistered("deleteHotkey"),
                        "Delete hotkey registered on hovered visible card without activation");
                    Check(!TryProbeRegisterDeleteHotkey(probeWin.Handle),
                        "OS Delete hotkey actively held by unactivated shelf while hovering visible card");
                }
                if (shelfUncoveredAtCursor && canOwnOsPasteHotkey) {
                    Check(HotkeyRegistered("pasteHotkey"),
                        "Paste hotkey registered on hovered visible card without activation");
                }

                // Trigger unactivated WM_HOTKEY Delete: removes only hovered bank item, never original, no dialog
                string removedBankPath = delFiles[1].FullName;
                string keptBankPath0 = delFiles[0].FullName;
                string keptBankPath2 = delFiles[2].FullName;
                string keptBankPath3 = delFiles[3].FullName;
                SendHotkeyMsg(deleteHotkeyId);
                FileSystemInfo[] afterDel1 = (FileSystemInfo[])Get("files");
                Check(afterDel1.Length == 3 && !File.Exists(removedBankPath),
                    "Unactivated Delete removes hovered bank item immediately without dialog");
                Check(File.Exists(keptBankPath0) && File.Exists(keptBankPath2) && File.Exists(keptBankPath3),
                    "Unactivated Delete leaves other bank items intact");
                Check(File.Exists(origA) && File.Exists(origB) && File.Exists(origC) && File.Exists(origD) &&
                      File.ReadAllText(origB) == "Original B",
                    "Delete never removes or alters original source file");
                Check((int)Get("hover") == -1 && !HotkeyRegistered("deleteHotkey"),
                    "Hover clears and Delete hotkey unregisters immediately after deletion");
                if (canOwnOsDeleteHotkey) {
                    Check(TryProbeRegisterDeleteHotkey(probeWin.Handle),
                        "OS Delete hotkey released immediately after card deletion");
                }

                // Stationary cursor at same slot does not delete next card via WM_HOTKEY or repeat ProcessCmdKey
                SendHotkeyMsg(deleteHotkeyId);
                Check(!SendCmdKeyRepeat(Keys.Delete) || ((FileSystemInfo[])Get("files")).Length == 3,
                    "Stationary Delete and key repeat do not delete next card");
                Check(((FileSystemInfo[])Get("files")).Length == 3,
                    "Next card that slid into slot is not deleted without re-hovering");

                // Moving pointer onto next card re-arms hover and allows Delete via ProcessCmdKey (not selected)
                Rectangle card1Next = (Rectangle)Run("CardRect", 1);
                Point card1NextClient = new Point(card1Next.X + card1Next.Width / 2, card1Next.Y + card1Next.Height / 2);
                virtualCursor = new Point(LiveBounds().X + card1NextClient.X, LiveBounds().Y + card1NextClient.Y);
                Set("selected", 0);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, card1NextClient.X, card1NextClient.Y, 0));
                Check((int)Get("hover") == 1 && (int)Get("selected") == 0, "Re-hovering next card updates hover independently of selected");
                Check(SendCmdKeyRepeat(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 3,
                    "Key-repeat Delete message does not delete hovered card");
                string secondRemovedPath = ((FileSystemInfo[])Get("files"))[1].FullName;
                Check(SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2 && !File.Exists(secondRemovedPath),
                    "Fresh ProcessCmdKey Delete removes hovered card (not selected) without dialog");
                Check(File.Exists(((FileSystemInfo[])Get("files"))[0].FullName),
                    "Selected non-hovered card remains intact");

                // Outside cards (rail, margin, outside shelf) and covered window never register or delete
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Run("Expand", true);
                lb = LiveBounds();
                Point railPt = new Point(lb.Width - 6, lb.Height / 2);
                virtualCursor = new Point(lb.X + railPt.X, lb.Y + railPt.Y);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, railPt.X, railPt.Y, 0));
                Check((int)Get("hover") == -1 && !HotkeyRegistered("deleteHotkey"),
                    "Rail hover does not register Delete hotkey");
                if (WindowAtScreen(virtualCursor) == f.Handle && canOwnOsPasteHotkey)
                    Check(HotkeyRegistered("pasteHotkey"), "Rail hover still permits Paste hotkey");
                SendHotkeyMsg(deleteHotkeyId);
                Check(!SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "Delete on rail does not remove items or interfere");

                Point marginPt = new Point(4, 4);
                virtualCursor = new Point(lb.X + marginPt.X, lb.Y + marginPt.Y);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, marginPt.X, marginPt.Y, 0));
                Check((int)Get("hover") == -1 && !HotkeyRegistered("deleteHotkey"),
                    "Margin hover outside cards does not register Delete hotkey");
                SendHotkeyMsg(deleteHotkeyId);
                Check(!SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "Delete on margin does not remove items or interfere");

                // Hover card 0 again, then test occlusion by another window
                Rectangle delCard0 = (Rectangle)Run("CardRect", 0);
                Point delCard0Client = new Point(delCard0.X + delCard0.Width / 2, delCard0.Y + delCard0.Height / 2);
                virtualCursor = new Point(lb.X + delCard0Client.X, lb.Y + delCard0Client.Y);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, delCard0Client.X, delCard0Client.Y, 0));
                Check((int)Get("hover") == 0, "Hover card 0 restored");

                using (var cover = new BackdropForm()) {
                    cover.FormBorderStyle = FormBorderStyle.None;
                    cover.ShowInTaskbar = false;
                    cover.StartPosition = FormStartPosition.Manual;
                    cover.Bounds = new Rectangle(virtualCursor.X - 40, virtualCursor.Y - 40, 80, 80);
                    cover.TopMost = true;
                    cover.Show();
                    SetWindowPos(cover.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    SetWindowPos(f.Handle, cover.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    Application.DoEvents();
                    Run("SyncHotkeys");
                    Check(!HotkeyRegistered("deleteHotkey"),
                        "Occluded card under another window unregisters Delete hotkey");
                    SendHotkeyMsg(deleteHotkeyId);
                    Check(((FileSystemInfo[])Get("files")).Length == 2,
                        "WM_HOTKEY does not delete when card is covered by another window");
                    cover.Close();
                }
                SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                Application.DoEvents();
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);

                // Re-sync over uncovered card 0
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, delCard0Client.X, delCard0Client.Y, 0));
                if (canOwnOsDeleteHotkey) Check(HotkeyRegistered("deleteHotkey"), "Uncovered card 0 re-registers Delete hotkey");

                // Drag / Export / Dropping / Menu / In-flight guards
                Type modeType = t.GetNestedType("Mode", BindingFlags.NonPublic);
                Set("mode", Enum.Parse(modeType, "Export"));
                Run("SyncHotkeys");
                Check(!HotkeyRegistered("deleteHotkey") && !SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "No Delete interference during drag export mode");
                Set("mode", Enum.Parse(modeType, "Idle"));

                Set("dropping", true);
                Run("SyncHotkeys");
                Check(!HotkeyRegistered("deleteHotkey") && !SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "No Delete interference during file drop over shelf");
                Set("dropping", false);

                var inFlightSet = (HashSet<string>)Get("inFlight");
                string inFlightPath = ((FileSystemInfo[])Get("files"))[0].FullName;
                inFlightSet.Add(inFlightPath);
                Run("SyncHotkeys");
                Check(!HotkeyRegistered("deleteHotkey") && !SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "No Delete interference for in-flight card");
                inFlightSet.Remove(inFlightPath);

                // Context menu open unregisters hotkeys and blocks Delete; context Remove item preserved
                Run("MenuAt", delCard0Client, 0);
                Application.DoEvents();
                var ctxMenu = (ContextMenuStrip)Get("menu");
                bool hasContextRemove = false;
                foreach (ToolStripItem mi in ctxMenu.Items) {
                    if (mi.Text == "Remove from bank") {
                        hasContextRemove = mi.Enabled;
                        break;
                    }
                }
                Check(ctxMenu.Visible && hasContextRemove, "Context menu Remove from bank preserved");
                Check(!HotkeyRegistered("deleteHotkey") && !HotkeyRegistered("pasteHotkey"),
                    "Open context menu releases Delete and Paste hotkeys");
                SendHotkeyMsg(deleteHotkeyId);
                Check(!SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 2,
                    "Delete blocked while context menu is open");
                ctxMenu.Close();
                Application.DoEvents();
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);

                // Re-hover card 0, verify animation guard and release on OnMouseLeave / WM_ACTIVATEAPP / Collapse / Close
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, delCard0Client.X, delCard0Client.Y, 0));
                if (canOwnOsDeleteHotkey) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey re-registered after menu closed");

                Run("OnMouseLeave", EventArgs.Empty);
                Check((int)Get("hover") == -1 && !HotkeyRegistered("deleteHotkey") && !HotkeyRegistered("pasteHotkey"),
                    "Mouse leave clears hover and releases hotkey registrations");
                if (canOwnOsDeleteHotkey) {
                    Check(TryProbeRegisterDeleteHotkey(probeWin.Handle),
                        "OS Delete hotkey freed on mouse leave");
                }

                // Re-enter and check WM_ACTIVATEAPP(0) deactivation release
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Run("OnMouseEnter", EventArgs.Empty);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, delCard0Client.X, delCard0Client.Y, 0));
                if (canOwnOsDeleteHotkey) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey active before app deactivation");
                Message deactivateMsg = Message.Create(f.Handle, wmActivateApp, IntPtr.Zero, IntPtr.Zero);
                t.GetMethod("WndProc", flags).Invoke(f, new object[] { deactivateMsg });
                Check(!HotkeyRegistered("deleteHotkey") && !HotkeyRegistered("pasteHotkey"),
                    "App deactivation releases hotkey registrations");

                // Re-activate via pointer move (WM_MOUSEMOVE), then collapse and verify mid-animation blocks Delete and releases registration
                Message moveMsg = Message.Create(f.Handle, 0x0200, IntPtr.Zero, MakeLParam(delCard0Client.X, delCard0Client.Y));
                t.GetMethod("WndProc", flags).Invoke(f, new object[] { moveMsg });
                if (canOwnOsDeleteHotkey) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey restored on pointer activity");
                Run("Expand", false);
                Check(AnimEnabled() && !HotkeyRegistered("deleteHotkey") && !SendCmdKey(Keys.Delete),
                    "Collapse releases registrations and mid-animation blocks Delete");
                PumpUntil(() => !AnimEnabled(), 400);
                Check(((FileSystemInfo[])Get("files")).Length == 2, "Collapse animation preserved remaining items");

                // Re-expand and close form while Delete hotkey is registered: verifies Dispose/Close releases OS registration
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Rectangle card0Final = (Rectangle)Run("CardRect", 0);
                Point card0FinalClient = new Point(card0Final.X + card0Final.Width / 2, card0Final.Y + card0Final.Height / 2);
                virtualCursor = new Point(LiveBounds().X + card0FinalClient.X, LiveBounds().Y + card0FinalClient.Y);
                Run("OnMouseEnter", EventArgs.Empty);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, card0FinalClient.X, card0FinalClient.Y, 0));
                if (canOwnOsDeleteHotkey) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey armed before form close");
                f.Close();
                if (canOwnOsDeleteHotkey) {
                    Check(TryProbeRegisterDeleteHotkey(probeWin.Handle),
                        "Form close releases OS Delete hotkey registration");
                }
            }
        } finally {
            if (f != null && !f.IsDisposed) f.Close();
        }

        RunMusicSimulationTests(a);
        RunScrollbarTests(a);
        RunUsageMonitorTests(a);
        RunUsageMonitorPositionTests(a);
        RunCompletionNotificationTests(a);
        RunCompletionBubbleIntegrationAndVisibilityTests(a);
    }

    static void RunMusicSimulationTests(Rectangle a) {
        string musicRoot = Path.GetFullPath(@"work\music" + Guid.NewGuid().ToString("N"));
        string srcDir = Directory.CreateDirectory(Path.Combine(musicRoot, "src")).FullName;
        string imgPath = Path.Combine(srcDir, "cover-sample.png");
        using (var img = new Bitmap(160, 160, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(img)) {
                g.Clear(Color.FromArgb(40, 120, 210));
            }
            img.Save(imgPath, ImageFormat.Png);
        }
        string f1 = Path.Combine(srcDir, "track-one.txt");
        string f2 = Path.Combine(srcDir, "track-two.txt");
        string f3 = Path.Combine(srcDir, "track-three.txt");
        File.WriteAllText(f1, "One");
        File.WriteAllText(f2, "Two");
        File.WriteAllText(f3, "Three");

        Open(musicRoot);
        try {
            Check(Get("music") == null, "Music simulation tests isolated from real Apple Music");
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            var musicTimer = (System.Windows.Forms.Timer)Get("musicTimer");

            // 1) Empty bank with music.Available == true pins slot 0 (124x134)
            Set("simulatedMusicAvailable", true);
            Set("simulatedMusicPlaying", true);
            Run("SyncMusicState");
            Rectangle lb = LiveBounds();
            Check(Prop("CardCount") == 1 && Prop("FileSlots") == 0, "Empty bank with music pins 1 slot");
            Check(lb.Width == 18 && lb.Height == 160 && !((Rectangle)Get("compactMusicRect")).IsEmpty,
                "Collapsed straight rail preserves 18x160 compact music bounds");
            Check(musicTimer.Enabled && musicTimer.Interval >= 66 && musicTimer.Interval <= 85,
                "Compact playback timer runs at ~12-15Hz (" + musicTimer.Interval + "ms)");

            Set("simulatedMusicPlaying", false);
            Run("SyncMusicState");
            Check(!musicTimer.Enabled, "Compact timer stops when music is paused");

            // Corner rail suppresses compact music & compact timer
            Set("simulatedMusicPlaying", true);
            Run("MoveTo", new Point(a.Right - 1, a.Bottom - 1));
            Run("SyncMusicState");
            Check(((Rectangle)Get("compactMusicRect")).IsEmpty && !musicTimer.Enabled,
                "Corner-wrapped rail disables compact music and timer");

            // Expand empty bank with music on straight right edge
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            lb = LiveBounds();
            Rectangle card0 = (Rectangle)Run("CardRect", 0);
            Rectangle strip = (Rectangle)Get("dragStrip");
            Check(lb.Width == 158 && lb.Height == 150, "Empty bank with music expands to 1-card panel (" + lb.Size + ")");
            Check(card0.Width == 124 && card0.Height == 134 && !card0.IntersectsWith(strip),
                "Music card slot 0 is 124x134 and disjoint from dragStrip");
            Check(musicTimer.Enabled && musicTimer.Interval >= 900 && musicTimer.Interval <= 1100,
                "Expanded playback timer runs at ~1Hz (" + musicTimer.Interval + "ms)");
            Point mCenter = new Point(card0.X + card0.Width / 2, card0.Y + card0.Height / 2);
            Check((int)Run("Hit", mCenter) == -1, "Music card slot 0 does not hit as a file");

            // Consumed music control click prevents margin drag; unconsumed click preserves margin drag
            bool hookCalled = false;
            Set("musicClickHook", (Func<Point, Rectangle, bool>)((pt, rect) => {
                hookCalled = true;
                return rect.Contains(pt);
            }));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, mCenter.X, mCenter.Y, 0));
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, mCenter.X, mCenter.Y + 14, 0));
            Check(hookCalled && Get("mode").ToString() == "Idle",
                "Consumed music control click stays Idle without starting margin drag");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, mCenter.X, mCenter.Y + 14, 0));

            Set("musicClickHook", (Func<Point, Rectangle, bool>)((pt, rect) => false));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, mCenter.X, mCenter.Y, 0));
            Check(Get("mode").ToString() == "Handle", "Unconsumed music card click enters Handle mode for margin drag");
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, mCenter.X, mCenter.Y + 14, 0));
            Check(Get("mode").ToString() == "Moving", "Unconsumed music card drag preserves Moving shelf drag");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, mCenter.X, mCenter.Y + 14, 0));
            PumpUntil(() => !AnimEnabled(), 400);
            Set("musicClickHook", null);

            // All 4 edges fit cleanly with music pinned
            Point[] musicEdges = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1)
            };
            for (int e = 0; e < musicEdges.Length; e++) {
                Run("MoveTo", musicEdges[e]);
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                lb = LiveBounds();
                Rectangle mc = (Rectangle)Run("CardRect", 0);
                Rectangle ds = (Rectangle)Get("dragStrip");
                Check(a.Contains(lb) && mc.Size == new Size(124, 134) && !mc.IntersectsWith(ds),
                    "Music card fits without overlap on edge " + e);
                Run("Expand", false);
                PumpUntil(() => !AnimEnabled(), 400);
            }

            // 2) Files + music: cache invalidation when CardCount stays 3, independent file scroll, delete/zoom guards
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            var drop = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { f1, f2, imgPath, f3 }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", drop);
            Run("OnDragDrop", drop);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 4, 3000);
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Check(Prop("CardCount") == 3 && Prop("FileSlots") == 3, "4 files without music show 3 file slots");

            // Flip music true while CardCount remains 3: layout cache must invalidate
            Set("simulatedMusicAvailable", true);
            Run("SyncMusicState");
            Check(Prop("CardCount") == 3 && Prop("FileSlots") == 2, "4 files with music keep 3 slots with 2 file slots");
            Rectangle c0 = (Rectangle)Run("CardRect", 0);
            Rectangle c1 = (Rectangle)Run("CardRect", 1);
            Rectangle c2 = (Rectangle)Run("CardRect", 2);
            Rectangle dsNow = (Rectangle)Get("dragStrip");
            Check(!c0.IntersectsWith(c1) && !c1.IntersectsWith(c2) && !c0.IntersectsWith(c2) &&
                  !c0.IntersectsWith(dsNow) && !c1.IntersectsWith(dsNow) && !c2.IntersectsWith(dsNow),
                "Music and file cards have zero overlap");
            Point p0 = new Point(c0.X + c0.Width / 2, c0.Y + c0.Height / 2);
            Point p1 = new Point(c1.X + c1.Width / 2, c1.Y + c1.Height / 2);
            Point p2 = new Point(c2.X + c2.Width / 2, c2.Y + c2.Height / 2);
            Check((int)Run("Hit", p0) == -1 && (int)Run("Hit", p1) == 0 && (int)Run("Hit", p2) == 1,
                "Layout cache invalidated at same slot count: slot 0 music, slots 1-2 files 0-1");

            // Scroll files separately via scrollbar after pinned music slot (wheel never scrolls)
            Rectangle musicTrack = ScrollTrack();
            Rectangle musicThumb = ScrollThumb();
            Rectangle musicClientRect = new Rectangle(0, 0, LiveBounds().Width, LiveBounds().Height);
            Check(!musicTrack.IsEmpty && !musicThumb.IsEmpty &&
                  musicClientRect.Contains(musicTrack) && musicTrack.Contains(musicThumb) &&
                  !musicTrack.IntersectsWith(c0) && !musicTrack.IntersectsWith(c1) &&
                  !musicTrack.IntersectsWith(c2),
                "Music pinned overflow displays non-overlapping scrollbar");
            AssertWheelNeverChangesFirst("Music pinned with 4 files", p0, p1, p2, RectCenter(musicTrack));

            Point mThumbStart = RectCenter(musicThumb);
            Point mTrackEnd = TrackPointAt(musicTrack, true, 1.0);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, mThumbStart.X, mThumbStart.Y, 0));
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, mTrackEnd.X, mTrackEnd.Y, 0));
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, mTrackEnd.X, mTrackEnd.Y, 0));
            Check((int)Get("first") == 2 && (int)Run("Hit", p0) == -1 && (int)Run("Hit", p1) == 2 && (int)Run("Hit", p2) == 3,
                "Files scroll via scrollbar independently after pinned music slot up to maxFirst=2");

            // Disabling music clamps first=2 -> maxFirst=1 and invalidates cache back to file slot 0
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Check((int)Get("first") == 1 && (int)Run("Hit", p0) == 1,
                "Music unavailable clamps scroll offset and restores slot 0 to file");

            // Re-enable music at first=0 for Delete & PictureZoom checks
            Set("simulatedMusicAvailable", true);
            Set("first", 0);
            Run("SyncMusicState");
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, p0.X, p0.Y, 0));
            Check((int)Get("hover") == -1 && !HotkeyRegistered("deleteHotkey") && !SendCmdKey(Keys.Delete) &&
                  ((FileSystemInfo[])Get("files")).Length == 4,
                "Hovering music card never deletes files");

            // PictureZoom ignores music card and works on file slot 1/2
            FileSystemInfo[] curFiles = (FileSystemInfo[])Get("files");
            int picIdx = Array.FindIndex(curFiles, x => x.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
            Check(picIdx >= 0, "Sample PNG present in music simulation bank");
            Set("first", 1);
            Run("PresentFrame");
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, p0.X, p0.Y, 120));
            Form pz = GetZoomForm();
            Check((int)Get("first") == 1 && (pz == null || !(bool)ZoomProp(pz, "IsOpen")),
                "Wheel up on music card never changes first and never triggers PictureZoom");
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, p0.X, p0.Y, -120));
            Check((int)Get("first") == 1 && (pz == null || !(bool)ZoomProp(pz, "IsOpen")),
                "Wheel down on music card never changes first and never triggers PictureZoom");

            Set("first", Math.Min(2, picIdx));
            Run("PresentFrame");
            int picSlot = 1 + (picIdx - (int)Get("first"));
            Rectangle picRect = (Rectangle)Run("CardRect", picSlot);
            Point picIconPt = new Point(picRect.X + picRect.Width / 2, picRect.Y + 45);
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, picIconPt.X, picIconPt.Y, 120));
            pz = GetZoomForm();
            Check(pz != null && (bool)ZoomProp(pz, "IsOpen") && (int)Get("first") == Math.Min(2, picIdx),
                "Wheel up on shifted picture card opens PictureZoom without changing first");
            SendCmdKey(Keys.Escape);

            // Delete hovered file in slot 1 keeps music card pinned
            Set("first", 0);
            Run("PresentFrame");
            Point virtualCursor = new Point(LiveBounds().X + p1.X, LiveBounds().Y + p1.Y);
            Set("cursorPositionProvider", (Func<Point>)(() => virtualCursor));
            Run("OnMouseEnter", EventArgs.Empty);
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, p1.X, p1.Y, 0));
            Check((int)Get("hover") == 0 && SendCmdKey(Keys.Delete) && ((FileSystemInfo[])Get("files")).Length == 3 && Prop("CardCount") == 3,
                "Deleting hovered file in slot 1 removes file while keeping music pinned");
            Check(!ScrollTrack().IsEmpty && !ScrollThumb().IsEmpty,
                "3 files with music pinned overflows (FileSlots=2) so scrollbar remains visible");
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty,
                "3 files without music fits (FileSlots=3) so scrollbar disappears");
        } finally {
            if (f != null && !f.IsDisposed) f.Close();
        }
    }

    static void RunScrollbarTests(Rectangle a) {
        string scrollRoot = Path.GetFullPath(@"work\scroll" + Guid.NewGuid().ToString("N"));
        string srcDir = Directory.CreateDirectory(Path.Combine(scrollRoot, "src")).FullName;
        string[] files = new string[8];
        for (int i = 0; i < 7; i++) {
            files[i] = Path.Combine(srcDir, string.Format("item-{0:D2}.txt", i));
            File.WriteAllText(files[i], "Item " + i);
        }
        files[7] = Path.Combine(srcDir, "item-07.png");
        using (var img = new Bitmap(120, 120, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(img)) g.Clear(Color.FromArgb(60, 140, 220));
            img.Save(files[7], ImageFormat.Png);
        }

        Open(scrollRoot);
        try {
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));

            // 1) Overflow-only: empty (collapsed/expanded, with/without music) has empty scrollbar rects
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, "Collapsed empty bank has empty scrollbar rects");
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, "Expanded empty bank has empty scrollbar rects");

            Set("simulatedMusicAvailable", true);
            Run("SyncMusicState");
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, "Expanded empty bank with music has empty scrollbar rects");

            // 2 files + music pinned (FileSlots=2, maxFirst=0) -> no overflow
            var dropTwo = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { files[0], files[1] }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", dropTwo);
            Run("OnDragDrop", dropTwo);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 2, 3000);
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, "2 files with music pinned (no overflow) has empty scrollbar rects");

            // 3 files: no music -> empty; with music -> overflow (maxFirst=1) and navigable; music off -> empty again
            var dropThird = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { files[2] }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", dropThird);
            Run("OnDragDrop", dropThird);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 3, 3000);

            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Check(Prop("FileSlots") == 3 && ScrollTrack().IsEmpty && ScrollThumb().IsEmpty,
                "3 files without music (no overflow) has empty scrollbar rects");

            Set("simulatedMusicAvailable", true);
            Run("SyncMusicState");
            Check(Prop("FileSlots") == 2 && !ScrollTrack().IsEmpty && !ScrollThumb().IsEmpty,
                "3 files with music pinned (overflow=1) exposes scrollbar rects");
            VerifyScrollbarNavigation(a, true, true, 1, "3-file music overflow");

            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty,
                "Disabling music at 3 files removes overflow and clears scrollbar rects");

            // 2) Import remaining 5 files -> 8 total; collapsed always hides scrollbar
            var dropRest = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { files[3], files[4], files[5], files[6], files[7] }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", dropRest);
            Run("OnDragDrop", dropRest);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 8, 3000);
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, "Collapsed 8-file bank hides scrollbar rects");

            // 3) All 4 edges, both without music (maxFirst=5) and with music pinned (maxFirst=6)
            Point[] edgePts = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1)
            };
            string[] edgeNames = { "Left", "Right", "Top", "Bottom" };
            bool[] edgeVertical = { true, true, false, false };

            for (int m = 0; m < 2; m++) {
                bool musicPinned = m == 1;
                Set("simulatedMusicAvailable", musicPinned);
                Run("SyncMusicState");
                int maxFirst = musicPinned ? 6 : 5;

                for (int e = 0; e < edgePts.Length; e++) {
                    Run("MoveTo", edgePts[e]);
                    Run("Expand", true);
                    PumpUntil(() => !AnimEnabled(), 500);

                    string label = edgeNames[e] + (musicPinned ? "+Music" : "");
                    VerifyScrollbarNavigation(a, edgeVertical[e], musicPinned, maxFirst, label);

                    // Card export Mode.File still works after scrollbar drag/click & release
                    int cardSlot = musicPinned ? 1 : 0;
                    Rectangle cr = (Rectangle)Run("CardRect", cardSlot);
                    Point cardCenter = RectCenter(cr);
                    Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, cardCenter.X, cardCenter.Y, 0));
                    Check(Get("mode").ToString() == "File", label + " card press enters File mode after scrollbar use");
                    Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, cardCenter.X, cardCenter.Y, 0));

                    Run("Expand", false);
                    PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
                    Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty, label + " collapsed clears scrollbar rects");
                }
            }

            // 4) Deleting files back down to FileSlots removes scrollbar rects
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Check(!ScrollTrack().IsEmpty && !ScrollThumb().IsEmpty, "8 files right edge has scrollbar before trimming");

            object bankObj = Get("bank");
            MethodInfo removeMethod = bankObj.GetType().GetMethod("Remove", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo refreshFilesMethod = t.GetMethod("RefreshFiles", flags, null, new[] { typeof(bool) }, null);
            Check(removeMethod != null && refreshFilesMethod != null, "Bank.Remove and Shelf.RefreshFiles(bool) methods exist");
            while (((FileSystemInfo[])Get("files")).Length > 3) {
                FileSystemInfo[] cur = (FileSystemInfo[])Get("files");
                removeMethod.Invoke(bankObj, new object[] { cur[cur.Length - 1] });
                refreshFilesMethod.Invoke(f, new object[] { true });
            }
            Check(((FileSystemInfo[])Get("files")).Length == 3 && (int)Get("first") == 0,
                "Trimmed back to 3 files with first=0");
            Check(ScrollTrack().IsEmpty && ScrollThumb().IsEmpty,
                "Trimming overflow back to FileSlots=3 clears scrollbar rects");
        } finally {
            if (f != null && !f.IsDisposed) f.Close();
        }
    }

    static void SendSingleClickScreen(Point screenPt) {
        SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        Rectangle lb = LiveBounds();
        Point client = new Point(screenPt.X - lb.X, screenPt.Y - lb.Y);
        IntPtr lp = MakeLParam(client.X, client.Y);
        MethodInfo wndProc = t.GetMethod("WndProc", flags);
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0201, (IntPtr)1, lp) });
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0202, IntPtr.Zero, lp) });
        Application.DoEvents();
    }

    static void SendDoubleClickScreen(Point screenPt) {
        SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        Rectangle lb1 = LiveBounds();
        Point c1 = new Point(screenPt.X - lb1.X, screenPt.Y - lb1.Y);
        IntPtr lp1 = MakeLParam(c1.X, c1.Y);
        MethodInfo wndProc = t.GetMethod("WndProc", flags);
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0201, (IntPtr)1, lp1) });
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0202, IntPtr.Zero, lp1) });
        Pump(20);
        Rectangle lb2 = LiveBounds();
        Point c2 = new Point(screenPt.X - lb2.X, screenPt.Y - lb2.Y);
        IntPtr lp2 = MakeLParam(c2.X, c2.Y);
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0203, (IntPtr)1, lp2) });
        wndProc.Invoke(f, new object[] { Message.Create(f.Handle, 0x0202, IntPtr.Zero, lp2) });
        Application.DoEvents();
    }

    static Point FindExpandedMarginClientPoint() {
        Rectangle b = (Rectangle)Get("body");
        Rectangle ds = (Rectangle)Get("dragStrip");
        Rectangle st = ScrollTrack();
        Point[] candidates = {
            new Point(b.X + 4, b.Y + b.Height / 2),
            new Point(b.Right - 5, b.Y + b.Height / 2),
            new Point(b.X + b.Width / 2, b.Y + 4),
            new Point(b.X + b.Width / 2, b.Bottom - 5)
        };
        for (int i = 0; i < candidates.Length; i++) {
            Point pt = candidates[i];
            if (!b.Contains(pt) || ds.Contains(pt) || st.Contains(pt)) continue;
            if ((bool)Run("ContainsShelfPoint", pt) && !(bool)Run("RailHit", pt) && (int)Run("Hit", pt) == -1)
                return pt;
        }
        throw new Exception("Could not find expanded margin client point inside " + b);
    }

    static Point FindExpandedHandleClientPoint() {
        Rectangle ds = (Rectangle)Get("dragStrip");
        Rectangle st = ScrollTrack();
        Point[] candidates = {
            new Point(ds.X + ds.Width / 2, ds.Y + 2),
            new Point(ds.X + 2, ds.Y + ds.Height / 2),
            new Point(ds.X + ds.Width / 2, ds.Bottom - 3),
            new Point(ds.Right - 3, ds.Y + ds.Height / 2),
            RectCenter(ds)
        };
        for (int i = 0; i < candidates.Length; i++) {
            Point pt = candidates[i];
            if (!ds.Contains(pt) || st.Contains(pt)) continue;
            if ((bool)Run("ContainsShelfPoint", pt) && (bool)Run("RailHit", pt) && (int)Run("Hit", pt) == -1)
                return pt;
        }
        throw new Exception("Could not find expanded handle client point inside " + ds);
    }

    static Dictionary<string, string> SnapshotBankContents() {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        FileSystemInfo[] items = (FileSystemInfo[])Get("files");
        for (int i = 0; i < items.Length; i++) {
            FileSystemInfo item = items[i];
            if (item is FileInfo && File.Exists(item.FullName))
                map[item.Name] = File.ReadAllText(item.FullName);
        }
        return map;
    }

    static void VerifyBankContentsUnchanged(Dictionary<string, string> expected, string label) {
        FileSystemInfo[] items = (FileSystemInfo[])Get("files");
        Check(items.Length == expected.Count, label + " bank item count preserved (" + items.Length + ")");
        for (int i = 0; i < items.Length; i++) {
            FileSystemInfo item = items[i];
            string expectedText;
            Check(expected.TryGetValue(item.Name, out expectedText), label + " bank item present: " + item.Name);
            Check(File.Exists(item.FullName) && File.ReadAllText(item.FullName) == expectedText,
                label + " bank item contents preserved: " + item.Name);
        }
    }

    static void AssertFakeUsageMonitorOnly(Form panel, List<FakeUsageMonitorForm> created, string label) {
        if (panel == null) return;
        Check(panel is FakeUsageMonitorForm && panel.GetType().Name != "ChatPanel" && created.Contains((FakeUsageMonitorForm)panel),
            label + " uses injected FakeUsageMonitorForm (real ChatPanel never loaded)");
    }

    static void RunUsageMonitorTests(Rectangle a) {
        string codexRoot = Path.GetFullPath(@"work\usagemon" + Guid.NewGuid().ToString("N"));
        string srcDir = Directory.CreateDirectory(Path.Combine(codexRoot, "src")).FullName;
        string txt1 = Path.Combine(srcDir, "alpha.txt");
        string txt2 = Path.Combine(srcDir, "bravo.txt");
        string note1 = Path.Combine(srcDir, "snippet.fbnote");
        string txt3 = Path.Combine(srcDir, "delta.txt");
        File.WriteAllText(txt1, "Alpha content");
        File.WriteAllText(txt2, "Bravo content");
        File.WriteAllText(note1, "Safe note content");
        File.WriteAllText(txt3, "Delta overflow content");

        int factoryCalls = 0;
        var createdPanels = new List<FakeUsageMonitorForm>();
        Point virtualCursor = Point.Empty;

        Open(codexRoot);
        try {
            Check(t.GetField("chatPanel", flags | BindingFlags.Public) != null, "Shelf.chatPanel field exists");
            Check(t.GetProperty("ChatVisible", flags | BindingFlags.Public) != null, "Shelf.ChatVisible property exists");
            Check(t.GetMethod("ToggleChat", flags | BindingFlags.Public) != null, "Shelf.ToggleChat() method exists");
            Check(t.GetField("chatPanelFactory", flags | BindingFlags.Public) != null, "Shelf.chatPanelFactory field exists");

            SetAny("chatPanelFactory", (Func<Form>)(() => {
                factoryCalls++;
                var form = new FakeUsageMonitorForm();
                createdPanels.Add(form);
                return form;
            }));
            Set("cursorPositionProvider", (Func<Point>)(() => virtualCursor));

            Check(GetAny("chatPanel") == null && !BoolProp("ChatVisible") && factoryCalls == 0,
                "Usage monitor starts lazy-uncreated and hidden");

            // 1) ToggleChat(), smooth ~220ms unfurl/reverse without resizing layout, 342x230 bounds, linger immunity, Hide(), and instance reuse
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            RunAny("ToggleChat");
            Application.DoEvents();
            Form panel = GetAny("chatPanel") as Form;
            AssertFakeUsageMonitorOnly(panel, createdPanels, "First ToggleChat");
            Check(factoryCalls == 1 && createdPanels.Count == 1, "chatPanelFactory invoked once");
            Check(BoolProp("ChatVisible") && panel != null && panel.Visible, "ToggleChat opens Usage monitor panel");
            Rectangle panelRect = LiveFormBounds(panel);
            Check(panelRect.Width == Math.Min(342, a.Width) && panelRect.Height == Math.Min(230, a.Height) && a.Contains(panelRect),
                "Usage monitor opens at fixed 342x230 inside working area (" + panelRect + ")");

            // Verify smooth ~220ms unfurl from collapsed island outward without resizing panel layout
            Pump(75);
            double midMonitorOpen = (double)Get("monitorOpenness");
            Form backdrop = Get("monitorBackdrop") as Form;
            Check((bool)Get("monitorAnimActive") && midMonitorOpen > 0.0 && midMonitorOpen < 1.0 &&
                  backdrop != null && backdrop.Visible && LiveFormBounds(panel).Size == panelRect.Size,
                "Unfurl animates smoothly without resizing panel (" + midMonitorOpen.ToString("F2") + ")");
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 1000);
            Check(!(bool)Get("monitorAnimActive") && (double)Get("monitorOpenness") == 1.0 &&
                  createdPanels[0].SizeChangedCount == 0,
                "Unfurl settles at 1.0 with zero panel size changes");

            Pump(550);
            Check(BoolProp("ChatVisible") && panel.Visible,
                "Usage monitor stays visible past shelf linger timer");

            var closeWatch = Stopwatch.StartNew();
            RunAny("ToggleChat");
            Application.DoEvents();
            Check(!BoolProp("ChatVisible") && (bool)Get("monitorAnimActive"),
                "Second ToggleChat starts smooth reverse close");
            Pump(75);
            double midMonitorClose = (double)Get("monitorOpenness");
            Check(midMonitorClose > 0.0 && midMonitorClose < 1.0,
                "Reverse close animates smoothly (" + midMonitorClose.ToString("F2") + ")");
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 1000);
            long closeMs = closeWatch.ElapsedMilliseconds;
            Check(!BoolProp("ChatVisible") && !panel.Visible && !panel.IsDisposed && factoryCalls == 1 &&
                  (backdrop == null || !backdrop.Visible) && createdPanels[0].SizeChangedCount == 0 &&
                  closeMs >= 160 && closeMs <= 600,
                "Second ToggleChat completes reverse close (" + closeMs + "ms) and hides Usage monitor without disposing");

            RunAny("ToggleChat");
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 1000);
            Check(BoolProp("ChatVisible") && panel.Visible && ReferenceEquals(GetAny("chatPanel"), createdPanels[0]) && factoryCalls == 1,
                "Third ToggleChat reuses same FakeUsageMonitorForm instance");

            // Direct Hide() on panel syncs ChatVisible, collapses backdrop, and reopens on first toggle
            panel.Hide();
            Application.DoEvents();
            Check(!BoolProp("ChatVisible") && !panel.Visible && !panel.IsDisposed,
                "Direct panel.Hide() updates ChatVisible to false");
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 1000);
            Check(backdrop == null || !backdrop.Visible, "Backdrop collapses cleanly after direct panel.Hide()");
            RunAny("ToggleChat");
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 1000);
            Check(BoolProp("ChatVisible") && panel.Visible && ReferenceEquals(GetAny("chatPanel"), createdPanels[0]) && factoryCalls == 1,
                "ToggleChat reopens immediately after direct Hide() reusing same panel");
            RunAny("ToggleChat");
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 1000);
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Usage monitor closed before handle tests");

            // 2) Double-click bare handle (collapsed, mid-expansion, expanded) toggles Usage monitor and supports mid-unfurl reversal
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            Point bareCollapsedCenter = RectCenter(LiveBounds());
            virtualCursor = bareCollapsedCenter;

            SendSingleClickScreen(bareCollapsedCenter);
            Check(!BoolProp("ChatVisible") && !panel.Visible && factoryCalls == 1,
                "Single-click bare handle does not open Usage monitor");
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);

            SendDoubleClickScreen(bareCollapsedCenter);
            AssertFakeUsageMonitorOnly(GetAny("chatPanel") as Form, createdPanels, "Bare collapsed handle double-click");
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click bare collapsed handle opens Usage monitor");
            Pump(75);
            // Mid-unfurl double-click smoothly reverses back to closed
            SendDoubleClickScreen(bareCollapsedCenter);
            Check(!BoolProp("ChatVisible") && (bool)Get("monitorAnimActive"),
                "Double-click mid-unfurl starts smooth reverse close");
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible && !panel.IsDisposed && factoryCalls == 1,
                "Second double-click on handle completes hide");

            // Mid-expansion double-click on bare handle
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            Run("Expand", true);
            Pump(45);
            Check(AnimEnabled(), "Bare handle is mid-expansion before double-click");
            SendDoubleClickScreen(bareCollapsedCenter);
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 500);
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click bare handle mid-expansion opens Usage monitor");

            // Shelf stays collapsed while Usage monitor is open; double-click thin rail closes Usage monitor
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Check(!(bool)Get("expanded") && (double)Get("openness") == 0.0,
                "Shelf stays collapsed while Usage monitor is open");
            SendDoubleClickScreen(bareCollapsedCenter);
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible,
                "Double-click thin rail hides Usage monitor");
            virtualCursor = Point.Empty;

            // 3) Panel stays within working area and visually connected across all 4 edges and 4 corners
            Point[] edgeAndCornerPts = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1),
                new Point(a.Left, a.Top),
                new Point(a.Right - 1, a.Top),
                new Point(a.Left, a.Bottom - 1),
                new Point(a.Right - 1, a.Bottom - 1)
            };
            for (int i = 0; i < edgeAndCornerPts.Length; i++) {
                Run("Expand", false);
                PumpUntil(() => !AnimEnabled(), 500);
                Run("MoveTo", edgeAndCornerPts[i]);
                RunAny("ToggleChat");
                PumpUntil(() => !(bool)Get("monitorAnimActive"), 500);
                Rectangle pb = LiveFormBounds(panel);
                Check(BoolProp("ChatVisible") && panel.Visible && pb.Width == Math.Min(342, a.Width) && pb.Height == Math.Min(230, a.Height) && a.Contains(pb),
                    "Usage monitor fits 342x230 inside working area at dock point " + i + " (" + pb + ")");
                RunAny("ToggleChat");
                PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
                Check(!BoolProp("ChatVisible") && !panel.Visible, "Usage monitor hides at dock point " + i);
            }
            Check(factoryCalls == 1, "Same FakeUsageMonitorForm reused across all edges and corners");

            // 4) Regular file input never triggers Usage monitor & preserves bank contents
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 500);

            int hiddenBeforeFileInput = createdPanels[0].HiddenCount;
            var dropThree = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { txt1, note1, txt2 }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", dropThree);
            Run("OnDragDrop", dropThree);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 3, 3000);
            Check(!BoolProp("ChatVisible") && !panel.Visible && factoryCalls == 1,
                "Drag-and-drop file import does not trigger Usage monitor");

            Dictionary<string, string> expectedBank = SnapshotBankContents();
            Check(expectedBank.Count == 3, "Usage monitor test bank holds 3 imported items");

            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            FileSystemInfo[] curFiles = (FileSystemInfo[])Get("files");
            int noteSlot = -1;
            int txtSlot = -1;
            for (int i = 0; i < curFiles.Length; i++) {
                if (curFiles[i].Name.EndsWith(".fbnote", StringComparison.OrdinalIgnoreCase)) noteSlot = i;
                else if (txtSlot < 0) txtSlot = i;
            }
            Check(noteSlot >= 0 && txtSlot >= 0, "Bank contains both .fbnote and .txt cards");

            Rectangle txtCardRect = (Rectangle)Run("CardRect", txtSlot);
            Point txtClient = RectCenter(txtCardRect);
            Point txtScreen = new Point(LiveBounds().X + txtClient.X, LiveBounds().Y + txtClient.Y);

            // Single-click file card + drag initiation (Mode.File)
            SendSingleClickScreen(txtScreen);
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Single-click on file card does not trigger Usage monitor");
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, txtClient.X, txtClient.Y, 0));
            Check(Get("mode").ToString() == "File", "Regular file card press still enters File mode");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, txtClient.X, txtClient.Y, 0));
            Check(!BoolProp("ChatVisible") && !panel.Visible, "File press/release does not trigger Usage monitor");

            // Double-click .fbnote card (safe from Explorer spawn) never triggers Usage monitor
            Rectangle noteCardRect = (Rectangle)Run("CardRect", noteSlot);
            Point noteClient = RectCenter(noteCardRect);
            Point noteScreen = new Point(LiveBounds().X + noteClient.X, LiveBounds().Y + noteClient.Y);
            SendDoubleClickScreen(noteScreen);
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Double-click on .fbnote file card does not trigger Usage monitor");

            // Wheel on card & margin never triggers Usage monitor
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, txtClient.X, txtClient.Y, 120));
            Point marginClient = FindExpandedMarginClientPoint();
            Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, marginClient.X, marginClient.Y, -120));
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Mouse wheel on file or margin does not trigger Usage monitor");

            // Drag handle to move shelf never triggers Usage monitor
            Point handleClient = FindExpandedHandleClientPoint();
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, handleClient.X, handleClient.Y, 0));
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, handleClient.X, handleClient.Y + 24, 0));
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, handleClient.X, handleClient.Y + 24, 0));
            PumpUntil(() => !AnimEnabled(), 400);
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Dragging handle to move shelf does not trigger Usage monitor");
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));

            // Right-click context menu open/close never triggers Usage monitor
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Run("MenuAt", txtClient, txtSlot);
            Application.DoEvents();
            var ctxMenu = (ContextMenuStrip)Get("menu");
            Check(ctxMenu.Visible && !BoolProp("ChatVisible"), "Opening context menu does not trigger Usage monitor");
            ctxMenu.Close();
            Application.DoEvents();
            Check(!BoolProp("ChatVisible"), "Closing context menu does not trigger Usage monitor");

            // Consumed music card click never triggers Usage monitor
            Set("simulatedMusicAvailable", true);
            Set("musicClickHook", (Func<Point, Rectangle, bool>)((pt, rect) => rect.Contains(pt)));
            Run("SyncMusicState");
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Point musicCenter = RectCenter((Rectangle)Run("CardRect", 0));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));
            Check(!BoolProp("ChatVisible") && !panel.Visible, "Consumed music click does not trigger Usage monitor");
            Set("musicClickHook", null);
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");

            // Import 4th item to activate scrollbar, then click/drag scrollbar without triggering Usage monitor
            var dropFourth = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { txt3 }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", dropFourth);
            Run("OnDragDrop", dropFourth);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 4, 3000);
            expectedBank = SnapshotBankContents();
            Check(expectedBank.Count == 4, "Usage monitor test bank holds 4 items after overflow import");

            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Rectangle sbTrack = ScrollTrack();
            Rectangle sbThumb = ScrollThumb();
            Check(!sbTrack.IsEmpty && !sbThumb.IsEmpty, "Scrollbar active for 4-item bank");
            Point sbThumbCenter = RectCenter(sbThumb);
            Point sbEnd = TrackPointAt(sbTrack, true, 1.0);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, sbThumbCenter.X, sbThumbCenter.Y, 0));
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, sbEnd.X, sbEnd.Y, 0));
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, sbEnd.X, sbEnd.Y, 0));
            Check(!BoolProp("ChatVisible") && !panel.Visible && createdPanels[0].HiddenCount == hiddenBeforeFileInput,
                "Scrollbar drag does not trigger Usage monitor");
            Set("first", 0);
            Run("PresentFrame");

            // 5) Double-click expanded margin, handle, scrollbar-center strip, and context menu toggle Usage monitor; shelf stays collapsed while open
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            marginClient = FindExpandedMarginClientPoint();
            Point marginScreen = new Point(LiveBounds().X + marginClient.X, LiveBounds().Y + marginClient.Y);
            SendDoubleClickScreen(marginScreen);
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click expanded margin opens Usage monitor");

            // While Usage monitor is open, shelf collapses and stays collapsed on Expand/OnMouseEnter
            Run("Expand", true);
            Run("OnMouseEnter", EventArgs.Empty);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            Rectangle collapsedWhileChat = LiveBounds();
            Check(!(bool)Get("expanded") && collapsedWhileChat.Width == 18 && collapsedWhileChat.Height == 160,
                "Shelf remains collapsed thin rail while Usage monitor is visible");

            // Double-click collapsed thin rail hides Usage monitor and restores normal shelf
            SendDoubleClickScreen(RectCenter(collapsedWhileChat));
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible && !panel.IsDisposed,
                "Double-click collapsed thin rail hides Usage monitor");

            // Normal shelf restored: expanding works and .fbnote card double-click still does not open Usage monitor
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Check((bool)Get("expanded") && LiveBounds().Width > 100, "Normal shelf expands again after Usage monitor hidden");
            curFiles = (FileSystemInfo[])Get("files");
            int visibleNoteIdx = -1;
            int firstIdx = (int)Get("first");
            for (int slot = 0; slot < Prop("CardCount"); slot++) {
                int fileIdx = firstIdx + slot;
                if (fileIdx < curFiles.Length && curFiles[fileIdx].Name.EndsWith(".fbnote", StringComparison.OrdinalIgnoreCase)) {
                    visibleNoteIdx = slot;
                    break;
                }
            }
            if (visibleNoteIdx >= 0) {
                Point openNoteClient = RectCenter((Rectangle)Run("CardRect", visibleNoteIdx));
                Point openNoteScreen = new Point(LiveBounds().X + openNoteClient.X, LiveBounds().Y + openNoteClient.Y);
                SendDoubleClickScreen(openNoteScreen);
                Check(!BoolProp("ChatVisible") && !panel.Visible,
                    "Double-click .fbnote card after restore does not open Usage monitor");
            }

            // Double-click expanded handle (outside scrollbar) with files toggles Usage monitor ON and thin rail toggles OFF
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            handleClient = FindExpandedHandleClientPoint();
            Point handleScreen = new Point(LiveBounds().X + handleClient.X, LiveBounds().Y + handleClient.Y);
            SendDoubleClickScreen(handleScreen);
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click expanded handle with files opens Usage monitor");
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            SendDoubleClickScreen(RectCenter(LiveBounds()));
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible,
                "Second double-click on thin rail hides Usage monitor");

            // Double-click original center of bar (overlapping scrollbar at full expansion) opens Usage monitor
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Rectangle sbCenterTrack = ScrollTrack();
            Point sbCenterClient = RectCenter(sbCenterTrack);
            Check((bool)Run("RailHit", sbCenterClient) && sbCenterTrack.Contains(sbCenterClient),
                "Scrollbar center overlaps expanded dragStrip");
            Point sbCenterScreen = new Point(LiveBounds().X + sbCenterClient.X, LiveBounds().Y + sbCenterClient.Y);
            SendDoubleClickScreen(sbCenterScreen);
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click at scrollbar center of expanded bar opens Usage monitor");
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            SendDoubleClickScreen(RectCenter(LiveBounds()));
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible,
                "Thin rail closes Usage monitor after scrollbar-center double-click");

            // Double-click during expansion animation with files toggles Usage monitor
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            Point railCenterMid = RectCenter(LiveBounds());
            Run("Expand", true);
            Pump(45);
            Check(AnimEnabled(), "Shelf with files is mid-expansion before double-click");
            SendDoubleClickScreen(railCenterMid);
            Check(BoolProp("ChatVisible") && panel.Visible && factoryCalls == 1,
                "Double-click bar during file expansion opens Usage monitor");
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 500);
            SendDoubleClickScreen(RectCenter(LiveBounds()));
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible,
                "Thin rail closes Usage monitor after mid-expansion toggle");

            // Context menu fallback option toggles Usage monitor and includes notifications toggle default ON
            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            var usageMenu = (ContextMenuStrip)Get("menu");
            ToolStripItem usageMenuItem = null;
            ToolStripMenuItem notifyMenuItem = null;
            foreach (ToolStripItem mi in usageMenu.Items) {
                if (mi.Text != null && mi.Text.IndexOf("Usage monitor", StringComparison.OrdinalIgnoreCase) >= 0) {
                    usageMenuItem = mi;
                } else if (mi.Text != null && mi.Text.IndexOf("notifications", StringComparison.OrdinalIgnoreCase) >= 0) {
                    notifyMenuItem = mi as ToolStripMenuItem;
                }
            }
            Check(usageMenuItem != null, "Context menu includes Usage monitor item");
            Check(notifyMenuItem != null && notifyMenuItem.Checked, "Context menu includes notifications toggle defaulted to ON");
            usageMenuItem.PerformClick();
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 500);
            Check(BoolProp("ChatVisible") && panel.Visible, "Context menu Usage monitor item opens panel");
            RunAny("ToggleChat");
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
            Check(!BoolProp("ChatVisible") && !panel.Visible, "ToggleChat hides panel after context menu open");

            // Expanded shelf across all 4 edges with files keeps Usage monitor inside working area
            Point[] fourEdges = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1)
            };
            for (int e = 0; e < fourEdges.Length; e++) {
                Run("MoveTo", fourEdges[e]);
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                RunAny("ToggleChat");
                PumpUntil(() => !(bool)Get("monitorAnimActive"), 500);
                Rectangle pb = LiveFormBounds(panel);
                Check(BoolProp("ChatVisible") && panel.Visible && a.Contains(pb),
                    "Expanded shelf Usage monitor stays inside working area on edge " + e + " (" + pb + ")");
                RunAny("ToggleChat");
                PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 500);
                Check(!BoolProp("ChatVisible") && !panel.Visible, "Expanded edge " + e + " Usage monitor hidden");
            }
            VerifyBankContentsUnchanged(expectedBank, "After margin/handle/edge Usage monitor toggles");

            // 6) Hotkey isolation when Usage monitor is open
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            const int pasteHotkeyId = 0x4642;
            const int deleteHotkeyId = 0x4643;
            const uint modControl = 0x0002;
            const uint modNoRepeat = 0x4000;

            using (var probeWin = new Form()) {
                probeWin.FormBorderStyle = FormBorderStyle.None;
                probeWin.ShowInTaskbar = false;
                probeWin.StartPosition = FormStartPosition.Manual;
                probeWin.Bounds = new Rectangle(-10000, -10000, 10, 10);
                probeWin.Show();
                Application.DoEvents();
                bool canOwnOsDelete = TryProbeRegisterDeleteHotkey(probeWin.Handle);
                bool canOwnOsPaste = TryProbeRegisterHotkey(probeWin.Handle, 0x7778, modControl | modNoRepeat, (uint)Keys.V);

                Rectangle card0 = (Rectangle)Run("CardRect", 0);
                Point card0Client = RectCenter(card0);
                virtualCursor = new Point(LiveBounds().X + card0Client.X, LiveBounds().Y + card0Client.Y);
                Run("OnMouseEnter", EventArgs.Empty);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, card0Client.X, card0Client.Y, 0));
                Check((int)Get("hover") == 0, "Card 0 hovered before opening Usage monitor");
                if (canOwnOsDelete) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey armed before Usage monitor opens");
                if (canOwnOsPaste) Check(HotkeyRegistered("pasteHotkey"), "Paste hotkey armed before Usage monitor opens");

                RunAny("ToggleChat");
                Application.DoEvents();
                var fakePanel = (FakeUsageMonitorForm)panel;
                fakePanel.Activate();
                fakePanel.InputBox.Focus();
                Application.DoEvents();

                Check(BoolProp("ChatVisible") && fakePanel.Visible, "Usage monitor visible for hotkey isolation test");
                Check(!HotkeyRegistered("deleteHotkey") && !HotkeyRegistered("pasteHotkey"),
                    "Opening Usage monitor releases Shelf Delete and Paste hotkeys");
                if (canOwnOsDelete) {
                    Check(TryProbeRegisterDeleteHotkey(probeWin.Handle),
                        "OS Delete hotkey free for Usage monitor while open");
                }
                if (canOwnOsPaste) {
                    Check(TryProbeRegisterHotkey(probeWin.Handle, 0x7778, modControl | modNoRepeat, (uint)Keys.V),
                        "OS Paste hotkey free for Usage monitor while open");
                }

                // Moving pointer over Shelf card 0 while Usage monitor is open/focused must not re-steal hotkeys
                Message moveOverCard = Message.Create(f.Handle, 0x0200, IntPtr.Zero, MakeLParam(card0Client.X, card0Client.Y));
                t.GetMethod("WndProc", flags).Invoke(f, new object[] { moveOverCard });
                Application.DoEvents();
                Check(!HotkeyRegistered("deleteHotkey") && !HotkeyRegistered("pasteHotkey"),
                    "Pointer movement over Shelf while Usage monitor is open does not re-register hotkeys");
                SendHotkeyMsg(deleteHotkeyId);
                SendHotkeyMsg(pasteHotkeyId);
                VerifyBankContentsUnchanged(expectedBank, "Blocked WM_HOTKEY while Usage monitor open");

                // Hiding Usage monitor restores Shelf hotkey behavior on re-hover
                fakePanel.Hide();
                Application.DoEvents();
                Check(!BoolProp("ChatVisible") && !fakePanel.Visible, "Hide() closes Usage monitor after hotkey isolation check");
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                virtualCursor = new Point(LiveBounds().X + card0Client.X, LiveBounds().Y + card0Client.Y);
                Run("OnMouseEnter", EventArgs.Empty);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, card0Client.X, card0Client.Y, 0));
                if (canOwnOsDelete) Check(HotkeyRegistered("deleteHotkey"), "Delete hotkey restored after Usage monitor hidden");
                if (canOwnOsPaste) Check(HotkeyRegistered("pasteHotkey"), "Paste hotkey restored after Usage monitor hidden");
            }

            // 7) No loss of bank contents across restart & no real ChatPanel ever loaded
            Check(factoryCalls == 1 && createdPanels.Count == 1,
                "Single FakeUsageMonitorForm reused for entire Shelf lifetime");
            VerifyBankContentsUnchanged(expectedBank, "Before Shelf restart");

            f.Close();
            Check(panel.IsDisposed, "Closing Shelf disposes lazy Usage monitor panel");
            Open(codexRoot);
            VerifyBankContentsUnchanged(expectedBank, "After Shelf restart");
            Check(GetAny("chatPanel") == null && !BoolProp("ChatVisible"),
                "Restarted Shelf starts with Usage monitor uncreated and hidden");
        } finally {
            if (f != null && !f.IsDisposed) f.Close();
        }
    }

    static void SendDisplayChangeMsg() {
        Message msg = Message.Create(f.Handle, 0x007E, IntPtr.Zero, IntPtr.Zero);
        t.GetMethod("WndProc", flags).Invoke(f, new object[] { msg });
        Application.DoEvents();
    }

    static ToolStripItem FindContextMenuItem(ContextMenuStrip menuStrip, string textPart) {
        if (menuStrip == null) return null;
        foreach (ToolStripItem mi in menuStrip.Items) {
            if (mi.Text != null && mi.Text.IndexOf(textPart, StringComparison.OrdinalIgnoreCase) >= 0) {
                return mi;
            }
        }
        return null;
    }

    static void RunUsageMonitorPositionTests(Rectangle a) {
        string posRoot = Path.GetFullPath(@"work\usagepos" + Guid.NewGuid().ToString("N"));
        string srcDir = Directory.CreateDirectory(Path.Combine(posRoot, "src")).FullName;
        string txt1 = Path.Combine(srcDir, "alpha.txt");
        File.WriteAllText(txt1, "Position test item");
        string legacyMonitorPath = Path.Combine(posRoot, "monitor.txt");
        File.WriteAllLines(legacyMonitorPath, new[] { "100", "100" });

        var createdPanels = new List<FakeUsageMonitorForm>();
        var createdWatchers = new List<FakeAgentCompletionWatcher>();

        FieldInfo agentFactoryField = t.GetField("agentWatcherFactory", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        agentFactoryField.SetValue(null, (Func<Action<string, string>, IDisposable>)(cb => {
            var w = new FakeAgentCompletionWatcher(cb);
            createdWatchers.Add(w);
            return w;
        }));

        Func<Form> makePanelFactory = () => {
            var form = new FakeUsageMonitorForm();
            createdPanels.Add(form);
            return form;
        };

        try {
            Open(posRoot);
            SetAny("chatPanelFactory", makePanelFactory);

            var drop = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { txt1 }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", drop);
            Run("OnDragDrop", drop);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 1, 3000);
            Dictionary<string, string> expectedBank = SnapshotBankContents();
            Check(expectedBank.Count == 1, "Position test bank holds 1 item");

            // 1) Legacy monitor.txt is ignored and Reset monitor placement menu item is gone
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            SendDoubleClickScreen(RectCenter(LiveBounds()));
            PumpUntil(() => !(bool)Get("monitorAnimActive"), 500);
            FakeUsageMonitorForm panel = (FakeUsageMonitorForm)GetAny("chatPanel");
            Form backdrop = Get("monitorBackdrop") as Form;
            Rectangle rightPanel = LiveFormBounds(panel);
            Rectangle rightRail = LiveBounds();
            Check(rightPanel.Location != new Point(100, 100) && rightPanel.Right == rightRail.Left && a.Contains(rightPanel),
                "Legacy monitor.txt ignored; monitor docks flush to right island (" + rightPanel + ")");
            Check(backdrop != null && backdrop.Visible && LiveFormBounds(backdrop).IntersectsWith(rightRail) &&
                  LiveFormBounds(backdrop).IntersectsWith(rightPanel),
                "Visual bridge connects right island and monitor (" + LiveFormBounds(backdrop) + ")");

            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            var menuStrip = (ContextMenuStrip)Get("menu");
            Check(FindContextMenuItem(menuStrip, "Reset monitor placement") == null,
                "Reset monitor placement removed from context menu");
            menuStrip.Close();
            Application.DoEvents();

            // 2) Click pulse preserved on original tab while monitor is open
            Point tabGrabClient = new Point(rightRail.Width / 2, rightRail.Height / 2);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, tabGrabClient.X, tabGrabClient.Y, 0));
            Check((bool)Get("pulseActive"), "Single press on original tab triggers click pulse while monitor open");
            Pump(45);
            Check((float)Get("pulseOffsetPx") > 0f && LiveFormBounds(panel).Right == LiveBounds().Left,
                "Monitor tracks click pulse inward with island");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, tabGrabClient.X, tabGrabClient.Y, 0));
            PumpUntil(() => !(bool)Get("pulseActive"), 400);
            Check(BoolProp("ChatVisible") && !(bool)Get("expanded") && LiveFormBounds(panel).Right == LiveBounds().Left,
                "After click pulse, monitor remains open and shelf remains collapsed");

            // 3) Live edge & corner dragging along original tab moves monitor continuously without free placement
            Point startScreen = RectCenter(LiveBounds());
            Point grabClient = ScreenToClientHelper(startScreen);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, grabClient.X, grabClient.Y, 0));

            Point[] dragWaypoints = {
                new Point(a.Right - 1, a.Top + (a.Height * 3) / 4),
                new Point(a.Right - 1, a.Bottom - 1),
                new Point(a.Left + a.Width / 2, a.Bottom - 1),
                new Point(a.Left, a.Bottom - 1),
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Left, a.Top),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Right - 1, a.Top)
            };
            Rectangle prevPanel = LiveFormBounds(panel);
            for (int i = 0; i < dragWaypoints.Length; i++) {
                Point curRailPt = ScreenToClientHelper(dragWaypoints[i]);
                Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, curRailPt.X, curRailPt.Y, 0));
                Application.DoEvents();
                Rectangle barNow = LiveBounds();
                Rectangle monNow = LiveFormBounds(panel);
                Rectangle bdNow = LiveFormBounds(backdrop);
                Check(BoolProp("ChatVisible") && !(bool)Get("expanded") && monNow.Size == new Size(342, 230) && a.Contains(monNow),
                    "Live drag waypoint " + i + " keeps monitor 342x230 inside working area (" + monNow + ")");
                Check(monNow != prevPanel || i == 0, "Monitor follows dragged island at waypoint " + i);
                Check(backdrop.Visible && bdNow.IntersectsWith(barNow) && bdNow.IntersectsWith(monNow),
                    "Connector stays joined between island and monitor at waypoint " + i);
                prevPanel = monNow;
            }
            Point finalUpClient = ScreenToClientHelper(dragWaypoints[dragWaypoints.Length - 1]);
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, finalUpClient.X, finalUpClient.Y, 0));
            Application.DoEvents();
            Check(panel.SizeChangedCount == 0, "Live edge drag causes zero panel size/layout changes");

            // Check corner smoothness: step across Bottom-Right corner without jump
            Run("MoveTo", new Point(a.Right - 1, a.Bottom - 4));
            Rectangle beforeCorner = LiveFormBounds(panel);
            Run("MoveTo", new Point(a.Right - 4, a.Bottom - 1));
            Rectangle afterCorner = LiveFormBounds(panel);
            Check(Math.Abs(beforeCorner.X - afterCorner.X) <= 2 && Math.Abs(beforeCorner.Y - afterCorner.Y) <= 2,
                "Corner transition across Bottom-Right stays continuous (" + beforeCorner + " -> " + afterCorner + ")");
            Check(afterCorner.Right == a.Right - 18 && afterCorner.Bottom == a.Bottom - 18,
                "Corner monitor sits flush inside 18px corner arms (" + afterCorner + ")");

            // Check all 4 edges & 4 corners flush invariants + completion bubble avoidance
            FakeAgentCompletionWatcher watcher = createdWatchers[0];
            watcher.FireFromBackgroundThread("Codex", "Bubble avoidance test");
            PumpUntil(() => {
                Form b = GetBubbleForm();
                return b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 200.0;
            }, 800);
            Form bubble = GetBubbleForm();

            Point[] allDocks = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1),
                new Point(a.Left, a.Top),
                new Point(a.Right - 1, a.Top),
                new Point(a.Left, a.Bottom - 1),
                new Point(a.Right - 1, a.Bottom - 1)
            };
            for (int d = 0; d < allDocks.Length; d++) {
                Run("MoveTo", allDocks[d]);
                Application.DoEvents();
                Rectangle railD = LiveBounds();
                Rectangle monD = LiveFormBounds(panel);
                Rectangle bubD = LiveFormBounds(bubble);
                bool flush =
                    (d == 0 && monD.Left == railD.Right) ||
                    (d == 1 && monD.Right == railD.Left) ||
                    (d == 2 && monD.Top == railD.Bottom) ||
                    (d == 3 && monD.Bottom == railD.Top) ||
                    (d == 4 && monD.Left == a.Left + 18 && monD.Top == a.Top + 18) ||
                    (d == 5 && monD.Right == a.Right - 18 && monD.Top == a.Top + 18) ||
                    (d == 6 && monD.Left == a.Left + 18 && monD.Bottom == a.Bottom - 18) ||
                    (d == 7 && monD.Right == a.Right - 18 && monD.Bottom == a.Bottom - 18);
                bool disjointFromIsland = d < 4
                    ? !monD.IntersectsWith(railD)
                    : !(bool)Run("ContainsShelfPoint", new Point(
                        (d == 4 || d == 6 ? monD.Left + 1 : monD.Right - 2) - railD.Left,
                        (d == 4 || d == 5 ? monD.Top + 1 : monD.Bottom - 2) - railD.Top));
                Check(flush && a.Contains(monD) && disjointFromIsland,
                    "Dock point " + d + " connects monitor flush to island (" + monD + ")");
                Check(a.Contains(bubD) && !bubD.IntersectsWith(monD),
                    "Completion bubble avoids docked monitor at point " + d);
            }

            // Double click island again (on corner arm) closes smoothly in ~220ms; restart preserves bank data
            Rectangle finalRail = LiveBounds();
            SendDoubleClickScreen(new Point(finalRail.Right - 6, finalRail.Bottom - 6));
            PumpUntil(() => !(bool)Get("monitorAnimActive") && !panel.Visible, 1000);
            Check(!BoolProp("ChatVisible") && !panel.Visible && !backdrop.Visible,
                "Second double-click closes monitor and backdrop cleanly");
            Check(File.ReadAllLines(legacyMonitorPath).Length == 2,
                "Legacy monitor.txt left untouched (ignored)");

            VerifyBankContentsUnchanged(expectedBank, "End of Usage monitor position tests");
            f.Close();
            Open(posRoot);
            VerifyBankContentsUnchanged(expectedBank, "After restart with ignored monitor.txt");
            Check(GetAny("chatPanel") == null && !BoolProp("ChatVisible"),
                "Restarted Shelf starts with monitor hidden");
        } finally {
            agentFactoryField.SetValue(null, null);
            if (f != null && !f.IsDisposed) f.Close();
        }
    }

    static Point ScreenToClientHelper(Point screenPt) {
        Rectangle lb = LiveBounds();
        return new Point(screenPt.X - lb.X, screenPt.Y - lb.Y);
    }

    static string RenderBubbleIconSignature(Form bubble, int providerKindValue) {
        Type bubbleType = bubble.GetType();
        Type enumType = bubbleType.GetNestedType("AgentProvider", BindingFlags.NonPublic | BindingFlags.Public);
        object enumVal = Enum.ToObject(enumType, providerKindValue);
        MethodInfo drawIcon = bubbleType.GetMethod("DrawProviderIcon", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        using (var bmp = new Bitmap(20, 20, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(Color.Black);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            drawIcon.Invoke(null, new object[] { g, enumVal, new RectangleF(2f, 2f, 16f, 16f) });
            var sb = new System.Text.StringBuilder(20 * 20);
            int nonBlack = 0;
            for (int y = 0; y < 20; y++) {
                for (int x = 0; x < 20; x++) {
                    Color c = bmp.GetPixel(x, y);
                    int lum = (c.R + c.G + c.B) / 3;
                    if (lum > 18) nonBlack++;
                    sb.Append(lum > 140 ? '#' : (lum > 40 ? '+' : '.'));
                }
            }
            Check(nonBlack >= 12, "Provider icon " + providerKindValue + " draws visible pixels (" + nonBlack + ")");
            return sb.ToString();
        }
    }

    static void SaveBubbleGallery(Form bubble) {
        MethodInfo drawContent = bubble.GetType().GetMethod("DrawBubbleContent", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        MethodInfo notifyMethod = bubble.GetType().GetMethod("Notify", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new[] {
                typeof(string),
                typeof(string),
                bubble.GetType().GetNestedType("AnchorEdge", BindingFlags.NonPublic | BindingFlags.Public),
                typeof(Rectangle),
                typeof(Rectangle),
                typeof(Rectangle)
            }, null);
        MethodInfo dismissMethod = bubble.GetType().GetMethod("DismissImmediate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        MethodInfo setPreviewsMethod = bubble.GetType().GetMethod("SetShowPreviews", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        object rightEdge = Enum.ToObject(bubble.GetType().GetNestedType("AnchorEdge", BindingFlags.NonPublic | BindingFlags.Public), 1);

        var samples = new[] {
            new KeyValuePair<string, string>("Codex", "Refactored CompletionBubble.cs with distinct icons, rounded card layout, and bounded burst queue so rapid multi-agent completions stay legible without losing replies."),
            new KeyValuePair<string, string>("Antigravity", "Verified clamping across all four screen edges and avoided overlapping the active Usage monitor window."),
            new KeyValuePair<string, string>("Claude", "All unit tests pass."),
            new KeyValuePair<string, string>("Gemini", "Checked sanitization for multi-line whitespace and control characters across long identifiers like exceedingly_long_symbol_name_that_ellipsizes_cleanly."),
            new KeyValuePair<string, string>("CustomAgent", "")
        };

        using (var canvas = new Bitmap(320, 440, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(canvas)) {
            g.Clear(Color.FromArgb(22, 26, 32));
            int y = 16;
            for (int i = 0; i < samples.Length; i++) {
                dismissMethod.Invoke(bubble, null);
                setPreviewsMethod.Invoke(bubble, new object[] { true });
                notifyMethod.Invoke(bubble, new object[] {
                    samples[i].Key,
                    samples[i].Value,
                    rightEdge,
                    new Rectangle(1200, 300, 18, 160),
                    new Rectangle(0, 0, 1280, 800),
                    Rectangle.Empty
                });
                Size sz = (Size)BubbleProp(bubble, "CompactSize");
                using (var card = new Bitmap(sz.Width, sz.Height, PixelFormat.Format32bppPArgb)) {
                    using (var cg = Graphics.FromImage(card)) {
                        cg.Clear(Color.Transparent);
                        drawContent.Invoke(bubble, new object[] { cg, sz.Width, sz.Height });
                    }
                    g.DrawImageUnscaled(card, 20, y);
                    y += sz.Height + 14;
                }
            }
            dismissMethod.Invoke(bubble, null);
            canvas.Save(@"work\bubble_gallery.png", ImageFormat.Png);
        }
    }

    static void RunCompletionNotificationTests(Rectangle a) {
        string notifyRoot = Path.GetFullPath(@"work\notify" + Guid.NewGuid().ToString("N"));
        string srcDir = Directory.CreateDirectory(Path.Combine(notifyRoot, "src")).FullName;
        string txt1 = Path.Combine(srcDir, "one.txt");
        File.WriteAllText(txt1, "Completion test file");

        var createdWatchers = new List<FakeAgentCompletionWatcher>();
        FieldInfo agentFactoryField = t.GetField("agentWatcherFactory", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo legacyFactoryField = t.GetField("codexWatcherFactory", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(agentFactoryField != null, "Shelf.agentWatcherFactory static field exists");
        Check(legacyFactoryField != null, "Shelf.codexWatcherFactory legacy static field preserved");

        agentFactoryField.SetValue(null, (Func<Action<string, string>, IDisposable>)(cb => {
            var w = new FakeAgentCompletionWatcher(cb);
            createdWatchers.Add(w);
            return w;
        }));

        try {
            Open(notifyRoot);
            Check(createdWatchers.Count == 1 && ReferenceEquals(Get("codexWatcher"), createdWatchers[0]) && !createdWatchers[0].Disposed,
                "Agent completion watcher wired on Shelf startup");
            Check(GetBubbleForm() == null, "Completion bubble starts lazy-uncreated");

            FakeAgentCompletionWatcher watcher = createdWatchers[0];
            var createdMonitors = new List<FakeUsageMonitorForm>();
            SetAny("chatPanelFactory", (Func<Form>)(() => {
                var m = new FakeUsageMonitorForm();
                createdMonitors.Add(m);
                return m;
            }));

            // 1) Background callback -> BeginInvoke on UI -> compact black rounded non-activating topmost pass-through bubble with preview
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            using (var focusOwner = new Form()) {
                focusOwner.FormBorderStyle = FormBorderStyle.None;
                focusOwner.ShowInTaskbar = false;
                focusOwner.StartPosition = FormStartPosition.Manual;
                focusOwner.Bounds = new Rectangle(a.Left + 80, a.Top + 80, 180, 80);
                var inputBox = new TextBox { Dock = DockStyle.Top };
                focusOwner.Controls.Add(inputBox);
                focusOwner.Show();
                focusOwner.Activate();
                inputBox.Focus();
                Application.DoEvents();
                IntPtr fgBefore = GetForegroundWindow();
                IntPtr focusBefore = GetFocus();
                Form activeBefore = Form.ActiveForm;

                watcher.FireFromBackgroundThread("Codex", "Line one\t\nwith\u0007 control\r\n\r\nand extra   spaces that continues onto a second line and eventually overflows cleanly");
                PumpUntil(() => {
                    Form b = GetBubbleForm();
                    return b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 200.0;
                }, 800);

                Form bubble = GetBubbleForm();
                Check(bubble != null && bubble.Visible, "Completion bubble appears from background (provider, preview) callback");
                Check((string)BubbleProp(bubble, "CurrentProvider") == "Codex", "Completion bubble normalizes provider name");
                Check(((string)BubbleProp(bubble, "CurrentPreview")).IndexOf('\n') < 0 &&
                      ((string)BubbleProp(bubble, "CurrentPreview")).IndexOf('\u0007') < 0 &&
                      ((string)BubbleProp(bubble, "CurrentPreview")).StartsWith("Line one with control and extra spaces", StringComparison.Ordinal),
                    "Completion bubble sanitizes preview to plain single-paragraph text");
                Size compact = (Size)BubbleProp(bubble, "CompactSize");
                Check(compact.Width >= 140 && compact.Width <= 280 && compact.Height >= 50 && compact.Height <= 90,
                    "Completion preview card has compact 2-line size (" + compact + ")");
                int defaultHold = (int)BubbleField(bubble, "holdMs");
                Check(defaultHold >= 3500 && defaultHold <= 4500, "Completion bubble default dismiss hold is ~4s (" + defaultHold + "ms)");

                int exStyle = GetWindowLong(bubble.Handle, GWL_EXSTYLE);
                const int expectedEx = WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
                Check((exStyle & expectedEx) == expectedEx, "Completion bubble is topmost, layered, toolwindow, transparent, non-activating");
                Check(!bubble.ContainsFocus && Form.ActiveForm == activeBefore && GetForegroundWindow() == fgBefore &&
                      GetFocus() == focusBefore && inputBox.Focused,
                    "Completion bubble does not steal focus, textbox focus, or foreground activation");

                // Distinct icons for Codex, Antigravity, Claude, Gemini, and generic fallback + screenshot gallery
                var sigs = new HashSet<string>();
                for (int pk = 0; pk <= 4; pk++) {
                    sigs.Add(RenderBubbleIconSignature(bubble, pk));
                }
                Check(sigs.Count == 5, "All 5 hand-drawn provider icons produce distinct rendered shapes");
                SaveBubbleGallery(bubble);
                Check(File.Exists(@"work\bubble_gallery.png"), "Rendered bubble gallery screenshot saved");

                // Also verify when Shelf itself is active/foreground before completion fires
                bubble.GetType().GetMethod("DismissImmediate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bubble, null);
                f.Activate();
                Application.DoEvents();
                IntPtr fgShelfBefore = GetForegroundWindow();
                Form activeShelfBefore = Form.ActiveForm;
                watcher.FireFromBackgroundThread("Antigravity", "Ready for review");
                PumpUntil(() => bubble.Visible && (double)BubbleProp(bubble, "CurrentAlpha") > 200.0, 800);
                Check(bubble.Visible && (string)BubbleProp(bubble, "CurrentProvider") == "Antigravity" &&
                      !bubble.ContainsFocus && Form.ActiveForm == activeShelfBefore &&
                      GetForegroundWindow() == fgShelfBefore,
                    "Completion bubble does not steal focus or foreground when Shelf is active");

                Rectangle bubbleRect = LiveFormBounds(bubble);
                Point bubbleCenter = RectCenter(bubbleRect);
                Check(HitTestHwnd(bubble.Handle, bubbleCenter) == HTTRANSPARENT, "Completion bubble hit-tests HTTRANSPARENT");

                using (var behind = new BackdropForm()) {
                    behind.FormBorderStyle = FormBorderStyle.None;
                    behind.ShowInTaskbar = false;
                    behind.StartPosition = FormStartPosition.Manual;
                    behind.Bounds = new Rectangle(bubbleRect.X - 20, bubbleRect.Y - 20, bubbleRect.Width + 40, bubbleRect.Height + 40);
                    behind.TopMost = true;
                    behind.Show();
                    SetWindowPos(bubble.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    SetWindowPos(behind.Handle, bubble.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    Application.DoEvents();
                    Check(WindowAtScreen(bubbleCenter) == behind.Handle && HitTestHwnd(behind.Handle, bubbleCenter) == HTCLIENT,
                        "Completion bubble passes input through to window behind");
                }
            }

            // 2) Anchors near bar on all 4 edges in work area without blocking bar or expanded files
            Point[] edgePts = {
                new Point(a.Left, a.Top + a.Height / 2),
                new Point(a.Right - 1, a.Top + a.Height / 2),
                new Point(a.Left + a.Width / 2, a.Top),
                new Point(a.Left + a.Width / 2, a.Bottom - 1)
            };
            Form activeBubble = GetBubbleForm();
            for (int e = 0; e < edgePts.Length; e++) {
                Run("MoveTo", edgePts[e]);
                Application.DoEvents();
                Rectangle barRect = LiveBounds();
                Rectangle bRect = LiveFormBounds(activeBubble);
                Check(a.Contains(bRect) && !bRect.IntersectsWith(barRect),
                    "Completion bubble inside work area and disjoint from bar on edge " + e + " (" + bRect + ")");
            }

            var drop = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] { txt1 }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", drop);
            Run("OnDragDrop", drop);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 1, 3000);
            Run("MoveTo", new Point(a.Right - 1, a.Top + a.Height / 2));
            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Rectangle expandedShelfRect = LiveBounds();
            Rectangle bubbleExpandedRect = LiveFormBounds(activeBubble);
            Check(a.Contains(bubbleExpandedRect) && !bubbleExpandedRect.IntersectsWith(expandedShelfRect),
                "Completion bubble shifts outside expanded shelf without blocking files (" + bubbleExpandedRect + ")");
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);

            // 3) Burst queue preserves distinct replies, bounded queue caps size, smooth fade-out & auto-dismissal
            activeBubble.GetType().GetMethod("DismissImmediate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(activeBubble, null);
            SetBubbleField(activeBubble, "holdMs", 140);
            SetBubbleField(activeBubble, "burstHoldMs", 140);
            SetBubbleField(activeBubble, "fadeInDurationMs", 50.0);
            SetBubbleField(activeBubble, "fadeOutDurationMs", 140.0);

            watcher.FireFromBackgroundThread("codex", "First distinct reply");
            watcher.FireFromBackgroundThread("agy", "Second distinct reply");
            watcher.FireFromBackgroundThread("claude-code", "Third distinct reply");
            watcher.FireFromBackgroundThread("gemini-cli", "Fourth distinct reply");
            watcher.FireFromBackgroundThread("CustomHelper", "Fifth distinct reply");

            PumpUntil(() => activeBubble.Visible && (string)BubbleProp(activeBubble, "CurrentProvider") == "Codex", 400);
            var seenProviders = new List<string>();
            var seenPreviews = new List<string>();
            seenProviders.Add((string)BubbleProp(activeBubble, "CurrentProvider"));
            seenPreviews.Add((string)BubbleProp(activeBubble, "CurrentPreview"));

            Stopwatch burstSw = Stopwatch.StartNew();
            while (burstSw.ElapsedMilliseconds < 2500 && (activeBubble.Visible || (int)BubbleProp(activeBubble, "QueuedCount") > 0)) {
                Application.DoEvents();
                string p = (string)BubbleProp(activeBubble, "CurrentProvider");
                string pv = (string)BubbleProp(activeBubble, "CurrentPreview");
                if (activeBubble.Visible && seenProviders[seenProviders.Count - 1] != p) {
                    seenProviders.Add(p);
                    seenPreviews.Add(pv);
                }
                MsgWaitForMultipleObjects(0, IntPtr.Zero, false, 15, QS_ALLINPUT);
            }
            Check(seenProviders.Count == 5 &&
                  seenProviders[0] == "Codex" &&
                  seenProviders[1] == "Antigravity" &&
                  seenProviders[2] == "Claude" &&
                  seenProviders[3] == "Gemini" &&
                  seenProviders[4] == "CustomHelper",
                "Burst preserves all distinct provider replies in order (" + string.Join(",", seenProviders.ToArray()) + ")");
            Check(seenPreviews[0] == "First distinct reply" && seenPreviews[4] == "Fifth distinct reply",
                "Burst preserves distinct reply preview text without loss");
            Check(!activeBubble.Visible && !(bool)BubbleProp(activeBubble, "IsActive"),
                "Completion bubble auto-dismisses after burst drains");

            // Oversized burst stays bounded
            SetBubbleField(activeBubble, "holdMs", 400);
            SetBubbleField(activeBubble, "burstHoldMs", 400);
            for (int k = 0; k < 16; k++) {
                watcher.FireFromBackgroundThread("Codex", "Burst reply #" + k);
            }
            PumpUntil(() => activeBubble.Visible, 400);
            int qCount = (int)BubbleProp(activeBubble, "QueuedCount");
            Check(qCount <= 8 && qCount >= 1, "Oversized burst stays bounded in bubble queue (QueuedCount=" + qCount + ")");
            activeBubble.GetType().GetMethod("DismissImmediate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(activeBubble, null);

            // Fade-out reversal check
            SetBubbleField(activeBubble, "holdMs", 150);
            SetBubbleField(activeBubble, "burstHoldMs", 150);
            SetBubbleField(activeBubble, "fadeInDurationMs", 60.0);
            SetBubbleField(activeBubble, "fadeOutDurationMs", 160.0);
            watcher.FireFromBackgroundThread("Claude", "First fade test");
            PumpUntil(() => (bool)BubbleProp(activeBubble, "IsFadingOut"), 600);
            Check((bool)BubbleProp(activeBubble, "IsFadingOut") && activeBubble.Visible,
                "Completion bubble enters smooth fade-out after hold interval");
            double alphaDuringFadeOut = (double)BubbleProp(activeBubble, "CurrentAlpha");
            watcher.FireFromBackgroundThread("Gemini", "Reversal reply");
            Pump(30);
            Check(activeBubble.Visible && !(bool)BubbleProp(activeBubble, "IsFadingOut") &&
                  (double)BubbleProp(activeBubble, "CurrentAlpha") >= alphaDuringFadeOut &&
                  (string)BubbleProp(activeBubble, "CurrentProvider") == "Gemini",
                "Completion during fade-out reverses smoothly to new reply without resetting to hidden");
            PumpUntil(() => !activeBubble.Visible, 900);
            Check(!activeBubble.Visible && !(bool)BubbleProp(activeBubble, "IsActive"),
                "Completion bubble auto-dismisses after hold + fade-out");

            // 4) Refresh visible usage (and skip refresh when hidden)
            Check(createdMonitors.Count == 0, "Usage monitor still uncreated before opening");
            RunAny("ToggleChat");
            Application.DoEvents();
            Check(BoolProp("ChatVisible") && createdMonitors.Count == 1, "Usage monitor opened for refresh check");
            FakeUsageMonitorForm monitor = createdMonitors[0];
            int refreshBefore = monitor.RefreshUsageCount;

            watcher.FireFromBackgroundThread("Codex", "Refresh check");
            PumpUntil(() => monitor.RefreshUsageCount > refreshBefore && activeBubble.Visible, 500);
            Check(monitor.RefreshUsageCount == refreshBefore + 1, "Visible Usage monitor refreshes on Agent completion");
            Check(a.Contains(LiveFormBounds(activeBubble)) && !LiveFormBounds(activeBubble).IntersectsWith(LiveFormBounds(monitor)),
                "Completion bubble avoids overlapping visible Usage monitor");

            RunAny("ToggleChat");
            Application.DoEvents();
            Check(!BoolProp("ChatVisible"), "Usage monitor hidden before off-visibility refresh check");
            int refreshWhenHidden = monitor.RefreshUsageCount;
            watcher.FireFromBackgroundThread("Codex", "Hidden refresh check");
            PumpUntil(() => activeBubble.Visible, 500);
            Check(monitor.RefreshUsageCount == refreshWhenHidden, "Hidden Usage monitor is not refreshed on completion");

            // 5) Context menu: Agent notifications + Show reply previews (hiding clears old text, persists across restart)
            activeBubble.GetType().GetMethod("DismissImmediate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(activeBubble, null);
            SetBubbleField(activeBubble, "holdMs", 1500);
            watcher.FireFromBackgroundThread("Claude", "Secret reply preview");
            PumpUntil(() => activeBubble.Visible && (string)BubbleProp(activeBubble, "CurrentPreview") == "Secret reply preview", 500);

            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            var menuStrip = (ContextMenuStrip)Get("menu");
            ToolStripMenuItem notifyToggle = FindContextMenuItem(menuStrip, "Agent notifications") as ToolStripMenuItem;
            ToolStripMenuItem previewToggle = FindContextMenuItem(menuStrip, "Show reply previews") as ToolStripMenuItem;
            Check(notifyToggle != null && notifyToggle.Checked, "Agent notifications menu toggle starts checked ON");
            Check(previewToggle != null && previewToggle.Checked, "Show reply previews menu toggle starts checked ON");

            // Hide reply previews -> clears old text immediately & persists
            previewToggle.PerformClick();
            Application.DoEvents();
            Check(activeBubble.Visible && (string)BubbleProp(activeBubble, "CurrentPreview") == "",
                "Hiding reply previews immediately clears old preview text");
            Check((string)BubbleProp(activeBubble, "DisplayText") == "Claude finished",
                "Bubble falls back to compact provider-finished text when previews hidden");
            Size pillSize = (Size)BubbleProp(activeBubble, "CompactSize");
            Check(pillSize.Height >= 26 && pillSize.Height <= 44,
                "Bubble shrinks to compact pill when previews hidden (" + pillSize + ")");

            watcher.FireFromBackgroundThread("Gemini", "Should not be stored");
            Pump(100);
            Check((string)BubbleProp(activeBubble, "CurrentPreview") == "",
                "New completions do not show or retain preview text while previews hidden");

            // Turn Agent notifications OFF -> dismisses bubble & persists
            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            menuStrip = (ContextMenuStrip)Get("menu");
            notifyToggle = FindContextMenuItem(menuStrip, "Agent notifications") as ToolStripMenuItem;
            notifyToggle.PerformClick();
            Application.DoEvents();
            Check(!activeBubble.Visible, "Turning Agent notifications OFF immediately dismisses active bubble");

            watcher.FireFromBackgroundThread("Codex", "Muted completion");
            Pump(120);
            Check(!activeBubble.Visible, "Completion does not show bubble when notifications are OFF");

            // Visible usage still refreshes even when bubble notifications are OFF
            RunAny("ToggleChat");
            Application.DoEvents();
            int refreshWhileMuted = monitor.RefreshUsageCount;
            watcher.FireFromBackgroundThread("Codex", "Muted usage refresh");
            PumpUntil(() => monitor.RefreshUsageCount > refreshWhileMuted, 500);
            Check(monitor.RefreshUsageCount == refreshWhileMuted + 1 && !activeBubble.Visible,
                "Visible Usage monitor still refreshes when notifications are muted");
            RunAny("ToggleChat");
            Application.DoEvents();

            // Restart Shelf and confirm watcher disposal + both persisted settings
            f.Close();
            Check(watcher.Disposed && activeBubble.IsDisposed, "Closing Shelf disposes watcher and completion bubble");
            watcher.Callback("Codex", "After dispose");

            Open(notifyRoot);
            Check(createdWatchers.Count == 2 && ReferenceEquals(Get("codexWatcher"), createdWatchers[1]),
                "Restarted Shelf wires fresh Agent completion watcher");
            FakeAgentCompletionWatcher watcher2 = createdWatchers[1];
            watcher2.FireFromBackgroundThread("Codex", "Should stay muted");
            Pump(120);
            Form bubbleAfterRestart = GetBubbleForm();
            Check(bubbleAfterRestart == null || !bubbleAfterRestart.Visible,
                "Notifications OFF preference persists across restart");

            // Verify menu reflects persisted OFF states, then re-enable notifications and check previews stay OFF until re-enabled
            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            menuStrip = (ContextMenuStrip)Get("menu");
            notifyToggle = FindContextMenuItem(menuStrip, "Agent notifications") as ToolStripMenuItem;
            previewToggle = FindContextMenuItem(menuStrip, "Show reply previews") as ToolStripMenuItem;
            Check(notifyToggle != null && !notifyToggle.Checked, "Context menu reflects persisted notifications OFF state");
            Check(previewToggle != null && !previewToggle.Checked, "Context menu reflects persisted Show reply previews OFF state");
            notifyToggle.PerformClick();
            Application.DoEvents();
            watcher2.FireFromBackgroundThread("Codex", "Still hidden preview");
            PumpUntil(() => {
                Form b = GetBubbleForm();
                return b != null && b.Visible;
            }, 500);
            bubbleAfterRestart = GetBubbleForm();
            Check(bubbleAfterRestart != null && bubbleAfterRestart.Visible &&
                  (string)BubbleProp(bubbleAfterRestart, "CurrentPreview") == "",
                "Re-enabling notifications preserves persisted Show reply previews OFF state");

            // Re-enable Show reply previews -> old text remains cleared; new preview shows
            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            menuStrip = (ContextMenuStrip)Get("menu");
            previewToggle = FindContextMenuItem(menuStrip, "Show reply previews") as ToolStripMenuItem;
            previewToggle.PerformClick();
            Application.DoEvents();
            Check((string)BubbleProp(bubbleAfterRestart, "CurrentPreview") == "",
                "Re-enabling Show reply previews does not resurrect previously cleared preview text");
            watcher2.FireFromBackgroundThread("Gemini", "Fresh visible preview");
            PumpUntil(() => (string)BubbleProp(bubbleAfterRestart, "CurrentPreview") == "Fresh visible preview", 2500);
            Check((string)BubbleProp(bubbleAfterRestart, "CurrentPreview") == "Fresh visible preview",
                "Re-enabling Show reply previews shows subsequent reply previews");
            f.Close();

            // 6) Legacy notifications.txt preservation ("false" and "0" without notification-previews.txt)
            string legacyRoot = Path.GetFullPath(@"work\notifylegacy" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(legacyRoot);
            File.WriteAllText(Path.Combine(legacyRoot, "notifications.txt"), "false");
            Open(legacyRoot);
            Run("MenuAt", new Point(4, 4), -1);
            Application.DoEvents();
            menuStrip = (ContextMenuStrip)Get("menu");
            notifyToggle = FindContextMenuItem(menuStrip, "Agent notifications") as ToolStripMenuItem;
            previewToggle = FindContextMenuItem(menuStrip, "Show reply previews") as ToolStripMenuItem;
            Check(notifyToggle != null && !notifyToggle.Checked && previewToggle != null && previewToggle.Checked,
                "Legacy notifications.txt='false' keeps notifications OFF and Show reply previews default ON");
            menuStrip.Close();
            f.Close();

            // 7) Legacy codexWatcherFactory fake seam still works when agentWatcherFactory is null
            agentFactoryField.SetValue(null, null);
            var legacyWatchers = new List<FakeCodexCompletionWatcher>();
            legacyFactoryField.SetValue(null, (Func<Action, IDisposable>)(cb => {
                var w = new FakeCodexCompletionWatcher(cb);
                legacyWatchers.Add(w);
                return w;
            }));
            string seamRoot = Path.GetFullPath(@"work\notifyseam" + Guid.NewGuid().ToString("N"));
            Open(seamRoot);
            Check(legacyWatchers.Count == 1, "Legacy codexWatcherFactory fake seam preserved");
            legacyWatchers[0].FireFromBackgroundThread();
            PumpUntil(() => {
                Form b = GetBubbleForm();
                return b != null && b.Visible;
            }, 500);
            Form seamBubble = GetBubbleForm();
            Check(seamBubble != null && seamBubble.Visible && (string)BubbleProp(seamBubble, "DisplayText") == "Codex finished",
                "Legacy codexWatcherFactory triggers Codex finished bubble");
        } finally {
            agentFactoryField.SetValue(null, null);
            legacyFactoryField.SetValue(null, null);
            if (f != null && !f.IsDisposed) f.Close();
        }
    }

    static int ZOrderIndex(IntPtr target) {
        int idx = 0;
        for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT)) {
            if (h == target) return idx;
            idx++;
        }
        return -1;
    }

    static IntPtr OpenIsolatedTestDb(string path) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
        GCHandle h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        IntPtr db;
        try {
            int rc = sqlite3_open_v2(h.AddrOfPinnedObject(), out db, 2 | 4, IntPtr.Zero);
            if (rc != 0 || db == IntPtr.Zero) throw new Exception("sqlite3_open_v2 failed rc=" + rc);
            sqlite3_busy_timeout(db, 2000);
            return db;
        } finally {
            h.Free();
        }
    }

    static void ExecIsolatedTestDb(IntPtr db, string sql) {
        byte[] bytes = Encoding.UTF8.GetBytes(sql + "\0");
        GCHandle h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        IntPtr stmt;
        try {
            int rc = sqlite3_prepare_v2(db, h.AddrOfPinnedObject(), bytes.Length - 1, out stmt, IntPtr.Zero);
            if (rc != 0) throw new Exception("sqlite3_prepare_v2 failed rc=" + rc + " sql=" + sql);
            rc = sqlite3_step(stmt);
            if (rc != 101 && rc != 100) throw new Exception("sqlite3_step failed rc=" + rc + " sql=" + sql);
            sqlite3_finalize(stmt);
        } finally {
            h.Free();
        }
    }

    static void VerifyBubbleRenderedOnScreen(Form bubble, string label) {
        Check(bubble != null && bubble.IsHandleCreated && bubble.Visible && IsWindowVisible(bubble.Handle),
            label + " HWND is visible");
        int exStyle = GetWindowLong(bubble.Handle, GWL_EXSTYLE);
        const int expectedEx = WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
        Check((exStyle & expectedEx) == expectedEx, label + " keeps topmost layered non-activating exStyle");
        double alpha = (double)BubbleProp(bubble, "CurrentAlpha");
        Check(alpha > 220.0, label + " layered alpha is opaque (" + alpha.ToString("F1") + ")");

        Rectangle rect = LiveFormBounds(bubble);
        Rectangle expectedBounds = (Rectangle)BubbleProp(bubble, "CurrentBounds");
        Check(rect == expectedBounds && rect.Width >= 100 && rect.Height >= 28,
            label + " GetWindowRect matches CurrentBounds (" + rect + ")");

        using (var backdrop = new BackdropForm()) {
            backdrop.FormBorderStyle = FormBorderStyle.None;
            backdrop.ShowInTaskbar = false;
            backdrop.StartPosition = FormStartPosition.Manual;
            backdrop.Bounds = new Rectangle(rect.X - 6, rect.Y - 6, rect.Width + 12, rect.Height + 12);
            backdrop.BackColor = Color.White;
            backdrop.TopMost = true;
            backdrop.Show();
            SetWindowPos(bubble.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            SetWindowPos(backdrop.Handle, bubble.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            Application.DoEvents();
            Pump(40);

            int zBubble = ZOrderIndex(bubble.Handle);
            int zBackdrop = ZOrderIndex(backdrop.Handle);
            Check(zBubble >= 0 && zBackdrop > zBubble, label + " renders above topmost backdrop (" + zBubble + " < " + zBackdrop + ")");

            using (var cap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb)) {
                using (var g = Graphics.FromImage(cap)) {
                    g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
                }
                int darkCardPixels = 0;
                int brightTextPixels = 0;
                int total = rect.Width * rect.Height;
                for (int y = 2; y < rect.Height - 2; y++) {
                    for (int x = 2; x < rect.Width - 2; x++) {
                        Color px = cap.GetPixel(x, y);
                        int sum = px.R + px.G + px.B;
                        if (sum < 90) darkCardPixels++;
                        else if (Math.Max(px.R, Math.Max(px.G, px.B)) > 140) brightTextPixels++;
                    }
                }
                Check(darkCardPixels > total / 3 && brightTextPixels >= 20,
                    label + " draws visible black card & light text pixels on screen (dark=" + darkCardPixels + ", bright=" + brightTextPixels + ")");
            }
        }
    }

    static void RunCompletionBubbleIntegrationAndVisibilityTests(Rectangle a) {
        MethodInfo mainMethod = t.GetMethod("Main", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(mainMethod != null, "Shelf.Main entry point exists");

        string isoRoot = Path.GetFullPath(@"work\notifyint" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isoRoot);
        string fakeDbPath = Path.Combine(isoRoot, "isolated_statev2.sqlite");
        string fakeCodexHome = Path.Combine(isoRoot, "isolated_codex");
        Directory.CreateDirectory(fakeCodexHome);

        IntPtr dbInit = OpenIsolatedTestDb(fakeDbPath);
        ExecIsolatedTestDb(dbInit, "CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT, provider_thread_id TEXT, provider TEXT, status TEXT, completed_at TEXT);");
        ExecIsolatedTestDb(dbInit, "CREATE TABLE orchestration_v2_projection_messages (message_id TEXT PRIMARY KEY, run_id TEXT, thread_id TEXT, role TEXT, streaming INTEGER, payload_json TEXT, created_at TEXT);");
        ExecIsolatedTestDb(dbInit, "CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, driver TEXT);");
        ExecIsolatedTestDb(dbInit, "CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, deleted_at TEXT);");
        sqlite3_close_v2(dbInit);

        // Anchor collapsed rail at right edge ~71.8% down (1902,661,18,160 on 1920x1080) with NO notification settings files
        File.WriteAllText(Path.Combine(isoRoot, "dock.txt"), "1\r\n7180\r\n" + Screen.FromRectangle(a).DeviceName + "\r\n");

        FieldInfo disableWatcherField = t.GetField("disableRealCodexWatcher", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo agentFactoryField = t.GetField("agentWatcherFactory", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo legacyFactoryField = t.GetField("codexWatcherFactory", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo t3OverrideField = t.GetField("agentWatcherT3DbOverride", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo codexOverrideField = t.GetField("agentWatcherCodexHomeOverride", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        bool prevDisableWatcher = (bool)disableWatcherField.GetValue(null);
        var createdMonitors = new List<FakeUsageMonitorForm>();

        try {
            agentFactoryField.SetValue(null, null);
            legacyFactoryField.SetValue(null, null);
            disableWatcherField.SetValue(null, false);
            t3OverrideField.SetValue(null, fakeDbPath);
            codexOverrideField.SetValue(null, fakeCodexHome);

            f = (Form)Activator.CreateInstance(t, flags, null, new object[] { isoRoot }, null);
            Set("mouseButtonsProvider", (Func<MouseButtons>)(() => MouseButtons.None));
            SetAny("chatPanelFactory", (Func<Form>)(() => {
                var m = new FakeUsageMonitorForm();
                createdMonitors.Add(m);
                return m;
            }));

            var focusOwner = new Form {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(a.Left + 40, a.Top + 40, 180, 60)
            };
            var focusBox = new TextBox { Dock = DockStyle.Top };
            focusOwner.Controls.Add(focusBox);

            var loopErrors = new List<Exception>();
            var driver = new Timer { Interval = 40 };
            int phaseStep = 0;
            bool driverDone = false;
            Stopwatch waitWatch = new Stopwatch();
            IntPtr fgBefore = IntPtr.Zero;
            IntPtr focusBefore = IntPtr.Zero;
            Form activeBefore = null;

            driver.Tick += delegate {
                driver.Enabled = false;
                try {
                    if (phaseStep == 0) {
                        phaseStep = 1;
                        Check(Get("codexWatcher") != null && Get("codexWatcher").GetType().Name == "AgentCompletionWatcher",
                            "Real AgentCompletionWatcher initialized on Shelf startup without test factory");
                        Check(!File.Exists(Path.Combine(isoRoot, "notifications.txt")) &&
                              !File.Exists(Path.Combine(isoRoot, "notification-previews.txt")),
                            "No notification settings files present (default ON)");
                        focusOwner.Show();
                        focusOwner.Activate();
                        focusBox.Focus();
                        Application.DoEvents();
                        fgBefore = GetForegroundWindow();
                        focusBefore = GetFocus();
                        activeBefore = Form.ActiveForm;

                        IntPtr dbW = OpenIsolatedTestDb(fakeDbPath);
                        string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                        ExecIsolatedTestDb(dbW, "INSERT INTO orchestration_v2_projection_runs VALUES ('iso_r1','iso_t1','iso_pt1','claude','completed','" + ts + "');");
                        ExecIsolatedTestDb(dbW, "INSERT INTO orchestration_v2_projection_messages VALUES ('iso_m1','iso_r1','iso_t1','assistant',0,'{\"text\":\"Isolated Application.Run completion check\"}','" + ts + "');");
                        sqlite3_close_v2(dbW);
                        waitWatch.Restart();
                    } else if (phaseStep == 1) {
                        Form b = GetBubbleForm();
                        if (b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 235.0) {
                            phaseStep = 2;
                            Rectangle railClosed = LiveBounds();
                            Rectangle bubClosed = LiveFormBounds(b);
                            Check(a.Contains(bubClosed) && !bubClosed.IntersectsWith(railClosed),
                                "Collapsed rail with monitor closed places bubble cleanly in work area (" + bubClosed + ")");
                            Check(ZOrderIndex(b.Handle) < ZOrderIndex(f.Handle),
                                "Bubble Z-order is in front of Shelf when monitor is closed");
                            Check(!b.ContainsFocus && Form.ActiveForm == activeBefore &&
                                  GetForegroundWindow() == fgBefore && GetFocus() == focusBefore && focusBox.Focused,
                                "Real watcher completion under Application.Run does not steal focus");
                            VerifyBubbleRenderedOnScreen(b, "Collapsed rail closed-monitor");

                            // Open monitor while bubble is active and verify Z-order stays on top of monitor & Shelf!
                            RunAny("ToggleChat");
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 3000) {
                            throw new Exception("Timed out waiting for real AgentCompletionWatcher bubble under Application.Run");
                        }
                    } else if (phaseStep == 2) {
                        if (!(bool)Get("monitorAnimActive") && BoolProp("ChatVisible")) {
                            phaseStep = 3;
                            Form b = GetBubbleForm();
                            FakeUsageMonitorForm mon = createdMonitors[0];
                            Form backdrop = Get("monitorBackdrop") as Form;
                            Check(b != null && b.Visible, "Bubble remains visible after Usage monitor opens");
                            int zB = ZOrderIndex(b.Handle);
                            int zMon = ZOrderIndex(mon.Handle);
                            int zShelf = ZOrderIndex(f.Handle);
                            int zBd = ZOrderIndex(backdrop.Handle);
                            Check(zB >= 0 && zB < zMon && zMon < zShelf && zShelf < zBd,
                                "Opening monitor keeps bubble above monitor, Shelf, and backdrop (" + zB + "<" + zMon + "<" + zShelf + "<" + zBd + ")");

                            mon.Activate();
                            Application.DoEvents();
                            zB = ZOrderIndex(b.Handle);
                            zMon = ZOrderIndex(mon.Handle);
                            Check(zB >= 0 && zB < zMon,
                                "Activating Usage monitor keeps bubble in front of monitor (" + zB + "<" + zMon + ")");

                            f.Activate();
                            Application.DoEvents();
                            zB = ZOrderIndex(b.Handle);
                            zMon = ZOrderIndex(mon.Handle);
                            zShelf = ZOrderIndex(f.Handle);
                            Check(zB >= 0 && zB < zMon && zMon < zShelf,
                                "Activating Shelf keeps bubble in front of monitor and Shelf (" + zB + "<" + zMon + "<" + zShelf + ")");

                            // Dismiss and trigger a fresh completion while monitor is already open
                            b.GetType().GetMethod("DismissImmediate", flags).Invoke(b, null);
                            IntPtr dbW = OpenIsolatedTestDb(fakeDbPath);
                            string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                            ExecIsolatedTestDb(dbW, "INSERT INTO orchestration_v2_projection_runs VALUES ('iso_r2','iso_t2','iso_pt2','gemini','completed','" + ts + "');");
                            ExecIsolatedTestDb(dbW, "INSERT INTO orchestration_v2_projection_messages VALUES ('iso_m2','iso_r2','iso_t2','assistant',0,'{\"text\":\"Isolated open-monitor bubble check\"}','" + ts + "');");
                            sqlite3_close_v2(dbW);
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 1500) {
                            throw new Exception("Timed out waiting for Usage monitor to open");
                        }
                    } else if (phaseStep == 3) {
                        Form b = GetBubbleForm();
                        if (b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 235.0) {
                            phaseStep = 4;
                            FakeUsageMonitorForm mon = createdMonitors[0];
                            Rectangle monRect = LiveFormBounds(mon);
                            Rectangle bubOpen = LiveFormBounds(b);
                            Check(a.Contains(bubOpen) && !bubOpen.IntersectsWith(monRect),
                                "Open-monitor bubble sits outside monitor bounds (" + bubOpen + " vs " + monRect + ")");
                            VerifyBubbleRenderedOnScreen(b, "Open-monitor");

                            // Right-click 'Test notification' with monitor OPEN
                            Run("MenuAt", new Point(4, 4), -1);
                            Application.DoEvents();
                            var menuStrip = (ContextMenuStrip)Get("menu");
                            ToolStripItem testItem = FindContextMenuItem(menuStrip, "Test notification");
                            Check(testItem != null, "Context menu includes 'Test notification' item");
                            b.GetType().GetMethod("DismissImmediate", flags).Invoke(b, null);
                            testItem.PerformClick();
                            Application.DoEvents();
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 3000) {
                            throw new Exception("Timed out waiting for open-monitor AgentCompletionWatcher bubble");
                        }
                    } else if (phaseStep == 4) {
                        Form b = GetBubbleForm();
                        if (b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 235.0) {
                            phaseStep = 5;
                            FakeUsageMonitorForm mon = createdMonitors[0];
                            Check(ZOrderIndex(b.Handle) < ZOrderIndex(mon.Handle),
                                "'Test notification' with monitor open stays above monitor after menu closes");
                            VerifyBubbleRenderedOnScreen(b, "Test notification (monitor open)");

                            // Close monitor and test 'Test notification' with monitor CLOSED and Agent notifications OFF
                            RunAny("ToggleChat");
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 1500) {
                            throw new Exception("Timed out waiting for Test notification bubble (monitor open)");
                        }
                    } else if (phaseStep == 5) {
                        if (!(bool)Get("monitorAnimActive") && !BoolProp("ChatVisible")) {
                            phaseStep = 6;
                            Form b = GetBubbleForm();
                            Run("MenuAt", new Point(4, 4), -1);
                            Application.DoEvents();
                            var menuStrip = (ContextMenuStrip)Get("menu");
                            ToolStripMenuItem notifyToggle = FindContextMenuItem(menuStrip, "Agent notifications") as ToolStripMenuItem;
                            notifyToggle.PerformClick();
                            Application.DoEvents();
                            Check(!b.Visible, "Notifications muted before Test notification preview");

                            Run("MenuAt", new Point(4, 4), -1);
                            Application.DoEvents();
                            menuStrip = (ContextMenuStrip)Get("menu");
                            ToolStripItem testItem = FindContextMenuItem(menuStrip, "Test notification");
                            testItem.PerformClick();
                            Application.DoEvents();
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 1500) {
                            throw new Exception("Timed out waiting for Usage monitor to close");
                        }
                    } else if (phaseStep == 6) {
                        Form b = GetBubbleForm();
                        if (b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 235.0) {
                            phaseStep = 7;
                            VerifyBubbleRenderedOnScreen(b, "Test notification (monitor closed)");
                            Check((string)BubbleProp(b, "CurrentPreview") != "",
                                "Test notification shows sample preview when Show reply previews is ON");

                            // With Show reply previews OFF, Test notification previews compact pill
                            Run("MenuAt", new Point(4, 4), -1);
                            Application.DoEvents();
                            var menuStrip = (ContextMenuStrip)Get("menu");
                            ToolStripMenuItem previewToggle = FindContextMenuItem(menuStrip, "Show reply previews") as ToolStripMenuItem;
                            previewToggle.PerformClick();
                            Application.DoEvents();
                            b.GetType().GetMethod("DismissImmediate", flags).Invoke(b, null);

                            Run("MenuAt", new Point(4, 4), -1);
                            Application.DoEvents();
                            menuStrip = (ContextMenuStrip)Get("menu");
                            FindContextMenuItem(menuStrip, "Test notification").PerformClick();
                            Application.DoEvents();
                            waitWatch.Restart();
                        } else if (waitWatch.ElapsedMilliseconds > 1500) {
                            throw new Exception("Timed out waiting for Test notification bubble (monitor closed)");
                        }
                    } else if (phaseStep == 7) {
                        Form b = GetBubbleForm();
                        if (b != null && b.Visible && (double)BubbleProp(b, "CurrentAlpha") > 235.0) {
                            phaseStep = 8;
                            Check((string)BubbleProp(b, "DisplayText") == "Codex finished",
                                "Test notification respects Show reply previews OFF with compact pill");
                            VerifyBubbleRenderedOnScreen(b, "Test notification (compact pill)");
                            driverDone = true;
                            driver.Stop();
                            focusOwner.Close();
                            f.Close();
                        } else if (waitWatch.ElapsedMilliseconds > 1500) {
                            throw new Exception("Timed out waiting for Test notification compact pill");
                        }
                    }
                } catch (Exception ex) {
                    driverDone = true;
                    loopErrors.Add(ex);
                    driver.Stop();
                    if (!focusOwner.IsDisposed) focusOwner.Close();
                    if (!f.IsDisposed) f.Close();
                } finally {
                    if (!driverDone && !f.IsDisposed) driver.Enabled = true;
                }
            };

            driver.Start();
            Application.Run(f);
            if (loopErrors.Count > 0) throw loopErrors[0];

            // Verify left-monitor negative coordinates (-1600, 0) ComputeBounds + live secondary screen if present
            Type bubbleType = asm.GetType("CompletionBubble");
            Type edgeEnum = bubbleType.GetNestedType("AnchorEdge", BindingFlags.NonPublic | BindingFlags.Public);
            MethodInfo computeBounds = bubbleType.GetMethod("ComputeBounds", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Rectangle leftWork = new Rectangle(-1600, 0, 1600, 1152);
            Rectangle leftTab = new Rectangle(-1600, 500, 18, 160);
            Rectangle rightTabOnLeftMon = new Rectangle(-18, 500, 18, 160);
            Rectangle leftRes = (Rectangle)computeBounds.Invoke(null, new object[] {
                new Size(264, 58), Enum.ToObject(edgeEnum, 0), leftTab, leftWork, Rectangle.Empty
            });
            Rectangle rightRes = (Rectangle)computeBounds.Invoke(null, new object[] {
                new Size(264, 58), Enum.ToObject(edgeEnum, 1), rightTabOnLeftMon, leftWork, Rectangle.Empty
            });
            Check(leftWork.Contains(leftRes) && !leftRes.IntersectsWith(leftTab),
                "Left monitor (-1600,0) left-edge bubble bounds stay inside work area (" + leftRes + ")");
            Check(leftWork.Contains(rightRes) && !rightRes.IntersectsWith(rightTabOnLeftMon),
                "Left monitor (-1600,0) right-edge bubble bounds stay inside work area (" + rightRes + ")");

            Screen secondaryLeft = null;
            foreach (Screen sc in Screen.AllScreens) {
                if (sc.WorkingArea.X < 0) { secondaryLeft = sc; break; }
            }
            if (secondaryLeft != null) {
                agentFactoryField.SetValue(null, (Func<Action<string, string>, IDisposable>)(cb => new FakeAgentCompletionWatcher(cb)));
                Open(Path.GetFullPath(@"work\notifyleft" + Guid.NewGuid().ToString("N")));
                Rectangle lw = secondaryLeft.WorkingArea;
                Run("MoveTo", new Point(lw.Left, lw.Top + lw.Height / 2));
                Run("MenuAt", new Point(4, 4), -1);
                Application.DoEvents();
                FindContextMenuItem((ContextMenuStrip)Get("menu"), "Test notification").PerformClick();
                PumpUntil(() => {
                    Form lb = GetBubbleForm();
                    return lb != null && lb.Visible && (double)BubbleProp(lb, "CurrentAlpha") > 235.0;
                }, 1000);
                Form leftBubble = GetBubbleForm();
                Check(lw.Contains(LiveFormBounds(leftBubble)),
                    "Secondary left monitor live bubble sits inside negative-X working area (" + LiveFormBounds(leftBubble) + ")");
                VerifyBubbleRenderedOnScreen(leftBubble, "Secondary left monitor");
                f.Close();
            }
        } finally {
            disableWatcherField.SetValue(null, prevDisableWatcher);
            agentFactoryField.SetValue(null, null);
            legacyFactoryField.SetValue(null, null);
            t3OverrideField.SetValue(null, null);
            codexOverrideField.SetValue(null, null);
            if (f != null && !f.IsDisposed) f.Close();
        }
    }
}
