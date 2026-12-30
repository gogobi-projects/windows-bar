using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal sealed class PictureZoom : Form
{
    internal enum AnchorEdge { Left, Right, Top, Bottom }

    static readonly int[] LevelMaxSides = new int[] { 220, 340, 480, 660 };

    const int FramePadding = 10;
    const float CornerRadius = 14f;
    const int ShelfGap = 10;
    const int MonitorMargin = 8;
    const double OpenTransitionMs = 140.0;
    const double StepTransitionMs = 130.0;
    const int AnimTimerIntervalMs = 15;

    const byte AcSrcOver = 0;
    const byte AcSrcAlpha = 1;
    const int UlwAlpha = 2;
    const uint DibRgbColors = 0;
    const int BiRgb = 0;

    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WM_NCHITTEST = 0x0084;
    const int HTTRANSPARENT = -1;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref NativePoint pptDst,
        ref NativeSize psize,
        IntPtr hdcSrc,
        ref NativePoint pptSrc,
        int crKey,
        ref BlendFunction pblend,
        int dwFlags);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfoHeader pbmi,
        uint iUsage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint dwOffset);

    sealed class LoadRequest
    {
        public long Token;
        public string Path;
        public int MaxSide;
    }

    readonly Func<string, int, Bitmap> imageLoader;
    readonly System.Windows.Forms.Timer animTimer = new System.Windows.Forms.Timer { Interval = AnimTimerIntervalMs };
    readonly Stopwatch animWatch = new Stopwatch();
    readonly object loadSync = new object();

    AutoResetEvent loadWakeEvent;
    Thread loadWorkerThread;
    LoadRequest pendingLoad;
    bool loadWorkerDisposed;
    long nextRequestToken;
    long activeRequestToken;

    bool isOpen;
    int level;
    string activePath;
    AnchorEdge anchorEdge;
    Rectangle shelfBounds;
    Rectangle cardBounds;
    Rectangle monitorArea;

    Bitmap activeBitmap;
    Size sourceAspect;
    int loadedMaxSide;

    RectangleF currentBounds;
    RectangleF animStartBounds;
    RectangleF animTargetBounds;
    double currentAlpha;
    double animStartAlpha;
    double animTargetAlpha;
    double animDurationMs = OpenTransitionMs;
    bool animating;

    IntPtr surfaceDc;
    IntPtr surfaceDib;
    IntPtr surfaceOldBmp;
    IntPtr surfaceBits;
    int surfaceCapW;
    int surfaceCapH;
    Bitmap surfaceBitmap;
    int surfaceBmpW;
    int surfaceBmpH;
    bool surfacePresenting;
    bool resourcesDisposed;

    internal PictureZoom(Func<string, int, Bitmap> imageLoader)
    {
        if (imageLoader == null)
            throw new ArgumentNullException("imageLoader");

        this.imageLoader = imageLoader;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.Black;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer, false);

        animTimer.Tick += delegate { OnAnimTick(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    internal bool IsOpen { get { return isOpen; } }
    internal int Level { get { return level; } }
    internal string ActivePath { get { return activePath; } }
    internal bool IsAnimating { get { return animating; } }
    internal Rectangle TargetBounds { get { return Rectangle.Round(animTargetBounds); } }
    internal Rectangle CurrentVisualBounds { get { return Rectangle.Round(currentBounds); } }

    internal bool AdjustLevel(
        int deltaSteps,
        string path,
        AnchorEdge edge,
        Rectangle shelfScreenBounds,
        Rectangle cardScreenBounds,
        Rectangle workingArea)
    {
        if (resourcesDisposed || IsDisposed || Disposing || string.IsNullOrEmpty(path))
            return false;

        if (!IsHandleCreated)
            CreateHandle();

        bool sameItem = isOpen && string.Equals(activePath, path, StringComparison.OrdinalIgnoreCase);
        anchorEdge = edge;
        shelfBounds = shelfScreenBounds;
        cardBounds = cardScreenBounds;
        monitorArea = workingArea;

        if (!sameItem)
        {
            if (deltaSteps <= 0)
            {
                Dismiss();
                return false;
            }

            ResetActiveBitmap();
            isOpen = true;
            level = Math.Min(LevelMaxSides.Length, deltaSteps);
            activePath = path;
            activeRequestToken = Interlocked.Increment(ref nextRequestToken);
            EnqueueLoad(activeRequestToken, path, LevelMaxSides[level - 1]);
            return true;
        }

        if (deltaSteps == 0)
            return true;

        int nextLevel = level;
        if (deltaSteps > 0)
        {
            for (int step = 0; step < deltaSteps; step++)
            {
                if (nextLevel >= LevelMaxSides.Length)
                    break;
                if (activeBitmap != null)
                {
                    Rectangle curRect = ComputeTargetWindowBounds(nextLevel, sourceAspect, anchorEdge, shelfBounds, cardBounds, monitorArea);
                    Rectangle candRect = ComputeTargetWindowBounds(nextLevel + 1, sourceAspect, anchorEdge, shelfBounds, cardBounds, monitorArea);
                    if (candRect.Width <= curRect.Width && candRect.Height <= curRect.Height)
                        break;
                }
                nextLevel++;
            }
        }
        else
        {
            nextLevel = Math.Max(0, level + deltaSteps);
        }

        if (nextLevel <= 0)
        {
            Dismiss();
            return false;
        }

        if (nextLevel == level)
            return true;

        level = nextLevel;
        int neededSide = LevelMaxSides[level - 1];

        if (activeBitmap != null)
        {
            Rectangle target = ComputeTargetWindowBounds(level, sourceAspect, anchorEdge, shelfBounds, cardBounds, monitorArea);
            BeginAnimation(target, 255.0, StepTransitionMs);
            if (loadedMaxSide < neededSide)
            {
                activeRequestToken = Interlocked.Increment(ref nextRequestToken);
                EnqueueLoad(activeRequestToken, path, neededSide);
            }
        }
        else
        {
            activeRequestToken = Interlocked.Increment(ref nextRequestToken);
            EnqueueLoad(activeRequestToken, path, neededSide);
        }

        return true;
    }

    internal void UpdateContext(
        AnchorEdge edge,
        Rectangle shelfScreenBounds,
        Rectangle cardScreenBounds,
        Rectangle workingArea)
    {
        if (!isOpen || resourcesDisposed || IsDisposed)
            return;

        anchorEdge = edge;
        shelfBounds = shelfScreenBounds;
        cardBounds = cardScreenBounds;
        monitorArea = workingArea;

        if (activeBitmap != null)
        {
            Rectangle target = ComputeTargetWindowBounds(level, sourceAspect, anchorEdge, shelfBounds, cardBounds, monitorArea);
            if (!animating)
            {
                currentBounds = target;
                animTargetBounds = target;
                PresentCurrentFrame();
            }
            else
            {
                animTargetBounds = target;
            }
        }
    }

    internal void Dismiss()
    {
        Interlocked.Increment(ref nextRequestToken);
        lock (loadSync)
        {
            pendingLoad = null;
        }

        animTimer.Stop();
        animWatch.Stop();
        animating = false;

        isOpen = false;
        level = 0;
        activePath = null;
        activeRequestToken = 0;
        currentBounds = RectangleF.Empty;
        animStartBounds = RectangleF.Empty;
        animTargetBounds = RectangleF.Empty;
        currentAlpha = 0.0;

        ResetActiveBitmap();

        if (!IsDisposed && IsHandleCreated && Visible)
            Hide();

        DisposeSurfaceResources();
    }

    void ResetActiveBitmap()
    {
        if (activeBitmap != null)
        {
            activeBitmap.Dispose();
            activeBitmap = null;
        }
        sourceAspect = Size.Empty;
        loadedMaxSide = 0;
    }

    void EnqueueLoad(long token, string path, int maxSide)
    {
        lock (loadSync)
        {
            if (loadWorkerDisposed) return;
            EnsureLoadWorkerLocked();
            if (loadWakeEvent == null) return;
            pendingLoad = new LoadRequest
            {
                Token = token,
                Path = path,
                MaxSide = maxSide
            };
            loadWakeEvent.Set();
        }
    }

    void EnsureLoadWorkerLocked()
    {
        if (loadWorkerThread != null) return;
        loadWakeEvent = new AutoResetEvent(false);
        loadWorkerThread = new Thread(LoadWorkerLoop);
        loadWorkerThread.IsBackground = true;
        loadWorkerThread.Name = "PictureZoomLoader";
        loadWorkerThread.SetApartmentState(ApartmentState.STA);
        loadWorkerThread.Start();
    }

    void LoadWorkerLoop()
    {
        while (true)
        {
            AutoResetEvent wake;
            LoadRequest req = null;
            lock (loadSync)
            {
                if (loadWorkerDisposed) return;
                wake = loadWakeEvent;
                if (pendingLoad != null)
                {
                    req = pendingLoad;
                    pendingLoad = null;
                }
            }
            if (wake == null) return;

            if (req == null)
            {
                wake.WaitOne();
                continue;
            }

            if (req.Token != Interlocked.Read(ref nextRequestToken))
                continue;

            Bitmap loaded = null;
            try
            {
                loaded = imageLoader(req.Path, req.MaxSide);
            }
            catch
            {
                loaded = null;
            }

            bool keep;
            lock (loadSync)
            {
                keep = !loadWorkerDisposed && req.Token == Interlocked.Read(ref nextRequestToken);
            }

            if (!keep)
            {
                if (loaded != null) loaded.Dispose();
                continue;
            }

            if (!TryPostToUi(delegate { OnLoadCompleted(req.Token, req.MaxSide, loaded); }))
            {
                if (loaded != null) loaded.Dispose();
            }
        }
    }

    bool TryPostToUi(Action action)
    {
        if (resourcesDisposed || IsDisposed || Disposing || !IsHandleCreated) return false;
        try
        {
            BeginInvoke(action);
            return true;
        }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    void OnLoadCompleted(long token, int maxSide, Bitmap loaded)
    {
        if (resourcesDisposed || IsDisposed || Disposing || !isOpen || token != activeRequestToken)
        {
            if (loaded != null) loaded.Dispose();
            return;
        }

        if (loaded == null)
        {
            if (activeBitmap == null)
                Dismiss();
            return;
        }

        bool firstBitmap = activeBitmap == null;
        if (activeBitmap != null)
            activeBitmap.Dispose();

        activeBitmap = loaded;
        sourceAspect = new Size(Math.Max(1, loaded.Width), Math.Max(1, loaded.Height));
        loadedMaxSide = maxSide;

        Rectangle target = ComputeTargetWindowBounds(level, sourceAspect, anchorEdge, shelfBounds, cardBounds, monitorArea);

        if (firstBitmap)
        {
            RectangleF initial = ComputeInitialOpenBounds(target, anchorEdge, shelfBounds, monitorArea);
            currentBounds = initial;
            currentAlpha = 40.0;
            EnsureWindowVisible(Rectangle.Round(initial));
            BeginAnimation(target, 255.0, OpenTransitionMs);
        }
        else
        {
            animTargetBounds = target;
            if (!animating)
            {
                currentBounds = target;
                currentAlpha = 255.0;
            }
            PresentCurrentFrame();
        }
    }

    void EnsureWindowVisible(Rectangle initialBounds)
    {
        if (IsDisposed || Disposing) return;
        if (!Visible)
        {
            Bounds = initialBounds;
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        PresentCurrentFrame();
    }

    void BeginAnimation(Rectangle target, double targetAlpha, double durationMs)
    {
        if (currentBounds.IsEmpty)
            currentBounds = target;

        animStartBounds = currentBounds;
        animTargetBounds = target;
        animStartAlpha = currentAlpha;
        animTargetAlpha = targetAlpha;
        animDurationMs = Math.Max(16.0, durationMs);
        animating = true;
        animWatch.Restart();
        animTimer.Start();
        PresentCurrentFrame();
    }

    void OnAnimTick()
    {
        if (!isOpen || !animating || activeBitmap == null)
        {
            animTimer.Stop();
            animWatch.Stop();
            animating = false;
            return;
        }

        double t = Math.Min(1.0, animWatch.Elapsed.TotalMilliseconds / animDurationMs);
        double inv = 1.0 - t;
        double ease = 1.0 - inv * inv * inv;

        currentBounds = new RectangleF(
            (float)(animStartBounds.X + (animTargetBounds.X - animStartBounds.X) * ease),
            (float)(animStartBounds.Y + (animTargetBounds.Y - animStartBounds.Y) * ease),
            (float)(animStartBounds.Width + (animTargetBounds.Width - animStartBounds.Width) * ease),
            (float)(animStartBounds.Height + (animTargetBounds.Height - animStartBounds.Height) * ease));
        currentAlpha = animStartAlpha + (animTargetAlpha - animStartAlpha) * ease;

        if (t >= 1.0)
        {
            currentBounds = animTargetBounds;
            currentAlpha = animTargetAlpha;
            animating = false;
            animTimer.Stop();
            animWatch.Stop();
        }

        PresentCurrentFrame();
    }

    static RectangleF ComputeInitialOpenBounds(
        Rectangle target,
        AnchorEdge edge,
        Rectangle shelfRect,
        Rectangle monitor)
    {
        const float scale = 0.86f;
        int w = Math.Max(FramePadding * 2 + 16, (int)Math.Round(target.Width * scale));
        int h = Math.Max(FramePadding * 2 + 16, (int)Math.Round(target.Height * scale));
        int minX = monitor.Left + MonitorMargin;
        int maxX = Math.Max(minX, monitor.Right - MonitorMargin - w);
        int minY = monitor.Top + MonitorMargin;
        int maxY = Math.Max(minY, monitor.Bottom - MonitorMargin - h);

        int x = target.X + (target.Width - w) / 2;
        int y = target.Y + (target.Height - h) / 2;

        if (edge == AnchorEdge.Right)
            x = Math.Max(minX, shelfRect.Left - ShelfGap - w);
        else if (edge == AnchorEdge.Left)
            x = Math.Min(maxX, shelfRect.Right + ShelfGap);
        else if (edge == AnchorEdge.Top)
            y = Math.Min(maxY, shelfRect.Bottom + ShelfGap);
        else
            y = Math.Max(minY, shelfRect.Top - ShelfGap - h);

        x = ClampInt(x, minX, maxX);
        y = ClampInt(y, minY, maxY);
        return new RectangleF(x, y, w, h);
    }

    internal static Rectangle ComputeTargetWindowBounds(
        int zoomLevel,
        Size srcAspect,
        AnchorEdge edge,
        Rectangle shelfRect,
        Rectangle cardRect,
        Rectangle monitor)
    {
        int clampedLevel = Math.Max(1, Math.Min(LevelMaxSides.Length, zoomLevel));
        int desiredSide = LevelMaxSides[clampedLevel - 1];
        int srcW = Math.Max(1, srcAspect.Width);
        int srcH = Math.Max(1, srcAspect.Height);

        int availW;
        int availH;
        if (edge == AnchorEdge.Right)
        {
            availW = (shelfRect.Left - ShelfGap) - (monitor.Left + MonitorMargin);
            availH = monitor.Height - 2 * MonitorMargin;
        }
        else if (edge == AnchorEdge.Left)
        {
            availW = (monitor.Right - MonitorMargin) - (shelfRect.Right + ShelfGap);
            availH = monitor.Height - 2 * MonitorMargin;
        }
        else if (edge == AnchorEdge.Top)
        {
            availW = monitor.Width - 2 * MonitorMargin;
            availH = (monitor.Bottom - MonitorMargin) - (shelfRect.Bottom + ShelfGap);
        }
        else
        {
            availW = monitor.Width - 2 * MonitorMargin;
            availH = (shelfRect.Top - ShelfGap) - (monitor.Top + MonitorMargin);
        }

        availW = Math.Max(FramePadding * 2 + 24, availW);
        availH = Math.Max(FramePadding * 2 + 24, availH);
        int maxImgW = availW - FramePadding * 2;
        int maxImgH = availH - FramePadding * 2;

        double baseScale = (double)desiredSide / Math.Max(srcW, srcH);
        double rawW = srcW * baseScale;
        double rawH = srcH * baseScale;
        double fitScale = Math.Min(1.0, Math.Min(maxImgW / rawW, maxImgH / rawH));

        int imgW = Math.Min(maxImgW, Math.Max(1, (int)Math.Round(rawW * fitScale)));
        int imgH = Math.Min(maxImgH, Math.Max(1, (int)Math.Round(rawH * fitScale)));
        int winW = imgW + FramePadding * 2;
        int winH = imgH + FramePadding * 2;

        int minX = monitor.Left + MonitorMargin;
        int maxX = Math.Max(minX, monitor.Right - MonitorMargin - winW);
        int minY = monitor.Top + MonitorMargin;
        int maxY = Math.Max(minY, monitor.Bottom - MonitorMargin - winH);

        int cardCenterX = cardRect.Left + cardRect.Width / 2;
        int cardCenterY = cardRect.Top + cardRect.Height / 2;

        int x;
        int y;
        if (edge == AnchorEdge.Right)
        {
            x = Math.Max(minX, shelfRect.Left - ShelfGap - winW);
            y = ClampInt(cardCenterY - winH / 2, minY, maxY);
        }
        else if (edge == AnchorEdge.Left)
        {
            x = Math.Min(maxX, shelfRect.Right + ShelfGap);
            y = ClampInt(cardCenterY - winH / 2, minY, maxY);
        }
        else if (edge == AnchorEdge.Top)
        {
            x = ClampInt(cardCenterX - winW / 2, minX, maxX);
            y = Math.Min(maxY, shelfRect.Bottom + ShelfGap);
        }
        else
        {
            x = ClampInt(cardCenterX - winW / 2, minX, maxX);
            y = Math.Max(minY, shelfRect.Top - ShelfGap - winH);
        }

        return new Rectangle(x, y, winW, winH);
    }

    static int ClampInt(int value, int min, int max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
    }

    protected override void OnPaint(PaintEventArgs e)
    {
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = (IntPtr)HTTRANSPARENT;
            return;
        }
        base.WndProc(ref m);
    }

    void PresentCurrentFrame()
    {
        if (surfacePresenting || resourcesDisposed || IsDisposed || Disposing || !IsHandleCreated)
            return;
        if (!isOpen || activeBitmap == null)
            return;

        Rectangle frame = Rectangle.Round(currentBounds);
        if (frame.Width <= 2 || frame.Height <= 2)
            return;

        byte alpha = (byte)ClampInt((int)Math.Round(currentAlpha), 0, 255);

        surfacePresenting = true;
        try
        {
            if (!EnsureSurface(frame.Width, frame.Height))
                return;

            using (Graphics g = Graphics.FromImage(surfaceBitmap))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                DrawPreviewContent(g, frame.Width, frame.Height);
            }

            NativePoint ptDst = new NativePoint { x = frame.X, y = frame.Y };
            NativeSize size = new NativeSize { cx = frame.Width, cy = frame.Height };
            NativePoint ptSrc = new NativePoint { x = 0, y = 0 };
            BlendFunction blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref ptDst, ref size, surfaceDc, ref ptSrc, 0, ref blend, UlwAlpha);
        }
        finally
        {
            surfacePresenting = false;
        }
    }

    internal void DrawPreviewContent(Graphics g, int width, int height)
    {
        if (g == null || activeBitmap == null || width <= 2 || height <= 2)
            return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        RectangleF outer = new RectangleF(0.5f, 0.5f, width - 1f, height - 1f);
        using (GraphicsPath path = MakeRoundedRect(outer, CornerRadius))
        using (Pen borderPen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f))
        {
            g.FillPath(Brushes.Black, path);

            int imgW = Math.Max(1, width - FramePadding * 2);
            int imgH = Math.Max(1, height - FramePadding * 2);
            RectangleF imgRect = new RectangleF(FramePadding, FramePadding, imgW, imgH);
            using (GraphicsPath imgClip = MakeRoundedRect(imgRect, 6f))
            {
                GraphicsState clipState = g.Save();
                g.SetClip(imgClip);
                g.DrawImage(activeBitmap, imgRect);
                g.Restore(clipState);
            }

            g.DrawPath(borderPen, path);
        }
    }

    static GraphicsPath MakeRoundedRect(RectangleF r, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
        path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    bool EnsureSurface(int width, int height)
    {
        if (surfaceDc == IntPtr.Zero)
        {
            surfaceDc = CreateCompatibleDC(IntPtr.Zero);
            if (surfaceDc == IntPtr.Zero)
                return false;
        }

        bool needAlloc = surfaceDib == IntPtr.Zero ||
            width > surfaceCapW ||
            height > surfaceCapH ||
            (surfaceCapW * surfaceCapH > Math.Max(262144, width * height * 4));

        if (needAlloc)
        {
            if (surfaceBitmap != null)
            {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
                surfaceBmpW = 0;
                surfaceBmpH = 0;
            }
            if (surfaceDib != IntPtr.Zero)
            {
                if (surfaceOldBmp != IntPtr.Zero)
                {
                    SelectObject(surfaceDc, surfaceOldBmp);
                    surfaceOldBmp = IntPtr.Zero;
                }
                DeleteObject(surfaceDib);
                surfaceDib = IntPtr.Zero;
                surfaceBits = IntPtr.Zero;
            }

            bool shrink = surfaceCapW * surfaceCapH > Math.Max(262144, width * height * 4);
            int targetW = shrink ? width : Math.Max(width, surfaceCapW);
            int targetH = shrink ? height : Math.Max(height, surfaceCapH);
            int allocW = (targetW + 63) & ~63;
            int allocH = (targetH + 63) & ~63;
            if (allocW < width) allocW = width;
            if (allocH < height) allocH = height;

            BitmapInfoHeader bmi = new BitmapInfoHeader();
            bmi.biSize = Marshal.SizeOf(typeof(BitmapInfoHeader));
            bmi.biWidth = allocW;
            bmi.biHeight = -allocH;
            bmi.biPlanes = 1;
            bmi.biBitCount = 32;
            bmi.biCompression = BiRgb;

            IntPtr bits;
            IntPtr dib = CreateDIBSection(surfaceDc, ref bmi, DibRgbColors, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
                if (dib != IntPtr.Zero) DeleteObject(dib);
                surfaceCapW = 0;
                surfaceCapH = 0;
                return false;
            }

            surfaceDib = dib;
            surfaceBits = bits;
            surfaceOldBmp = SelectObject(surfaceDc, surfaceDib);
            surfaceCapW = allocW;
            surfaceCapH = allocH;
        }

        if (surfaceBitmap == null || surfaceBmpW != width || surfaceBmpH != height)
        {
            if (surfaceBitmap != null)
            {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
            }
            surfaceBitmap = new Bitmap(width, height, surfaceCapW * 4, PixelFormat.Format32bppPArgb, surfaceBits);
            surfaceBmpW = width;
            surfaceBmpH = height;
        }

        return true;
    }

    void DisposeSurfaceResources()
    {
        if (surfaceBitmap != null)
        {
            surfaceBitmap.Dispose();
            surfaceBitmap = null;
        }
        surfaceBmpW = 0;
        surfaceBmpH = 0;

        if (surfaceDc != IntPtr.Zero)
        {
            if (surfaceOldBmp != IntPtr.Zero)
            {
                SelectObject(surfaceDc, surfaceOldBmp);
                surfaceOldBmp = IntPtr.Zero;
            }
            if (surfaceDib != IntPtr.Zero)
            {
                DeleteObject(surfaceDib);
                surfaceDib = IntPtr.Zero;
            }
            DeleteDC(surfaceDc);
            surfaceDc = IntPtr.Zero;
        }
        else if (surfaceDib != IntPtr.Zero)
        {
            DeleteObject(surfaceDib);
            surfaceDib = IntPtr.Zero;
        }

        surfaceBits = IntPtr.Zero;
        surfaceCapW = 0;
        surfaceCapH = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!resourcesDisposed)
        {
            resourcesDisposed = true;
            Thread workerToJoin = null;
            AutoResetEvent wakeToClose = null;
            lock (loadSync)
            {
                loadWorkerDisposed = true;
                pendingLoad = null;
                workerToJoin = loadWorkerThread;
                wakeToClose = loadWakeEvent;
                loadWorkerThread = null;
                loadWakeEvent = null;
            }

            if (wakeToClose != null)
            {
                try { wakeToClose.Set(); } catch { }
            }
            if (workerToJoin != null && Thread.CurrentThread != workerToJoin)
            {
                try { workerToJoin.Join(250); } catch { }
            }
            if (wakeToClose != null)
            {
                try { wakeToClose.Close(); } catch { }
            }

            if (disposing)
            {
                animTimer.Dispose();
                ResetActiveBitmap();
            }
            DisposeSurfaceResources();
        }
        base.Dispose(disposing);
    }
}
