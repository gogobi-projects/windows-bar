using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

class TabPulseTest
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    const uint QS_ALLINPUT = 0x04FF;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);

    sealed class FakeMonitorForm : Form
    {
        public FakeMonitorForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Size = new Size(342, 230);
        }
    }

    static Assembly asm;
    static Type shelfType;
    static Form shelf;
    static readonly Stopwatch totalWatch = Stopwatch.StartNew();
    const int MaxTestDurationMs = 25000;

    static void CheckBudget(string context)
    {
        if (totalWatch.ElapsedMilliseconds > MaxTestDurationMs)
            throw new TimeoutException("TabPulseTest exceeded " + MaxTestDurationMs + "ms budget during " + context);
    }

    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("TabPulseTest failed: " + msg);
        Console.WriteLine(msg + " OK");
    }

    static object Get(string name)
    {
        return shelfType.GetField(name, Flags).GetValue(shelf);
    }

    static void Set(string name, object value)
    {
        shelfType.GetField(name, Flags).SetValue(shelf, value);
    }

    static object Run(string name, params object[] args)
    {
        return shelfType.GetMethod(name, Flags).Invoke(shelf, args);
    }

    static int Prop(string name)
    {
        return (int)shelfType.GetProperty(name, Flags).GetValue(shelf, null);
    }

    static bool AnimEnabled()
    {
        object anim = Get("animation");
        return (bool)anim.GetType().GetProperty("Enabled", Flags).GetValue(anim, null);
    }

    static bool PulseActive()
    {
        return (bool)Get("pulseActive");
    }

    static float PulseOffset()
    {
        return (float)Get("pulseOffsetPx");
    }

    static Rectangle LiveBounds()
    {
        RECT r;
        if (shelf == null || !shelf.IsHandleCreated || !GetWindowRect(shelf.Handle, out r))
            return shelf == null ? Rectangle.Empty : shelf.Bounds;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static Rectangle ScrollTrack()
    {
        return (Rectangle)Run("ScrollTrackRect");
    }

    static Rectangle ScrollThumb()
    {
        return (Rectangle)Run("ScrollThumbRect");
    }

    static Point RectCenter(Rectangle r)
    {
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    static IntPtr MakeLParam(int x, int y)
    {
        return (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
    }

    static void Pump(int ms)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            CheckBudget("Pump");
            Application.DoEvents();
            long rem = ms - sw.ElapsedMilliseconds;
            if (rem <= 0) break;
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)Math.Min(rem, 20), QS_ALLINPUT);
        }
    }

    static void PumpUntil(Func<bool> cond, int maxMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!cond())
        {
            CheckBudget("PumpUntil");
            Application.DoEvents();
            if (cond()) break;
            long rem = maxMs - sw.ElapsedMilliseconds;
            if (rem <= 0) break;
            MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)Math.Min(rem, 15), QS_ALLINPUT);
        }
    }

    static void OpenShelf(string root)
    {
        shelf = (Form)Activator.CreateInstance(shelfType, Flags, null, new object[] { root }, null);
        Set("mouseButtonsProvider", (Func<MouseButtons>)(() => MouseButtons.None));
        Set("cursorPositionProvider", (Func<Point>)(() => new Point(-20000, -20000)));
        Set("chatPanelFactory", (Func<Form>)(() => new FakeMonitorForm()));
        shelf.Show();
        Application.DoEvents();
    }

    static void CloseShelf()
    {
        if (shelf != null && !shelf.IsDisposed)
        {
            try { Set("pending", 0); } catch { }
            try { shelf.Close(); } catch { }
            try { shelf.Dispose(); } catch { }
        }
        shelf = null;
        Application.DoEvents();
    }

    static int InwardThickness(Rectangle bounds, int edgeIndex)
    {
        return (edgeIndex == 0 || edgeIndex == 1) ? bounds.Width : bounds.Height;
    }

    static bool EdgeAnchored(Rectangle bounds, Rectangle rest, int edgeIndex)
    {
        switch (edgeIndex)
        {
            case 0: return bounds.Left == rest.Left && bounds.Top == rest.Top && bounds.Height == rest.Height;
            case 1: return bounds.Right == rest.Right && bounds.Top == rest.Top && bounds.Height == rest.Height;
            case 2: return bounds.Top == rest.Top && bounds.Left == rest.Left && bounds.Width == rest.Width;
            default: return bounds.Bottom == rest.Bottom && bounds.Left == rest.Left && bounds.Width == rest.Width;
        }
    }

    static List<Rectangle> RecordPulseFrames(Point clickClient, out List<float> offsets, out List<double> elapsedMs)
    {
        var boundsList = new List<Rectangle>();
        var offsetList = new List<float>();
        var timeList = new List<double>();
        Stopwatch sw = Stopwatch.StartNew();

        Action hook = delegate
        {
            boundsList.Add(LiveBounds());
            offsetList.Add(PulseOffset());
            timeList.Add(sw.Elapsed.TotalMilliseconds);
        };
        Set("onAnimationFrame", hook);
        try
        {
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, clickClient.X, clickClient.Y, 0));
            Check(PulseActive() && AnimEnabled(), "Click starts pulse animation");
            PumpUntil(() => !PulseActive(), 450);
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, clickClient.X, clickClient.Y, 0));
            PumpUntil(() => !AnimEnabled(), 600);
        }
        finally
        {
            Set("onAnimationFrame", null);
        }

        offsets = offsetList;
        elapsedMs = timeList;
        return boundsList;
    }

    static void VerifyNoIdleFrames(string label)
    {
        int extra = 0;
        Set("onAnimationFrame", (Action)(() => extra++));
        try
        {
            Pump(120);
        }
        finally
        {
            Set("onAnimationFrame", null);
        }
        Check(!AnimEnabled() && !PulseActive() && PulseOffset() == 0f && extra == 0,
            label + " stops animation with zero idle frames");
    }

    static void TestEmptyTabAllEdgesAndHover(Rectangle area)
    {
        string root = Path.Combine(Path.GetTempPath(), "fb_tabpulse_empty_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            OpenShelf(root);
            Point[] edgePts = {
                new Point(area.Left, area.Top + area.Height / 2),
                new Point(area.Right - 1, area.Top + area.Height / 2),
                new Point(area.Left + area.Width / 2, area.Top),
                new Point(area.Left + area.Width / 2, area.Bottom - 1)
            };
            string[] edgeNames = { "Left", "Right", "Top", "Bottom" };

            for (int e = 0; e < edgePts.Length; e++)
            {
                Run("MoveTo", edgePts[e]);
                Run("Expand", false);
                PumpUntil(() => !AnimEnabled(), 500);
                Rectangle rest = LiveBounds();
                int restThick = InwardThickness(rest, e);

                // Click while already hovered/expanded empty tab (openness=1, 30px -> 34px -> 30px)
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Rectangle expandedEmpty = LiveBounds();
                int expandedThick = InwardThickness(expandedEmpty, e);
                Check(expandedThick >= 28 && expandedThick <= 32, edgeNames[e] + " empty expanded rest=" + expandedThick);

                var offsets = new List<float>();
                var times = new List<double>();
                var frames = new List<Rectangle>();
                Stopwatch sw = Stopwatch.StartNew();
                Set("onAnimationFrame", (Action)(() => {
                    offsets.Add(PulseOffset());
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    frames.Add(LiveBounds());
                }));

                Point clickPt = RectCenter(new Rectangle(0, 0, expandedEmpty.Width, expandedEmpty.Height));
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, clickPt.X, clickPt.Y, 0));
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, clickPt.X, clickPt.Y, 0));
                PumpUntil(() => !AnimEnabled(), 450);
                Set("onAnimationFrame", null);

                float peak = 0f;
                int peakIdx = -1;
                int maxThick = 0;
                for (int k = 0; k < offsets.Count; k++)
                {
                    if (offsets[k] > peak) { peak = offsets[k]; peakIdx = k; }
                    int thick = InwardThickness(frames[k], e);
                    if (thick > maxThick) maxThick = thick;
                    Check(EdgeAnchored(frames[k], expandedEmpty, e),
                        edgeNames[e] + " empty pulse preserves edge anchor at frame " + k);
                }

                Check(offsets.Count >= 6, edgeNames[e] + " empty pulse sampled >=6 frames (" + offsets.Count + ")");
                Check(peak >= 3.5f && peak <= 4.1f && maxThick == expandedThick + 4,
                    edgeNames[e] + " empty pulse reaches ~4px inward peak (" + peak.ToString("F2") + "px, maxThick=" + maxThick + ")");
                Check(peakIdx > 0 && peakIdx < offsets.Count - 1,
                    edgeNames[e] + " empty pulse expands then contracts (peakIdx=" + peakIdx + "/" + offsets.Count + ")");
                Check(offsets[offsets.Count - 1] == 0f && LiveBounds() == expandedEmpty,
                    edgeNames[e] + " empty pulse returns to exact rest");
                double totalMs = times[times.Count - 1];
                Check(totalMs >= 140.0 && totalMs <= 260.0,
                    edgeNames[e] + " empty pulse duration ~180ms (" + totalMs.ToString("F1") + "ms)");
                VerifyNoIdleFrames(edgeNames[e] + " empty expanded");

                // Click during empty hover expansion (mid-transition)
                Run("Expand", false);
                PumpUntil(() => !AnimEnabled(), 400);
                Run("Expand", true);
                Pump(40);
                Check(AnimEnabled() && (double)Get("openness") > 0.0 && (double)Get("openness") < 1.0,
                    edgeNames[e] + " empty hover mid-expansion");
                Rectangle midRect = LiveBounds();
                Point midClick = RectCenter(new Rectangle(0, 0, midRect.Width, midRect.Height));
                float midPeak = 0f;
                string frameErr = null;
                Set("onAnimationFrame", (Action)(() => {
                    if (frameErr != null) return;
                    float o = PulseOffset();
                    if (o > midPeak) midPeak = o;
                    if (!EdgeAnchored(LiveBounds(), rest, e))
                        frameErr = edgeNames[e] + " mid-hover pulse lost edge anchor";
                }));
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, midClick.X, midClick.Y, 0));
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, midClick.X, midClick.Y, 0));
                PumpUntil(() => !AnimEnabled(), 600);
                Set("onAnimationFrame", null);
                Check(frameErr == null, frameErr ?? (edgeNames[e] + " mid-hover anchor invariant"));
                Check(midPeak >= 3.5f && PulseOffset() == 0f && LiveBounds() == expandedEmpty,
                    edgeNames[e] + " empty mid-hover pulse peaks (" + midPeak.ToString("F2") + "px) and settles cleanly");
                VerifyNoIdleFrames(edgeNames[e] + " empty mid-hover");
            }
        }
        finally
        {
            CloseShelf();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    static void TestWithFilesEdgesCornersAndExclusions(Rectangle area)
    {
        string root = Path.Combine(Path.GetTempPath(), "fb_tabpulse_files_" + Guid.NewGuid().ToString("N"));
        string src = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllText(Path.Combine(src, "item-" + i + ".txt"), "Item " + i);
        }

        try
        {
            OpenShelf(root);
            var drop = new DragEventArgs(
                new DataObject(DataFormats.FileDrop, new[] {
                    Path.Combine(src, "item-0.txt"),
                    Path.Combine(src, "item-1.txt"),
                    Path.Combine(src, "item-2.txt"),
                    Path.Combine(src, "item-3.txt")
                }),
                0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
            Run("OnDragEnter", drop);
            Run("OnDragDrop", drop);
            PumpUntil(() => ((FileSystemInfo[])Get("files")).Length == 4, 3000);
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 500);

            // 1. Expanded shelf rail click and empty margin click preserve card screen positions & hit-testing on all 4 edges
            Point[] edgePts = {
                new Point(area.Left, area.Top + area.Height / 2),
                new Point(area.Right - 1, area.Top + area.Height / 2),
                new Point(area.Left + area.Width / 2, area.Top),
                new Point(area.Left + area.Width / 2, area.Bottom - 1)
            };
            string[] edgeNames = { "Left", "Right", "Top", "Bottom" };

            for (int e = 0; e < edgePts.Length; e++)
            {
                Run("MoveTo", edgePts[e]);
                Run("Expand", true);
                PumpUntil(() => !AnimEnabled(), 500);
                Run("Expand", true);

                Rectangle expRest = LiveBounds();
                int count = Prop("CardCount");
                var expectedCardScreen = new Rectangle[count];
                for (int s = 0; s < count; s++)
                {
                    Rectangle cr = (Rectangle)Run("CardRect", s);
                    expectedCardScreen[s] = new Rectangle(expRest.X + cr.X, expRest.Y + cr.Y, cr.Width, cr.Height);
                }
                Rectangle dsRest = (Rectangle)Get("dragStrip");
                Rectangle expectedStripScreen = new Rectangle(expRest.X + dsRest.X, expRest.Y + dsRest.Y, dsRest.Width, dsRest.Height);

                // Find a rail click point outside scrollbar hit rect (in the 28px end margin)
                Rectangle sbTrack = ScrollTrack();
                Point railClick = (e == 0 || e == 1)
                    ? new Point(dsRest.X + dsRest.Width / 2, dsRest.Y + 4)
                    : new Point(dsRest.X + 4, dsRest.Y + dsRest.Height / 2);
                Check(dsRest.Contains(railClick) && (sbTrack.IsEmpty || !sbTrack.Contains(railClick)),
                    edgeNames[e] + " found rail click outside scrollbar");

                float railPeak = 0f;
                int maxThick = 0;
                string railErr = null;
                Set("onAnimationFrame", (Action)(() => {
                    if (railErr != null) return;
                    float o = PulseOffset();
                    if (o > railPeak) railPeak = o;
                    Rectangle cur = LiveBounds();
                    int thick = InwardThickness(cur, e);
                    if (thick > maxThick) maxThick = thick;
                    if (!EdgeAnchored(cur, expRest, e)) {
                        railErr = edgeNames[e] + " expanded rail pulse lost outer edge anchor";
                        return;
                    }
                    for (int s = 0; s < count; s++)
                    {
                        Rectangle cr = (Rectangle)Run("CardRect", s);
                        Rectangle scr = new Rectangle(cur.X + cr.X, cur.Y + cr.Y, cr.Width, cr.Height);
                        if (scr != expectedCardScreen[s]) {
                            railErr = edgeNames[e] + " card " + s + " screen rect shifted during rail pulse (" + scr + " vs " + expectedCardScreen[s] + ")";
                            return;
                        }
                    }
                    Rectangle dsCur = (Rectangle)Get("dragStrip");
                    Rectangle stripScr = new Rectangle(cur.X + dsCur.X, cur.Y + dsCur.Y, dsCur.Width, dsCur.Height);
                    if (stripScr != expectedStripScreen) {
                        railErr = edgeNames[e] + " dragStrip screen rect shifted during rail pulse";
                    }
                }));
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, railClick.X, railClick.Y, 0));
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, railClick.X, railClick.Y, 0));
                PumpUntil(() => !AnimEnabled(), 450);
                Set("onAnimationFrame", null);
                Check(railErr == null, railErr ?? (edgeNames[e] + " expanded rail card/strip stability"));
                Check(railPeak >= 3.5f && maxThick == InwardThickness(expRest, e) + 4 && LiveBounds() == expRest,
                    edgeNames[e] + " expanded rail pulse peaks ~4px and returns to rest");

                // Empty shelf margin click (inside body, outside cards)
                Rectangle b = (Rectangle)Get("body");
                Point marginClick = new Point(b.X + 4, b.Y + b.Height / 2);
                if (e == 0) marginClick = new Point(b.Right - 5, b.Y + b.Height / 2);
                else if (e == 2) marginClick = new Point(b.X + b.Width / 2, b.Bottom - 5);
                else if (e == 3) marginClick = new Point(b.X + b.Width / 2, b.Y + 4);
                Check((int)Run("Hit", marginClick) == -1 && (bool)Run("ContainsShelfPoint", marginClick),
                    edgeNames[e] + " margin click misses cards");

                float marginPeak = 0f;
                Set("onAnimationFrame", (Action)(() => {
                    float o = PulseOffset();
                    if (o > marginPeak) marginPeak = o;
                }));
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, marginClick.X, marginClick.Y, 0));
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, marginClick.X, marginClick.Y, 0));
                PumpUntil(() => !AnimEnabled(), 450);
                Set("onAnimationFrame", null);
                Check(marginPeak >= 3.5f && LiveBounds() == expRest,
                    edgeNames[e] + " empty shelf margin click pulses ~4px and returns to rest");

                // File card click NEVER pulses
                Rectangle c0 = (Rectangle)Run("CardRect", 0);
                Point c0Pt = RectCenter(c0);
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, c0Pt.X, c0Pt.Y, 0));
                Check(!PulseActive() && !AnimEnabled() && PulseOffset() == 0f && Get("mode").ToString() == "File",
                    edgeNames[e] + " file card click does not pulse");
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, c0Pt.X, c0Pt.Y, 0));

                // Scrollbar click NEVER pulses
                Point sbPt = RectCenter(ScrollThumb());
                Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, sbPt.X, sbPt.Y, 0));
                Check(!PulseActive() && !AnimEnabled() && PulseOffset() == 0f && Get("mode").ToString() == "Scroll",
                    edgeNames[e] + " scrollbar click does not pulse");
                Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, sbPt.X, sbPt.Y, 0));
            }

            // 2. Right edge: music control & music card clicks NEVER pulse; collapsed music rail DOES pulse
            Run("MoveTo", new Point(area.Right - 1, area.Top + area.Height / 2));
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
            Set("simulatedMusicAvailable", true);
            Set("simulatedMusicPlaying", true);
            Run("SyncMusicState");

            Rectangle collapsedMusicRest = LiveBounds();
            Rectangle compactRectRest = (Rectangle)Get("compactMusicRect");
            Rectangle compactScreenRest = new Rectangle(
                collapsedMusicRest.X + compactRectRest.X,
                collapsedMusicRest.Y + compactRectRest.Y,
                compactRectRest.Width,
                compactRectRest.Height);

            float compactPeak = 0f;
            string musicErr = null;
            Set("onAnimationFrame", (Action)(() => {
                if (musicErr != null) return;
                float o = PulseOffset();
                if (o > compactPeak) compactPeak = o;
                Rectangle cur = LiveBounds();
                Rectangle cr = (Rectangle)Get("compactMusicRect");
                if (!cr.IsEmpty)
                {
                    Rectangle cScr = new Rectangle(cur.X + cr.X, cur.Y + cr.Y, cr.Width, cr.Height);
                    if (cScr != compactScreenRest)
                        musicErr = "Collapsed music content shifted: " + cScr + " vs " + compactScreenRest;
                }
            }));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, collapsedMusicRest.Width / 2, collapsedMusicRest.Height / 2, 0));
            PumpUntil(() => !PulseActive(), 450);
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, collapsedMusicRest.Width / 2, collapsedMusicRest.Height / 2, 0));
            PumpUntil(() => !AnimEnabled(), 600);
            Set("onAnimationFrame", null);
            Check(musicErr == null, musicErr ?? "Collapsed music content stayed edge-anchored during pulse");
            Check(compactPeak >= 3.5f, "Collapsed music rail click pulses (" + compactPeak.ToString("F2") + "px)");

            Run("Expand", true);
            PumpUntil(() => !AnimEnabled(), 500);
            Run("Expand", true);
            Point musicCenter = RectCenter((Rectangle)Run("CardRect", 0));

            Set("musicClickHook", (Func<Point, Rectangle, bool>)((pt, rect) => rect.Contains(pt)));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));
            Check(!PulseActive() && !AnimEnabled() && PulseOffset() == 0f, "Music control click does not pulse");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));

            Set("musicClickHook", (Func<Point, Rectangle, bool>)((pt, rect) => false));
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));
            Check(!PulseActive() && !AnimEnabled() && PulseOffset() == 0f && Get("mode").ToString() == "Handle",
                "Music card surface click does not pulse while keeping Handle mode");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, musicCenter.X, musicCenter.Y, 0));
            Set("musicClickHook", null);
            Set("simulatedMusicAvailable", false);
            Run("SyncMusicState");

            // 3. Cancel pulse immediately when dragging begins
            Run("Expand", false);
            Set("suppressHoverUntilCollapsed", true);
            PumpUntil(() => !AnimEnabled() && (double)Get("openness") == 0.0, 400);
            Set("suppressHoverUntilCollapsed", false);
            Check(!(bool)Get("expanded") && (double)Get("openness") == 0.0, "Shelf collapsed before drag-cancel test");
            Rectangle dragStartBounds = LiveBounds();
            Point dragPt = new Point(dragStartBounds.Width / 2, dragStartBounds.Height / 2);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, dragPt.X, dragPt.Y, 0));
            Check(Get("mode").ToString() == "Handle", "Drag-cancel press enters Handle mode (never File/OLE drag)");
            Pump(35);
            Check(PulseActive() && PulseOffset() > 0f && Get("mode").ToString() == "Handle",
                "Pulse active before drag threshold (" + PulseOffset().ToString("F2") + "px)");
            Run("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, dragPt.X, dragPt.Y + 14, 0));
            Check(!PulseActive() && PulseOffset() == 0f && Get("mode").ToString() == "Moving",
                "Dragging cancels pulse immediately");
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, dragPt.X, dragPt.Y + 14, 0));
            Check(Get("mode").ToString() == "Idle", "Drag-cancel release returns to Idle");
            VerifyNoIdleFrames("After drag cancel");

            // 4. Corner wrap collapsed & mid-morph pulse + cutout preservation
            Run("MoveTo", new Point(area.Right - 1, area.Top));
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
            Rectangle cornerRest = LiveBounds();
            float cornerPeak = 0f;
            string cornerErr = null;
            Set("onAnimationFrame", (Action)(() => {
                if (cornerErr != null) return;
                float o = PulseOffset();
                if (o > cornerPeak) cornerPeak = o;
                Rectangle cur = LiveBounds();
                if (cur.Right != area.Right || cur.Top != area.Top)
                    cornerErr = "Corner pulse lost edge anchor: " + cur;
                else if ((bool)Run("ContainsShelfPoint", new Point(4, cur.Height - 5)))
                    cornerErr = "Corner pulse leaked exterior cutout";
            }));
            Point cornerGrab = new Point(cornerRest.Width - 5, 5);
            Run("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, cornerGrab.X, cornerGrab.Y, 0));
            PumpUntil(() => !PulseActive(), 450);
            Run("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, cornerGrab.X, cornerGrab.Y, 0));
            PumpUntil(() => !AnimEnabled(), 600);
            Set("onAnimationFrame", null);
            Check(cornerErr == null, cornerErr ?? "Corner pulse preserved anchor and cutout");
            Check(cornerPeak >= 3.5f && PulseOffset() == 0f, "Corner pulse peaks (" + cornerPeak.ToString("F2") + "px) and returns to rest");

            // 5. Double-click Usage monitor toggle still works cleanly after pulse implementation
            Run("MoveTo", new Point(area.Right - 1, area.Top + area.Height / 2));
            Run("Expand", false);
            PumpUntil(() => !AnimEnabled(), 400);
            Rectangle railRect = LiveBounds();
            Point dblPt = new Point(railRect.Width / 2, railRect.Height / 2);
            MethodInfo wndProc = shelfType.GetMethod("WndProc", Flags);
            IntPtr lp1 = MakeLParam(dblPt.X, dblPt.Y);
            wndProc.Invoke(shelf, new object[] { Message.Create(shelf.Handle, 0x0201, (IntPtr)1, lp1) });
            wndProc.Invoke(shelf, new object[] { Message.Create(shelf.Handle, 0x0202, IntPtr.Zero, lp1) });
            Pump(20);
            Rectangle railRect2 = LiveBounds();
            Point dblPt2 = new Point(dblPt.X + (railRect.X - railRect2.X), dblPt.Y);
            IntPtr lp2 = MakeLParam(dblPt2.X, dblPt2.Y);
            wndProc.Invoke(shelf, new object[] { Message.Create(shelf.Handle, 0x0203, (IntPtr)1, lp2) });
            wndProc.Invoke(shelf, new object[] { Message.Create(shelf.Handle, 0x0202, IntPtr.Zero, lp2) });
            PumpUntil(() => !AnimEnabled(), 500);
            bool chatVisible = (bool)shelfType.GetProperty("ChatVisible", Flags).GetValue(shelf, null);
            Check(chatVisible && LiveBounds() == railRect, "Double-click toggles Usage monitor and shelf settles at rest");
        }
        finally
        {
            CloseShelf();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();

        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: TabPulseTest.exe <path to FileBank.exe>");
            return 2;
        }

        Environment.SetEnvironmentVariable("FILEBANK_NO_REAL_MUSIC", "1");
        Environment.SetEnvironmentVariable("FILEBANK_NO_REAL_CODEX_WATCHER", "1");

        try
        {
            asm = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            shelfType = asm.GetType("Shelf");
            FieldInfo disableMusic = shelfType.GetField("disableRealMusic", StaticFlags);
            if (disableMusic != null) disableMusic.SetValue(null, true);
            FieldInfo disableWatcher = shelfType.GetField("disableRealCodexWatcher", StaticFlags);
            if (disableWatcher != null) disableWatcher.SetValue(null, true);

            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            TestEmptyTabAllEdgesAndHover(area);
            TestWithFilesEdgesCornersAndExclusions(area);
            Console.WriteLine("tab_pulse_test_passed=true");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
        finally
        {
            CloseShelf();
        }
    }
}
