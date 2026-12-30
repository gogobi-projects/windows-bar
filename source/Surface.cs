using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

sealed partial class Shelf
{
    const byte AcSrcOver = 0;
    const byte AcSrcAlpha = 1;
    const int UlwAlpha = 2;
    const uint DibRgbColors = 0;
    const int BiRgb = 0;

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

    IntPtr surfaceDc;
    IntPtr surfaceDib;
    IntPtr surfaceOldBmp;
    IntPtr surfaceBits;
    int surfaceCapW;
    int surfaceCapH;
    Bitmap surfaceBitmap;
    int surfaceBmpW;
    int surfaceBmpH;
    bool surfaceDisposedHooked;
    bool surfacePresenting;

    void EnsureSurfaceCleanupHooked()
    {
        if (!surfaceDisposedHooked) {
            surfaceDisposedHooked = true;
            Disposed += OnSurfaceDisposed;
        }
    }

    void OnSurfaceDisposed(object sender, EventArgs e)
    {
        DisposeSurfaceResources();
    }

    void DisposeSurfaceResources()
    {
        if (surfaceBitmap != null) {
            surfaceBitmap.Dispose();
            surfaceBitmap = null;
        }
        surfaceBmpW = 0;
        surfaceBmpH = 0;

        if (surfaceDc != IntPtr.Zero) {
            if (surfaceOldBmp != IntPtr.Zero) {
                SelectObject(surfaceDc, surfaceOldBmp);
                surfaceOldBmp = IntPtr.Zero;
            }
            if (surfaceDib != IntPtr.Zero) {
                DeleteObject(surfaceDib);
                surfaceDib = IntPtr.Zero;
            }
            DeleteDC(surfaceDc);
            surfaceDc = IntPtr.Zero;
        } else if (surfaceDib != IntPtr.Zero) {
            DeleteObject(surfaceDib);
            surfaceDib = IntPtr.Zero;
        }

        surfaceBits = IntPtr.Zero;
        surfaceCapW = 0;
        surfaceCapH = 0;
    }

    bool EnsureSurface(int width, int height)
    {
        EnsureSurfaceCleanupHooked();

        if (surfaceDc == IntPtr.Zero) {
            surfaceDc = CreateCompatibleDC(IntPtr.Zero);
            if (surfaceDc == IntPtr.Zero)
                return false;
        }

        bool needAlloc = surfaceDib == IntPtr.Zero ||
            width > surfaceCapW ||
            height > surfaceCapH ||
            (surfaceCapW * surfaceCapH > Math.Max(262144, width * height * 4));

        if (needAlloc) {
            if (surfaceBitmap != null) {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
                surfaceBmpW = 0;
                surfaceBmpH = 0;
            }
            if (surfaceDib != IntPtr.Zero) {
                if (surfaceOldBmp != IntPtr.Zero) {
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
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) {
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

        if (surfaceBitmap == null || surfaceBmpW != width || surfaceBmpH != height) {
            if (surfaceBitmap != null) {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
            }
            surfaceBitmap = new Bitmap(width, height, surfaceCapW * 4, PixelFormat.Format32bppPArgb, surfaceBits);
            surfaceBmpW = width;
            surfaceBmpH = height;
        }

        return true;
    }

    internal void PresentFrame()
    {
        if (surfacePresenting || IsDisposed || Disposing || !IsHandleCreated)
            return;

        Rectangle frame = lastRailRect;
        if (frame.Width <= 0 || frame.Height <= 0 || railPath == null)
            return;

        surfacePresenting = true;
        try {
            if (!EnsureSurface(frame.Width, frame.Height))
                return;

            using (Graphics g = Graphics.FromImage(surfaceBitmap)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(Brushes.Black, railPath);
                g.SetClip(railPath);
                DrawShelf(g);
            }

            NativePoint ptDst = new NativePoint { x = frame.X, y = frame.Y };
            NativeSize size = new NativeSize { cx = frame.Width, cy = frame.Height };
            NativePoint ptSrc = new NativePoint { x = 0, y = 0 };
            BlendFunction blend = new BlendFunction {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref ptDst, ref size, surfaceDc, ref ptSrc, 0, ref blend, UlwAlpha);
        } finally {
            surfacePresenting = false;
        }
    }
}
