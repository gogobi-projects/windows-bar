using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

class Reveal
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const int GoldThreshold = 400;
    const int NonDecreasingTolerance = 10;

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    struct SurfaceStats
    {
        public int Width;
        public int Height;
        public int GoldCount;
        public int MaxGoldR;
        public int MaxGoldG;
        public int OpaqueCount;
    }

    static void PumpMs(int ms)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
    }

    static void StopTimers(Form form, FieldInfo fTimer, FieldInfo fAnimation, FieldInfo fModal)
    {
        if (fTimer != null)
        {
            object pollTimer = fTimer.GetValue(form);
            if (pollTimer != null)
            {
                MethodInfo mStop = pollTimer.GetType().GetMethod("Stop", Flags);
                if (mStop != null) mStop.Invoke(pollTimer, null);
            }
        }
        if (fAnimation != null)
        {
            object animObj = fAnimation.GetValue(form);
            if (animObj != null)
            {
                MethodInfo mStop = animObj.GetType().GetMethod("Stop", Flags);
                if (mStop != null) mStop.Invoke(animObj, null);
            }
        }
        if (fModal != null)
        {
            fModal.SetValue(form, true);
        }
    }

    static SurfaceStats AnalyzeSurface(Bitmap bmp)
    {
        SurfaceStats stats = new SurfaceStats();
        stats.Width = bmp.Width;
        stats.Height = bmp.Height;

        Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int bytes = stride * bmp.Height;
            byte[] buf = new byte[bytes];
            Marshal.Copy(data.Scan0, buf, 0, bytes);

            for (int y = 0; y < bmp.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    int idx = row + x * 4;
                    int b = buf[idx];
                    int g = buf[idx + 1];
                    int r = buf[idx + 2];
                    int a = buf[idx + 3];

                    if (a == 255)
                        stats.OpaqueCount++;

                    if (a >= 200 && r >= 40 && g >= 25 && (r - b) >= 20 && (g - b) >= 10 && r >= g)
                    {
                        stats.GoldCount++;
                        if (r > stats.MaxGoldR) stats.MaxGoldR = r;
                        if (g > stats.MaxGoldG) stats.MaxGoldG = g;
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return stats;
    }

    static byte[] SampleAlphas(Bitmap bmp, Point[] points)
    {
        byte[] result = new byte[points.Length];
        Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int bytes = stride * bmp.Height;
            byte[] buf = new byte[bytes];
            Marshal.Copy(data.Scan0, buf, 0, bytes);

            for (int i = 0; i < points.Length; i++)
            {
                Point p = points[i];
                if (p.X < 0 || p.X >= bmp.Width || p.Y < 0 || p.Y >= bmp.Height)
                    throw new InvalidOperationException(string.Format("Sample point out of bounds: {0} for {1}x{2}", p, bmp.Width, bmp.Height));
                result[i] = buf[p.Y * stride + p.X * 4 + 3];
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return result;
    }

    static Rectangle GetScreenCardRect(Form form, FieldInfo fLastRailRect, MethodInfo mCardRect)
    {
        Rectangle railRect = (Rectangle)fLastRailRect.GetValue(form);
        Rectangle cardRect = (Rectangle)mCardRect.Invoke(form, new object[] { 0 });
        if (railRect.IsEmpty)
            throw new InvalidOperationException("lastRailRect is empty.");
        if (cardRect.IsEmpty)
            throw new InvalidOperationException("CardRect(0) is empty.");
        return new Rectangle(railRect.X + cardRect.X, railRect.Y + cardRect.Y, cardRect.Width, cardRect.Height);
    }

    static Bitmap RequireSurfaceBitmap(Form form, FieldInfo fSurfaceBitmap, FieldInfo fLastRailRect)
    {
        Bitmap bmp = fSurfaceBitmap.GetValue(form) as Bitmap;
        if (bmp == null)
            throw new InvalidOperationException("surfaceBitmap is null after Arrange().");
        Rectangle railRect = (Rectangle)fLastRailRect.GetValue(form);
        if (bmp.Width != railRect.Width || bmp.Height != railRect.Height)
        {
            throw new InvalidOperationException(string.Format(
                "surfaceBitmap size {0}x{1} does not match lastRailRect {2}x{3}.",
                bmp.Width, bmp.Height, railRect.Width, railRect.Height));
        }
        return bmp;
    }

    static void AssertAnchoredToEdge(int edgeIndex, string edgeName, Rectangle railRect, Rectangle area)
    {
        bool ok;
        switch (edgeIndex)
        {
            case 0: ok = railRect.Left == area.Left; break;
            case 1: ok = railRect.Right == area.Right; break;
            case 2: ok = railRect.Top == area.Top; break;
            case 3: ok = railRect.Bottom == area.Bottom; break;
            default: ok = false; break;
        }
        if (!ok)
        {
            throw new InvalidOperationException(string.Format(
                "Edge {0} anchoring failed: lastRailRect={1}, area={2}",
                edgeName, railRect, area));
        }
    }

    static void AssertCollapsedAlpha(int edgeIndex, string edgeName, Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        Point dockedBoundary;
        Point dockedInner;
        Point outerA;
        Point outerB;

        switch (edgeIndex)
        {
            case 0: // Left
                dockedBoundary = new Point(0, h / 2);
                dockedInner = new Point(1, h / 2);
                outerA = new Point(w - 1, 0);
                outerB = new Point(w - 1, h - 1);
                break;
            case 1: // Right
                dockedBoundary = new Point(w - 1, h / 2);
                dockedInner = new Point(w - 2, h / 2);
                outerA = new Point(0, 0);
                outerB = new Point(0, h - 1);
                break;
            case 2: // Top
                dockedBoundary = new Point(w / 2, 0);
                dockedInner = new Point(w / 2, 1);
                outerA = new Point(0, h - 1);
                outerB = new Point(w - 1, h - 1);
                break;
            default: // Bottom
                dockedBoundary = new Point(w / 2, h - 1);
                dockedInner = new Point(w / 2, h - 2);
                outerA = new Point(0, 0);
                outerB = new Point(w - 1, 0);
                break;
        }

        byte[] alphas = SampleAlphas(bmp, new Point[] { dockedBoundary, dockedInner, outerA, outerB });
        if (alphas[0] < 120)
        {
            throw new InvalidOperationException(string.Format(
                "Collapsed {0} docked edge pixel alpha expected >= 120, got {1}.",
                edgeName, alphas[0]));
        }
        if (alphas[1] != 255)
        {
            throw new InvalidOperationException(string.Format(
                "Collapsed {0} docked inner pixel alpha expected 255, got {1}.",
                edgeName, alphas[1]));
        }
        if (alphas[2] != 0 || alphas[3] != 0)
        {
            throw new InvalidOperationException(string.Format(
                "Collapsed {0} outer rounded corners expected alpha 0, got ({1}, {2}).",
                edgeName, alphas[2], alphas[3]));
        }
    }

    static void AssertExpandedAlpha(int edgeIndex, string edgeName, Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        Point[] dockedBoundaryPts;
        Point[] dockedInnerPts;
        Point dockedCornerA;
        Point dockedCornerB;
        Point outerA;
        Point outerB;

        switch (edgeIndex)
        {
            case 0: // Left
                dockedBoundaryPts = new Point[] {
                    new Point(0, 2),
                    new Point(0, h / 4),
                    new Point(0, h / 2),
                    new Point(0, (h * 3) / 4),
                    new Point(0, h - 3)
                };
                dockedInnerPts = new Point[] {
                    new Point(1, 2),
                    new Point(1, h / 2),
                    new Point(1, h - 3)
                };
                dockedCornerA = new Point(0, 0);
                dockedCornerB = new Point(0, h - 1);
                outerA = new Point(w - 1, 0);
                outerB = new Point(w - 1, h - 1);
                break;
            case 1: // Right
                dockedBoundaryPts = new Point[] {
                    new Point(w - 1, 2),
                    new Point(w - 1, h / 4),
                    new Point(w - 1, h / 2),
                    new Point(w - 1, (h * 3) / 4),
                    new Point(w - 1, h - 3)
                };
                dockedInnerPts = new Point[] {
                    new Point(w - 2, 2),
                    new Point(w - 2, h / 2),
                    new Point(w - 2, h - 3)
                };
                dockedCornerA = new Point(w - 1, 0);
                dockedCornerB = new Point(w - 1, h - 1);
                outerA = new Point(0, 0);
                outerB = new Point(0, h - 1);
                break;
            case 2: // Top
                dockedBoundaryPts = new Point[] {
                    new Point(2, 0),
                    new Point(w / 4, 0),
                    new Point(w / 2, 0),
                    new Point((w * 3) / 4, 0),
                    new Point(w - 3, 0)
                };
                dockedInnerPts = new Point[] {
                    new Point(2, 1),
                    new Point(w / 2, 1),
                    new Point(w - 3, 1)
                };
                dockedCornerA = new Point(0, 0);
                dockedCornerB = new Point(w - 1, 0);
                outerA = new Point(0, h - 1);
                outerB = new Point(w - 1, h - 1);
                break;
            default: // Bottom
                dockedBoundaryPts = new Point[] {
                    new Point(2, h - 1),
                    new Point(w / 4, h - 1),
                    new Point(w / 2, h - 1),
                    new Point((w * 3) / 4, h - 1),
                    new Point(w - 3, h - 1)
                };
                dockedInnerPts = new Point[] {
                    new Point(2, h - 2),
                    new Point(w / 2, h - 2),
                    new Point(w - 3, h - 2)
                };
                dockedCornerA = new Point(0, h - 1);
                dockedCornerB = new Point(w - 1, h - 1);
                outerA = new Point(0, 0);
                outerB = new Point(w - 1, 0);
                break;
        }

        byte[] dockedAlphas = SampleAlphas(bmp, dockedBoundaryPts);
        for (int i = 0; i < dockedAlphas.Length; i++)
        {
            if (dockedAlphas[i] < 120)
            {
                throw new InvalidOperationException(string.Format(
                    "Expanded {0} docked edge sample {1} ({2}) expected alpha >= 120, got {3}.",
                    edgeName, i, dockedBoundaryPts[i], dockedAlphas[i]));
            }
        }

        byte[] innerAlphas = SampleAlphas(bmp, dockedInnerPts);
        for (int i = 0; i < innerAlphas.Length; i++)
        {
            if (innerAlphas[i] != 255)
            {
                throw new InvalidOperationException(string.Format(
                    "Expanded {0} docked inner sample {1} ({2}) expected alpha 255, got {3}.",
                    edgeName, i, dockedInnerPts[i], innerAlphas[i]));
            }
        }

        byte[] cornerAlphas = SampleAlphas(bmp, new Point[] { dockedCornerA, dockedCornerB, outerA, outerB });
        if (cornerAlphas[0] < 60 || cornerAlphas[1] < 60)
        {
            throw new InvalidOperationException(string.Format(
                "Expanded {0} docked flush corners expected non-zero alpha >= 60, got ({1}, {2}).",
                edgeName, cornerAlphas[0], cornerAlphas[1]));
        }
        if (cornerAlphas[2] != 0 || cornerAlphas[3] != 0)
        {
            throw new InvalidOperationException(string.Format(
                "Expanded {0} outer rounded corners expected alpha 0, got ({1}, {2}).",
                edgeName, cornerAlphas[2], cornerAlphas[3]));
        }
    }

    static Point EdgeMidpoint(Rectangle area, int edgeIndex)
    {
        switch (edgeIndex)
        {
            case 0: return new Point(area.Left, area.Top + area.Height / 2);
            case 1: return new Point(area.Right - 1, area.Top + area.Height / 2);
            case 2: return new Point(area.Left + area.Width / 2, area.Top);
            default: return new Point(area.Left + area.Width / 2, area.Bottom - 1);
        }
    }

    static int RunTests(string exePath)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_reveal_" + Guid.NewGuid().ToString("N"));
        string bankRoot = Path.Combine(tempRoot, "FileBankData");
        string entryItemDir = Path.Combine(bankRoot, "Files", "0639000000000000123", "Trip photos");

        Form form = null;
        try
        {
            Directory.CreateDirectory(entryItemDir);
            File.WriteAllLines(Path.Combine(bankRoot, "dock.txt"), new string[] {
                "0",
                "2500",
                Screen.PrimaryScreen.DeviceName
            });

            Assembly asm = Assembly.LoadFrom(exePath);
            Type shelfType = asm.GetType("Shelf");
            if (shelfType == null)
                throw new InvalidOperationException("Shelf type not found in " + exePath);

            MethodInfo mArrange = shelfType.GetMethod("Arrange", Flags);
            MethodInfo mMoveTo = shelfType.GetMethod("MoveTo", Flags);
            MethodInfo mCardRect = shelfType.GetMethod("CardRect", Flags);
            FieldInfo fOpenness = shelfType.GetField("openness", Flags);
            FieldInfo fTimer = shelfType.GetField("timer", Flags);
            FieldInfo fAnimation = shelfType.GetField("animation", Flags);
            FieldInfo fModal = shelfType.GetField("modal", Flags);
            FieldInfo fSurfaceBitmap = shelfType.GetField("surfaceBitmap", Flags);
            FieldInfo fLastRailRect = shelfType.GetField("lastRailRect", Flags);
            FieldInfo fEdge = shelfType.GetField("edge", Flags);
            FieldInfo fArea = shelfType.GetField("area", Flags);
            PropertyInfo pCardCount = shelfType.GetProperty("CardCount", Flags);

            if (mArrange == null || mMoveTo == null || mCardRect == null ||
                fOpenness == null || fTimer == null || fSurfaceBitmap == null ||
                fLastRailRect == null || fEdge == null || fArea == null || pCardCount == null)
            {
                throw new InvalidOperationException(
                    "Required layered Shelf members not found (need Arrange, MoveTo, CardRect, openness, timer, surfaceBitmap, lastRailRect, edge, area, CardCount).");
            }

            form = (Form)Activator.CreateInstance(shelfType, Flags, null, new object[] { bankRoot }, null);
            form.Show();
            PumpMs(50);

            // Stop timers immediately after show so real cursor / animation never interfere.
            StopTimers(form, fTimer, fAnimation, fModal);

            int cardCount = (int)pCardCount.GetValue(form, null);
            if (cardCount != 1)
                throw new InvalidOperationException("Expected CardCount == 1 for Trip photos folder, got " + cardCount);

            Rectangle workArea = (Rectangle)fArea.GetValue(form);
            Point rightMid = EdgeMidpoint(workArea, 1);
            fOpenness.SetValue(form, 0.0);
            mMoveTo.Invoke(form, new object[] { rightMid });
            StopTimers(form, fTimer, fAnimation, fModal);

            // 1. Step openness from 0 to 1 by 0.05 via reflection and call Arrange().
            List<int> goldCounts = new List<int>();
            Rectangle baselineScreenCard = Rectangle.Empty;
            int prevGold = 0;
            SurfaceStats finalStats = new SurfaceStats();

            for (int step = 0; step <= 20; step++)
            {
                double op = (step == 20) ? 1.0 : step * 0.05;
                fOpenness.SetValue(form, op);
                mArrange.Invoke(form, null);

                Bitmap bmp = RequireSurfaceBitmap(form, fSurfaceBitmap, fLastRailRect);
                Rectangle screenCard = GetScreenCardRect(form, fLastRailRect, mCardRect);
                if (step == 0)
                {
                    baselineScreenCard = screenCard;
                }
                else if (screenCard != baselineScreenCard)
                {
                    throw new InvalidOperationException(string.Format(
                        "Screen-space CardRect drifted at openness={0:F2}: expected {1}, got {2}.",
                        op, baselineScreenCard, screenCard));
                }

                SurfaceStats stats = AnalyzeSurface(bmp);
                if (step > 0 && stats.GoldCount + NonDecreasingTolerance < prevGold)
                {
                    throw new InvalidOperationException(string.Format(
                        "Gold folder pixel count decreased beyond tolerance at openness={0:F2}: prev={1}, cur={2}.",
                        op, prevGold, stats.GoldCount));
                }
                goldCounts.Add(stats.GoldCount);
                prevGold = stats.GoldCount;
                if (step == 20) finalStats = stats;
            }

            if (finalStats.GoldCount < GoldThreshold)
            {
                throw new InvalidOperationException(string.Format(
                    "Final gold folder pixel count {0} is below threshold {1}.",
                    finalStats.GoldCount, GoldThreshold));
            }
            if (form.Opacity < 0.999)
            {
                throw new InvalidOperationException(string.Format(
                    "Final Form.Opacity expected 1.0, got {0:F3}.", form.Opacity));
            }
            if (finalStats.MaxGoldR < 220 || finalStats.MaxGoldG < 180)
            {
                throw new InvalidOperationException(string.Format(
                    "Final reveal opacity appears dimmed: max gold RGB=({0},{1}).",
                    finalStats.MaxGoldR, finalStats.MaxGoldG));
            }

            // 2. No disappearance after reveal: collapse to 0 and re-reveal to 1.
            fOpenness.SetValue(form, 0.0);
            mArrange.Invoke(form, null);
            int prevReGold = 0;
            SurfaceStats reRevealStats = new SurfaceStats();
            for (int step = 0; step <= 20; step++)
            {
                double op = (step == 20) ? 1.0 : step * 0.05;
                fOpenness.SetValue(form, op);
                mArrange.Invoke(form, null);

                Bitmap bmp = RequireSurfaceBitmap(form, fSurfaceBitmap, fLastRailRect);
                Rectangle screenCard = GetScreenCardRect(form, fLastRailRect, mCardRect);
                if (screenCard != baselineScreenCard)
                {
                    throw new InvalidOperationException(string.Format(
                        "Screen-space CardRect drifted during re-reveal at openness={0:F2}: expected {1}, got {2}.",
                        op, baselineScreenCard, screenCard));
                }

                SurfaceStats stats = AnalyzeSurface(bmp);
                if (step > 0 && stats.GoldCount + NonDecreasingTolerance < prevReGold)
                {
                    throw new InvalidOperationException(string.Format(
                        "Re-reveal gold pixel count decreased at openness={0:F2}: prev={1}, cur={2}.",
                        op, prevReGold, stats.GoldCount));
                }
                prevReGold = stats.GoldCount;
                if (step == 20) reRevealStats = stats;
            }

            int minReRevealGold = Math.Max(GoldThreshold, (finalStats.GoldCount * 9) / 10);
            if (reRevealStats.GoldCount < minReRevealGold)
            {
                throw new InvalidOperationException(string.Format(
                    "Gold folder pixels disappeared after re-reveal: first={0}, reReveal={1}.",
                    finalStats.GoldCount, reRevealStats.GoldCount));
            }

            // 3. Alpha / edge anchoring and fixed screen-space CardRect across all four edges.
            string[] edgeNames = new string[] { "Left", "Right", "Top", "Bottom" };
            for (int e = 0; e < 4; e++)
            {
                string edgeName = edgeNames[e];
                fOpenness.SetValue(form, 0.0);
                mMoveTo.Invoke(form, new object[] { EdgeMidpoint(workArea, e) });
                StopTimers(form, fTimer, fAnimation, fModal);

                int actualEdge = Convert.ToInt32(fEdge.GetValue(form), CultureInfo.InvariantCulture);
                if (actualEdge != e)
                {
                    throw new InvalidOperationException(string.Format(
                        "Expected edge {0} ({1}), got {2}.", e, edgeName, actualEdge));
                }

                Rectangle edgeArea = (Rectangle)fArea.GetValue(form);
                Rectangle rail0 = (Rectangle)fLastRailRect.GetValue(form);
                AssertAnchoredToEdge(e, edgeName, rail0, edgeArea);
                Bitmap bmp0 = RequireSurfaceBitmap(form, fSurfaceBitmap, fLastRailRect);
                AssertCollapsedAlpha(e, edgeName, bmp0);
                Rectangle edgeCard0 = GetScreenCardRect(form, fLastRailRect, mCardRect);

                fOpenness.SetValue(form, 0.5);
                mArrange.Invoke(form, null);
                Rectangle rail05 = (Rectangle)fLastRailRect.GetValue(form);
                AssertAnchoredToEdge(e, edgeName, rail05, edgeArea);
                RequireSurfaceBitmap(form, fSurfaceBitmap, fLastRailRect);
                Rectangle edgeCard05 = GetScreenCardRect(form, fLastRailRect, mCardRect);
                if (edgeCard05 != edgeCard0)
                {
                    throw new InvalidOperationException(string.Format(
                        "Edge {0} screen-space CardRect shifted at openness=0.50: {1} -> {2}.",
                        edgeName, edgeCard0, edgeCard05));
                }

                fOpenness.SetValue(form, 1.0);
                mArrange.Invoke(form, null);
                Rectangle rail1 = (Rectangle)fLastRailRect.GetValue(form);
                AssertAnchoredToEdge(e, edgeName, rail1, edgeArea);
                Bitmap bmp1 = RequireSurfaceBitmap(form, fSurfaceBitmap, fLastRailRect);
                AssertExpandedAlpha(e, edgeName, bmp1);
                Rectangle edgeCard1 = GetScreenCardRect(form, fLastRailRect, mCardRect);
                if (edgeCard1 != edgeCard0)
                {
                    throw new InvalidOperationException(string.Format(
                        "Edge {0} screen-space CardRect shifted at openness=1.00: {1} -> {2}.",
                        edgeName, edgeCard0, edgeCard1));
                }

                SurfaceStats edgeStats = AnalyzeSurface(bmp1);
                if (edgeStats.GoldCount < GoldThreshold)
                {
                    throw new InvalidOperationException(string.Format(
                        "Edge {0} final gold pixel count {1} below threshold {2}.",
                        edgeName, edgeStats.GoldCount, GoldThreshold));
                }
                if (edgeStats.MaxGoldR < 220 || edgeStats.MaxGoldG < 180 || form.Opacity < 0.999)
                {
                    throw new InvalidOperationException(string.Format(
                        "Edge {0} final opacity check failed: maxRGB=({1},{2}), Form.Opacity={3:F3}.",
                        edgeName, edgeStats.MaxGoldR, edgeStats.MaxGoldG, form.Opacity));
                }
            }

            string[] countStrs = new string[goldCounts.Count];
            for (int i = 0; i < goldCounts.Count; i++)
                countStrs[i] = goldCounts[i].ToString(CultureInfo.InvariantCulture);

            Console.WriteLine("steps=21");
            Console.WriteLine("gold_series=" + string.Join(",", countStrs));
            Console.WriteLine("gold_final=" + finalStats.GoldCount);
            Console.WriteLine("gold_re_reveal=" + reRevealStats.GoldCount);
            Console.WriteLine("max_gold_rgb=" + finalStats.MaxGoldR + "," + finalStats.MaxGoldG);
            Console.WriteLine("form_opacity=" + form.Opacity.ToString("F3", CultureInfo.InvariantCulture));
            Console.WriteLine(string.Format(
                "screen_card_rect={0},{1},{2},{3}",
                baselineScreenCard.X, baselineScreenCard.Y, baselineScreenCard.Width, baselineScreenCard.Height));
            Console.WriteLine("all_four_edges_anchored=true");
            Console.WriteLine("reveal_passed=true");
            return 0;
        }
        finally
        {
            if (form != null && !form.IsDisposed) form.Dispose();
            PumpMs(20);
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                    break;
                }
                catch
                {
                    Thread.Sleep(30);
                }
            }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: Reveal.exe <absolute path to FileBank.exe>");
            return 2;
        }

        string exePath = Path.GetFullPath(args[0]);
        SetProcessDPIAware();
        Application.EnableVisualStyles();

        try
        {
            return RunTests(exePath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Reveal test failed: " + ex.Message);
            return 1;
        }
    }
}
