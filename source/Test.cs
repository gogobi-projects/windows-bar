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

    [StructLayout(LayoutKind.Sequential)]
    struct RECT {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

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
        Pump(65);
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
        f.Close();
    }
}
