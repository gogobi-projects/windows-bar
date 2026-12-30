using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

class HoverRepro
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    const int WM_NCHITTEST = 0x0084;
    const int WM_NCMOUSEMOVE = 0x00A0;
    const int WM_NCMOUSELEAVE = 0x02A2;
    const int WM_MOUSEMOVE = 0x0200;
    const int WM_MOUSELEAVE = 0x02A3;
    const int WM_MOUSEHOVER = 0x02A1;
    const int HTTRANSPARENT = -1;
    const int HTCLIENT = 1;
    const uint TME_HOVER = 0x00000001;
    const uint TME_LEAVE = 0x00000002;
    const uint TME_NONCLIENT = 0x00000010;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int SWP_NOSIZE = 0x0001;
    const int SWP_NOMOVE = 0x0002;
    const int SWP_NOZORDER = 0x0004;
    const int SWP_NOACTIVATE = 0x0010;
    const uint QS_ALLINPUT = 0x04FF;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    static extern int MsgWaitForMultipleObjects(int nCount, IntPtr[] pHandles, bool bWaitAll, uint dwMilliseconds, uint dwWakeMask);

    static IntPtr MakeLParam(int x, int y)
    {
        return (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
    }

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("HoverRepro assertion failed: " + msg);
    }

    static void PumpMs(int ms)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            Application.DoEvents();
            long rem = ms - sw.ElapsedMilliseconds;
            if (rem <= 0) break;
            MsgWaitForMultipleObjects(0, null, false, (uint)Math.Min(rem, 20), QS_ALLINPUT);
        }
    }

    static void PumpUntil(Func<bool> cond, int maxMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!cond())
        {
            Application.DoEvents();
            if (cond()) break;
            long rem = maxMs - sw.ElapsedMilliseconds;
            if (rem <= 0) break;
            MsgWaitForMultipleObjects(0, null, false, (uint)Math.Min(rem, 15), QS_ALLINPUT);
        }
    }

    sealed class BackdropWindow : Form
    {
        public int MouseMoveCount;
        public int MouseLeaveCount;
        public int MouseHoverCount;
        public bool IsHovered;
        public bool HoverPopupShown;
        bool tracking;

        public BackdropWindow(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Bounds = bounds;
            BackColor = Color.FromArgb(30, 60, 110);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void ArmTracking()
        {
            if (tracking || !IsHandleCreated || IsDisposed) return;
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
                dwFlags = TME_LEAVE | TME_HOVER,
                hwndTrack = Handle,
                dwHoverTime = 40
            };
            if (TrackMouseEvent(ref tme))
                tracking = true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEMOVE)
            {
                MouseMoveCount++;
                IsHovered = true;
                ArmTracking();
            }
            else if (m.Msg == WM_MOUSEHOVER)
            {
                MouseHoverCount++;
                HoverPopupShown = true;
            }
            else if (m.Msg == WM_MOUSELEAVE)
            {
                tracking = false;
                MouseLeaveCount++;
                IsHovered = false;
                HoverPopupShown = false;
            }
            base.WndProc(ref m);
        }
    }

    static int HitTestHwnd(IntPtr hwnd, Point screenPt)
    {
        return SendMessage(hwnd, WM_NCHITTEST, IntPtr.Zero, MakeLParam(screenPt.X, screenPt.Y)).ToInt32();
    }

    static Rectangle ComputeTestAreaForCursor(Point cursor, out bool useTop, out int posFraction10000)
    {
        Screen scr = Screen.FromPoint(cursor);
        useTop = cursor.Y >= scr.Bounds.Top + 70;
        int areaW = 520;
        int areaH = 300;
        int areaX = Math.Max(scr.Bounds.Left, Math.Min(scr.Bounds.Right - areaW, cursor.X - areaW / 2));
        int areaY = useTop ? cursor.Y - 70 : cursor.Y - 230;
        double frac = Math.Max(0.1, Math.Min(0.9, (double)(cursor.X - areaX) / areaW));
        posFraction10000 = (int)Math.Round(frac * 10000.0);
        return new Rectangle(areaX, areaY, areaW, areaH);
    }

    static void RunAlphaAndHitTestRegression(string exePath)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_hover_audit_" + Guid.NewGuid().ToString("N"));
        string bankRoot = Path.Combine(tempRoot, "FileBankData");
        Directory.CreateDirectory(Path.Combine(bankRoot, "Files", "0639000000000000101", "Trip photos"));
        File.WriteAllText(Path.Combine(bankRoot, "Files", "0639000000000000102_note.fbnote"), "Sample note text\nLine 2");
        using (var png = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(png))
            {
                g.Clear(Color.Transparent);
                g.FillEllipse(Brushes.DeepSkyBlue, 12, 12, 40, 40);
            }
            png.Save(Path.Combine(bankRoot, "Files", "0639000000000000103_pic.png"), ImageFormat.Png);
        }
        File.WriteAllLines(Path.Combine(bankRoot, "dock.txt"), new string[] {
            "2",
            "5000",
            Screen.PrimaryScreen.DeviceName
        });

        Assembly asm = Assembly.LoadFrom(exePath);
        Type shelfType = asm.GetType("Shelf");
        Form shelf = (Form)Activator.CreateInstance(shelfType, Flags, null, new object[] { bankRoot }, null);
        BackdropWindow behind = null;
        try
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            behind = new BackdropWindow(new Rectangle(area.Left + area.Width / 2 - 260, area.Top, 520, 240));
            behind.TopMost = true;
            behind.Show();

            shelf.Show();
            SetWindowPos(shelf.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            SetWindowPos(behind.Handle, shelf.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            PumpMs(60);

            ((System.Windows.Forms.Timer)shelfType.GetField("timer", Flags).GetValue(shelf)).Stop();
            object anim = shelfType.GetField("animation", Flags).GetValue(shelf);
            anim.GetType().GetMethod("Stop", Flags).Invoke(anim, null);
            shelfType.GetField("modal", Flags).SetValue(shelf, true);
            shelfType.GetField("simulatedMusicAvailable", Flags).SetValue(shelf, true);
            shelfType.GetMethod("SyncMusicState", Flags).Invoke(shelf, null);

            MethodInfo mArrange = shelfType.GetMethod("Arrange", Flags);
            MethodInfo mContains = shelfType.GetMethod("ContainsShelfPoint", Flags);
            FieldInfo fOpenness = shelfType.GetField("openness", Flags);
            FieldInfo fExpanded = shelfType.GetField("expanded", Flags);
            FieldInfo fSurfaceBitmap = shelfType.GetField("surfaceBitmap", Flags);
            FieldInfo fLastRailRect = shelfType.GetField("lastRailRect", Flags);
            FieldInfo fBody = shelfType.GetField("body", Flags);

            double[] phases = new double[] { 0.25, 0.50, 0.75, 1.00 };
            foreach (double op in phases)
            {
                fExpanded.SetValue(shelf, true);
                fOpenness.SetValue(shelf, op);
                if (op == 1.00)
                {
                    shelfType.GetField("hover", Flags).SetValue(shelf, 1);
                    shelfType.GetField("selected", Flags).SetValue(shelf, 2);
                }
                mArrange.Invoke(shelf, null);

                Bitmap bmp = (Bitmap)fSurfaceBitmap.GetValue(shelf);
                Rectangle railRect = (Rectangle)fLastRailRect.GetValue(shelf);
                Rectangle body = (Rectangle)fBody.GetValue(shelf);

                int zeroInShelf = 0;
                int zeroInterior = 0;
                int interiorBadHt = 0;
                int interiorWrongWfp = 0;
                var zeroPts = new List<string>();

                BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    byte[] buf = new byte[stride * bmp.Height];
                    Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        for (int x = 0; x < bmp.Width; x++)
                        {
                            bool inShelf = (bool)mContains.Invoke(shelf, new object[] { new Point(x, y) });
                            byte a = buf[y * stride + x * 4 + 3];
                            if (inShelf && a == 0)
                            {
                                zeroInShelf++;
                                if (zeroPts.Count < 8) zeroPts.Add(string.Format("({0},{1})", x, y));
                                if (x >= 2 && x < bmp.Width - 2 && y < bmp.Height - 18) zeroInterior++;
                            }
                            if (inShelf && x >= 4 && x < bmp.Width - 4 && y < bmp.Height - 18)
                            {
                                Point sp = new Point(railRect.X + x, railRect.Y + y);
                                if (HitTestHwnd(shelf.Handle, sp) != HTCLIENT) interiorBadHt++;
                                if ((x % 8 == 0) && (y % 8 == 0) && WindowFromPoint(new POINT { X = sp.X, Y = sp.Y }) != shelf.Handle)
                                    interiorWrongWfp++;
                            }
                        }
                    }
                }
                finally { bmp.UnlockBits(data); }

                Point outerCorner = new Point(0, bmp.Height - 1);
                Point outerCornerScreen = new Point(railRect.X + outerCorner.X, railRect.Y + outerCorner.Y);
                bool outerInShelf = (bool)mContains.Invoke(shelf, new object[] { outerCorner });
                int outerHt = HitTestHwnd(shelf.Handle, outerCornerScreen);
                IntPtr outerWfp = WindowFromPoint(new POINT { X = outerCornerScreen.X, Y = outerCornerScreen.Y });

                Assert(zeroInterior == 0, string.Format("zeroInterior={0} at open={1:F2} pts={2}", zeroInterior, op, string.Join(",", zeroPts.ToArray())));
                Assert(zeroInShelf <= 2, string.Format("zeroInShelf={0} at open={1:F2} pts={2}", zeroInShelf, op, string.Join(",", zeroPts.ToArray())));
                Assert(interiorBadHt == 0, string.Format("interiorBadHt={0} at open={1:F2}", interiorBadHt, op));
                Assert(interiorWrongWfp == 0, string.Format("interiorWrongWfp={0} at open={1:F2}", interiorWrongWfp, op));
                Assert(!outerInShelf && outerHt == HTTRANSPARENT && outerWfp == behind.Handle,
                    string.Format("outer cutout leaked/blocked at open={0:F2}: in={1} ht={2} wfpMatch={3}",
                    op, outerInShelf, outerHt, outerWfp == behind.Handle));

                Console.WriteLine(string.Format(
                    "AUDIT open={0:F2} rect={1} body={2} zeroInShelf={3}({4}) zeroInterior=0 interiorBadHt=0 interiorWrongWfp=0 outerCutoutPassThrough=true",
                    op, railRect, body, zeroInShelf, string.Join(",", zeroPts.ToArray())));
            }
        }
        finally
        {
            if (shelf != null && !shelf.IsDisposed) shelf.Dispose();
            if (behind != null && !behind.IsDisposed) behind.Dispose();
            PumpMs(20);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    static void RunHoverStateRegression(string exePath)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_hover_state_" + Guid.NewGuid().ToString("N"));
        string bankRoot = Path.Combine(tempRoot, "FileBankData");
        Directory.CreateDirectory(Path.Combine(bankRoot, "Files", "0639000000000000101", "Trip photos"));
        Directory.CreateDirectory(Path.Combine(bankRoot, "Files", "0639000000000000102", "Docs"));
        File.WriteAllLines(Path.Combine(bankRoot, "dock.txt"), new string[] {
            "2",
            "5000",
            Screen.PrimaryScreen.DeviceName
        });

        Assembly asm = Assembly.LoadFrom(exePath);
        Type shelfType = asm.GetType("Shelf");
        Form shelf = (Form)Activator.CreateInstance(shelfType, Flags, null, new object[] { bankRoot }, null);
        BackdropWindow cover = null;
        try
        {
            Point virtualCursor = Point.Empty;
            shelfType.GetField("cursorPositionProvider", Flags).SetValue(shelf, (Func<Point>)(() => virtualCursor));
            shelf.Show();
            SetWindowPos(shelf.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            PumpMs(40);

            FieldInfo fExpanded = shelfType.GetField("expanded", Flags);
            FieldInfo fHover = shelfType.GetField("hover", Flags);
            FieldInfo fPtrIn = shelfType.GetField("pointerInside", Flags);
            FieldInfo fTme = shelfType.GetField("mouseLeaveTracking", Flags);
            FieldInfo fLastRailRect = shelfType.GetField("lastRailRect", Flags);
            MethodInfo mExpand = shelfType.GetMethod("Expand", Flags);
            MethodInfo mCardRect = shelfType.GetMethod("CardRect", Flags);
            MethodInfo mWndProc = shelfType.GetMethod("WndProc", Flags);
            object anim = shelfType.GetField("animation", Flags).GetValue(shelf);
            PropertyInfo pAnimEnabled = anim.GetType().GetProperty("Enabled", Flags);

            // 1. Exterior WM_MOUSEMOVE over transparent corner never expands shelf and clears stale hover
            Rectangle collapsedRect = (Rectangle)fLastRailRect.GetValue(shelf);
            virtualCursor = new Point(collapsedRect.X, collapsedRect.Y + collapsedRect.Height - 1);
            Message extMove = Message.Create(shelf.Handle, WM_MOUSEMOVE, IntPtr.Zero, MakeLParam(0, collapsedRect.Height - 1));
            mWndProc.Invoke(shelf, new object[] { extMove });
            Assert(!(bool)fExpanded.GetValue(shelf) && !(bool)fPtrIn.GetValue(shelf),
                "Exterior WM_MOUSEMOVE must not expand shelf or mark pointerInside");

            // 2. Expanding over a stationary cursor inside Card 1 syncs hover, pointerInside, and TME_LEAVE on settle
            mExpand.Invoke(shelf, new object[] { true });
            PumpMs(40);
            Rectangle midRect = (Rectangle)fLastRailRect.GetValue(shelf);
            virtualCursor = new Point(midRect.X + midRect.Width / 2, midRect.Y + 60);
            PumpUntil(() => !(bool)pAnimEnabled.GetValue(anim, null), 600);
            Rectangle expRect = (Rectangle)fLastRailRect.GetValue(shelf);
            Rectangle card1 = (Rectangle)mCardRect.Invoke(shelf, new object[] { 1 });
            virtualCursor = new Point(expRect.X + card1.X + card1.Width / 2, expRect.Y + card1.Y + card1.Height / 2);

            // Re-run expand settle over card1 stationary cursor
            mExpand.Invoke(shelf, new object[] { false });
            PumpUntil(() => !(bool)pAnimEnabled.GetValue(anim, null), 500);
            mExpand.Invoke(shelf, new object[] { true });
            PumpUntil(() => !(bool)pAnimEnabled.GetValue(anim, null), 600);

            IntPtr wfpCard1 = WindowFromPoint(new POINT { X = virtualCursor.X, Y = virtualCursor.Y });
            MethodInfo mVis = shelfType.GetMethod("IsPointerOverVisibleShelf", Flags);
            MethodInfo mHit = shelfType.GetMethod("Hit", Flags);
            Point clientCard1 = new Point(virtualCursor.X - expRect.X, virtualCursor.Y - expRect.Y);
            Assert((int)fHover.GetValue(shelf) == 1, string.Format(
                "Stationary cursor inside expanded Card 1 sets hover=1, got {0} (wfpMatch={1} vis={2} hit={3})",
                fHover.GetValue(shelf), wfpCard1 == shelf.Handle,
                mVis.Invoke(shelf, null), mHit.Invoke(shelf, new object[] { clientCard1 })));
            Assert((bool)fPtrIn.GetValue(shelf), "Stationary cursor inside expanded Card 1 sets pointerInside=true");

            // 3. Occluding hovered card by another window clears stale hover and allows collapse
            cover = new BackdropWindow(new Rectangle(virtualCursor.X - 40, virtualCursor.Y - 40, 80, 80));
            cover.TopMost = true;
            cover.Show();
            SetWindowPos(cover.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            SetWindowPos(shelf.Handle, cover.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            PumpMs(120);

            Assert((int)fHover.GetValue(shelf) == -1, "Occluded shelf must clear stale hover, got " + fHover.GetValue(shelf));
            Assert(!(bool)fPtrIn.GetValue(shelf), "Occluded shelf must clear pointerInside");

            Console.WriteLine("STATE_REGRESSION exteriorGuard=true stationaryExpandHover=true occludedHoverCleared=true");
        }
        finally
        {
            if (cover != null && !cover.IsDisposed) cover.Dispose();
            if (shelf != null && !shelf.IsDisposed) shelf.Dispose();
            PumpMs(20);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    static int RunChildBackdrop(string[] args)
    {
        int x = int.Parse(args[1]);
        int y = int.Parse(args[2]);
        int w = int.Parse(args[3]);
        int h = int.Parse(args[4]);
        string readyFile = args[5];
        string stopFile = args[6];

        using (var backdrop = new BackdropWindow(new Rectangle(x, y, w, h)))
        {
            backdrop.TopMost = true;
            backdrop.Show();
            SetWindowPos(backdrop.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            PumpMs(150);
            Point cur = Cursor.Position;
            IntPtr wfp = WindowFromPoint(new POINT { X = cur.X, Y = cur.Y });
            if (backdrop.MouseMoveCount == 0 && wfp == backdrop.Handle)
            {
                backdrop.IsHovered = true;
                backdrop.HoverPopupShown = true;
                backdrop.ArmTracking();
            }
            File.WriteAllText(readyFile, string.Format(
                "hwnd={0};hovered={1};wfpMatch={2}",
                backdrop.Handle.ToInt64(), backdrop.IsHovered, wfp == backdrop.Handle));

            Stopwatch sw = Stopwatch.StartNew();
            while (!File.Exists(stopFile) && sw.ElapsedMilliseconds < 10000)
            {
                MsgWaitForMultipleObjects(0, null, false, 15, QS_ALLINPUT);
                Application.DoEvents();
            }
            Console.WriteLine(string.Format(
                "XPROC_CHILD moves={0} hovers={1} leaves={2} hovered={3} popup={4}",
                backdrop.MouseMoveCount, backdrop.MouseHoverCount, backdrop.MouseLeaveCount,
                backdrop.IsHovered, backdrop.HoverPopupShown));
        }
        return 0;
    }

    static void RunLiveBackdropCrossProcess(string exePath)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_hover_xproc_" + Guid.NewGuid().ToString("N"));
        string bankRoot = Path.Combine(tempRoot, "FileBankData");
        Directory.CreateDirectory(Path.Combine(bankRoot, "Files", "0639000000000000101", "Trip photos"));
        Directory.CreateDirectory(Path.Combine(bankRoot, "Files", "0639000000000000102", "Docs"));

        Point startCursor = Cursor.Position;
        bool useTop;
        int posFrac;
        Rectangle testArea = ComputeTestAreaForCursor(startCursor, out useTop, out posFrac);

        File.WriteAllLines(Path.Combine(bankRoot, "dock.txt"), new string[] {
            useTop ? "2" : "3",
            posFrac.ToString(),
            Screen.FromPoint(startCursor).DeviceName
        });

        string readyFile = Path.Combine(tempRoot, "ready.txt");
        string stopFile = Path.Combine(tempRoot, "stop.txt");
        Process child = null;
        Form shelf = null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Assembly.GetExecutingAssembly().Location,
                Arguments = string.Format("--backdrop {0} {1} {2} {3} \"{4}\" \"{5}\"",
                    testArea.X, testArea.Y, testArea.Width, testArea.Height, readyFile, stopFile),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            child = Process.Start(psi);

            Stopwatch wait = Stopwatch.StartNew();
            while (!File.Exists(readyFile) && wait.ElapsedMilliseconds < 5000)
                PumpMs(20);
            Assert(File.Exists(readyFile), "Child backdrop did not become ready");
            string ready = File.ReadAllText(readyFile);
            bool childReadyWfp = ready.Contains("wfpMatch=True");

            Assembly asm = Assembly.LoadFrom(exePath);
            Type shelfType = asm.GetType("Shelf");
            shelf = (Form)Activator.CreateInstance(shelfType, Flags, null, new object[] { bankRoot }, null);
            shelfType.GetField("area", Flags).SetValue(shelf, testArea);
            shelfType.GetMethod("Arrange", Flags).Invoke(shelf, null);
            shelf.Show();
            SetWindowPos(shelf.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            PumpMs(100);

            shelfType.GetMethod("Expand", Flags).Invoke(shelf, new object[] { true });
            PumpMs(450);

            Point cur = Cursor.Position;
            IntPtr wfp = WindowFromPoint(new POINT { X = cur.X, Y = cur.Y });
            bool stationary = cur == startCursor;

            File.WriteAllText(stopFile, "stop");
            child.WaitForExit(3000);
            string childOut = child.StandardOutput.ReadToEnd().TrimEnd();

            if (stationary && childReadyWfp)
            {
                Assert(wfp == shelf.Handle, "Expanded shelf must own WindowFromPoint under stationary cursor");
                Assert(childOut.Contains("hovered=False") && !childOut.Contains("leaves=0"),
                    "Cross-process backdrop retained stale hover: " + childOut);
                Assert((bool)shelfType.GetField("pointerInside", Flags).GetValue(shelf), "Shelf pointerInside expected true");
                Assert((bool)shelfType.GetField("mouseLeaveTracking", Flags).GetValue(shelf), "Shelf TME_LEAVE expected true");
            }
            Console.WriteLine(string.Format("XPROC_LIVE stationary={0} childReadyWfp={1} wfp==shelf:{2} {3}",
                stationary, childReadyWfp, wfp == shelf.Handle, childOut));
        }
        finally
        {
            if (shelf != null && !shelf.IsDisposed) shelf.Dispose();
            if (child != null && !child.HasExited) { try { child.Kill(); } catch { } }
            PumpMs(20);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        Application.EnableVisualStyles();

        if (args.Length >= 7 && args[0] == "--backdrop")
            return RunChildBackdrop(args);

        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: HoverRepro.exe <path to FileBank.exe>");
            return 2;
        }

        string exePath = Path.GetFullPath(args[0]);
        RunAlphaAndHitTestRegression(exePath);
        RunHoverStateRegression(exePath);
        RunLiveBackdropCrossProcess(exePath);
        Console.WriteLine("hover_repro_passed=true");
        return 0;
    }
}
