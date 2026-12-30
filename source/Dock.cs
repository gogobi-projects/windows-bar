using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

sealed partial class Shelf
{
    const float RailLength = 160f;
    const float RailThickness = 18f;
    const float EmptyRailThickness = 30f;
    const float GripHalfLength = 18f;
    const int PanelCornerDiameter = 36;

    GraphicsPath railPath;
    GraphicsPath gripPath;
    Pen gripPen;
    Matrix translateMatrix;
    bool dockDisposedHooked;
    Rectangle dragStrip;
    Rectangle lastArrangeArea;
    double lastArrangeS = double.NaN;
    int lastArrangeCards = -1;
    Edge lastArrangeEdge;
    float lastArrangeOpen = -1f;
    Rectangle lastRailRect;
    float lastThickness = -1f;
    float lastArmT = -1f;
    int lastCornerIndex = -2;
    int lastStraightEdge = -1;
    double lastStraightU = double.NaN;
    bool lastArrangeMusic;
    float lastArrangePulse = -1f;
    Rectangle compactMusicRect;

    double AreaWidth { get { return Math.Max(1.0, area.Width); } }
    double AreaHeight { get { return Math.Max(1.0, area.Height); } }

    double EdgeToPerimeter(Edge e, double frac)
    {
        double f = Math.Max(0.0, Math.Min(1.0, frac));
        double w = AreaWidth, h = AreaHeight;
        switch (e) {
            case Edge.Top: return f * w;
            case Edge.Right: return w + f * h;
            case Edge.Bottom: return w + h + (1.0 - f) * w;
            default: return 2.0 * w + h + (1.0 - f) * h;
        }
    }

    void PerimeterToEdge(double s, out Edge outEdge, out double outFrac)
    {
        double w = AreaWidth, h = AreaHeight;
        double p = 2.0 * w + 2.0 * h;
        double wrapped = ((s % p) + p) % p;
        if (wrapped < w) {
            outEdge = Edge.Top;
            outFrac = wrapped / w;
        } else if (wrapped < w + h) {
            outEdge = Edge.Right;
            outFrac = (wrapped - w) / h;
        } else if (wrapped < 2.0 * w + h) {
            outEdge = Edge.Bottom;
            outFrac = 1.0 - (wrapped - w - h) / w;
        } else {
            outEdge = Edge.Left;
            outFrac = 1.0 - (wrapped - 2.0 * w - h) / h;
        }
    }

    void UpdatePerimeterFromPoint(Point pt)
    {
        double w = AreaWidth, h = AreaHeight;
        double px = Math.Max(area.Left, Math.Min(area.Right, pt.X));
        double py = Math.Max(area.Top, Math.Min(area.Bottom, pt.Y));
        double dLeft = px - area.Left;
        double dRight = area.Right - px;
        double dTop = py - area.Top;
        double dBottom = area.Bottom - py;
        double cornerBox = Math.Min(48.0, Math.Min(w, h) * 0.25);

        double s;
        if (cornerBox > 1.0 && dLeft < cornerBox && dTop < cornerBox) {
            s = ProjectCorner(cornerBox, dLeft, dTop, 2.0 * w + 2.0 * h, 0.0, true);
        } else if (cornerBox > 1.0 && dRight < cornerBox && dTop < cornerBox) {
            s = ProjectCorner(cornerBox, dTop, dRight, w, w, false);
        } else if (cornerBox > 1.0 && dRight < cornerBox && dBottom < cornerBox) {
            s = ProjectCorner(cornerBox, dRight, dBottom, w + h, w + h, false);
        } else if (cornerBox > 1.0 && dLeft < cornerBox && dBottom < cornerBox) {
            s = ProjectCorner(cornerBox, dBottom, dLeft, 2.0 * w + h, 2.0 * w + h, false);
        } else {
            double minD = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));
            if (minD == dTop) s = dLeft;
            else if (minD == dRight) s = w + dTop;
            else if (minD == dBottom) s = w + h + dRight;
            else s = 2.0 * w + h + dBottom;
        }

        Edge nextEdge;
        double nextFrac;
        PerimeterToEdge(s, out nextEdge, out nextFrac);
        edge = nextEdge;
        fraction = nextFrac;
    }

    static double ProjectCorner(double c, double dBefore, double dAfter, double cornerS, double afterBase, bool wrapBefore)
    {
        double uBefore = c - dBefore;
        double uAfter = c - dAfter;
        if (uBefore >= uAfter) {
            if (uBefore <= 1e-6) return cornerS;
            double hitBefore = c * (dAfter - dBefore) / uBefore;
            return cornerS - hitBefore;
        }
        double hitAfter = c * (dBefore - dAfter) / uAfter;
        return afterBase + hitAfter;
    }

    double EdgeLen(int e)
    {
        return (e & 1) == 0 ? AreaWidth : AreaHeight;
    }

    PointF EdgeOrigin(int e)
    {
        switch (e & 3) {
            case 0: return new PointF(area.Left, area.Top);
            case 1: return new PointF(area.Right, area.Top);
            case 2: return new PointF(area.Right, area.Bottom);
            default: return new PointF(area.Left, area.Bottom);
        }
    }

    static void EdgeAxes(int e, out float tx, out float ty, out float nx, out float ny)
    {
        switch (e & 3) {
            case 0: tx = 1f; ty = 0f; nx = 0f; ny = 1f; break;
            case 1: tx = 0f; ty = 1f; nx = -1f; ny = 0f; break;
            case 2: tx = -1f; ty = 0f; nx = 0f; ny = -1f; break;
            default: tx = 0f; ty = -1f; nx = 1f; ny = 0f; break;
        }
    }

    static float EdgeAngle(int e)
    {
        return (e & 3) * 90f;
    }

    PointF PtOnEdge(int e, double u)
    {
        PointF o = EdgeOrigin(e);
        float tx, ty, nx, ny;
        EdgeAxes(e, out tx, out ty, out nx, out ny);
        return new PointF((float)(o.X + u * tx), (float)(o.Y + u * ty));
    }

    PointF PtInward(int e, double u, double dist)
    {
        PointF o = EdgeOrigin(e);
        float tx, ty, nx, ny;
        EdgeAxes(e, out tx, out ty, out nx, out ny);
        return new PointF((float)(o.X + u * tx + dist * nx), (float)(o.Y + u * ty + dist * ny));
    }

    void LocatePerimeter(double s, out int e, out double u)
    {
        double w = AreaWidth, h = AreaHeight;
        double p = 2.0 * w + 2.0 * h;
        double wrapped = ((s % p) + p) % p;
        if (wrapped < w) { e = 0; u = wrapped; }
        else if (wrapped < w + h) { e = 1; u = wrapped - w; }
        else if (wrapped < 2.0 * w + h) { e = 2; u = wrapped - w - h; }
        else { e = 3; u = wrapped - 2.0 * w - h; }
    }

    GraphicsPath BuildRailScreenPath(double s, float length, float thickness)
    {
        double w = AreaWidth, h = AreaHeight;
        double p = 2.0 * w + 2.0 * h;
        double maxLen = Math.Min(length, Math.Min(w, h) * 1.5);
        double t = Math.Min(thickness, Math.Min(w, h) * 0.45);
        double half = maxLen * 0.5;
        double coreLen = Math.Max(1.0, maxLen - 2.0 * t);

        int e0;
        double u0;
        LocatePerimeter(s - (half - t), out e0, out u0);

        int e1;
        double u1;
        bool crossesCorner;
        double rem0 = EdgeLen(e0) - u0;
        if (coreLen <= rem0) {
            e1 = e0;
            u1 = u0 + coreLen;
            crossesCorner = false;
        } else {
            e1 = (e0 + 1) & 3;
            u1 = Math.Min(EdgeLen(e1), coreLen - rem0);
            crossesCorner = true;
        }

        PointF c0 = PtOnEdge(e0, u0);
        PointF c1 = PtOnEdge(e1, u1);
        double rem1 = EdgeLen(e1) - u1;

        var path = new GraphicsPath();

        // Outer boundary along perimeter
        PointF outerStart;
        if (u0 < t) {
            int prev = (e0 + 3) & 3;
            double spill = Math.Sqrt(Math.Max(0.0, t * t - u0 * u0));
            outerStart = PtOnEdge(prev, EdgeLen(prev) - spill);
            path.AddLine(outerStart, EdgeOrigin(e0));
        } else {
            outerStart = PtOnEdge(e0, u0 - t);
        }

        if (crossesCorner) {
            PointF corner = EdgeOrigin(e1);
            if (u0 < t) path.AddLine(EdgeOrigin(e0), corner);
            else path.AddLine(outerStart, corner);

            if (rem1 < t) {
                int next = (e1 + 1) & 3;
                double spill = Math.Sqrt(Math.Max(0.0, t * t - rem1 * rem1));
                PointF outerEnd = PtOnEdge(next, spill);
                path.AddLine(corner, EdgeOrigin(next));
                path.AddLine(EdgeOrigin(next), outerEnd);
            } else {
                PointF outerEnd = PtOnEdge(e1, u1 + t);
                path.AddLine(corner, outerEnd);
            }
        } else {
            if (rem1 < t) {
                int next = (e1 + 1) & 3;
                double spill = Math.Sqrt(Math.Max(0.0, t * t - rem1 * rem1));
                PointF outerEnd = PtOnEdge(next, spill);
                if (u0 < t) path.AddLine(EdgeOrigin(e0), EdgeOrigin(next));
                else path.AddLine(outerStart, EdgeOrigin(next));
                path.AddLine(EdgeOrigin(next), outerEnd);
            } else {
                PointF outerEnd = PtOnEdge(e1, u1 + t);
                if (u0 < t) path.AddLine(EdgeOrigin(e0), outerEnd);
                else path.AddLine(outerStart, outerEnd);
            }
        }

        // End cap at C1
        float startAng1, endAng1;
        PointF innerEnd1;
        if (rem1 < t) {
            startAng1 = EdgeAngle(e1) + (float)(Math.Acos(Math.Max(-1.0, Math.Min(1.0, rem1 / t))) * 180.0 / Math.PI);
            endAng1 = EdgeAngle(e1) + 90f;
            innerEnd1 = PtInward(e1, u1, t);
        } else if (crossesCorner && u1 < t) {
            startAng1 = EdgeAngle(e1);
            endAng1 = EdgeAngle(e1) + 90f - (float)(Math.Asin(Math.Max(-1.0, Math.Min(1.0, (t - u1) / t))) * 180.0 / Math.PI);
            double dx = Math.Sqrt(Math.Max(0.0, t * t - (t - u1) * (t - u1)));
            innerEnd1 = PtInward(e0, EdgeLen(e0) - dx, t);
        } else {
            startAng1 = EdgeAngle(e1);
            endAng1 = EdgeAngle(e1) + 90f;
            innerEnd1 = PtInward(e1, u1, t);
        }
        float sweep1 = endAng1 - startAng1;
        if (sweep1 > 0.05f) {
            path.AddArc((float)(c1.X - t), (float)(c1.Y - t), (float)(2.0 * t), (float)(2.0 * t), startAng1, sweep1);
        }

        // Inner boundary back to C0
        PointF innerEnd0;
        float startAng0, endAng0;
        if (u0 < t) {
            innerEnd0 = PtInward(e0, u0, t);
            startAng0 = EdgeAngle(e0) + 90f;
            endAng0 = EdgeAngle(e0) + 90f + (float)(Math.Asin(Math.Max(-1.0, Math.Min(1.0, u0 / t))) * 180.0 / Math.PI);
        } else if (crossesCorner && rem0 < t) {
            double dy = Math.Sqrt(Math.Max(0.0, t * t - (t - rem0) * (t - rem0)));
            innerEnd0 = PtInward(e1, dy, t);
            startAng0 = EdgeAngle(e0) + 90f + (float)(Math.Asin(Math.Max(-1.0, Math.Min(1.0, (t - rem0) / t))) * 180.0 / Math.PI);
            endAng0 = EdgeAngle(e0) + 180f;
        } else {
            innerEnd0 = PtInward(e0, u0, t);
            startAng0 = EdgeAngle(e0) + 90f;
            endAng0 = EdgeAngle(e0) + 180f;
        }

        if (crossesCorner && u1 >= t && rem0 >= t) {
            PointF innerCorner = PtInward(e1, t, t);
            path.AddLine(innerEnd1, innerCorner);
            path.AddLine(innerCorner, innerEnd0);
        } else {
            path.AddLine(innerEnd1, innerEnd0);
        }

        // Start cap at C0
        float sweep0 = endAng0 - startAng0;
        if (sweep0 > 0.05f) {
            path.AddArc((float)(c0.X - t), (float)(c0.Y - t), (float)(2.0 * t), (float)(2.0 * t), startAng0, sweep0);
        }

        path.CloseFigure();
        return path;
    }

    GraphicsPath BuildGripScreenPath(double s, float halfLen, float inset)
    {
        double w = AreaWidth, h = AreaHeight;
        double p = 2.0 * w + 2.0 * h;
        double a = s - halfLen, b = s + halfLen;
        double[] corners = new double[] { 0.0, w, w + h, 2.0 * w + h };
        double d2 = 2.0 * inset;

        var path = new GraphicsPath();
        for (int k = 0; k < 4; k++) {
            double ks = corners[k];
            while (ks - s > p * 0.5) ks -= p;
            while (s - ks > p * 0.5) ks += p;
            double z0 = ks - d2, z1 = ks + d2;
            if (b > z0 && a < z1) {
                int prev = (k + 3) & 3;
                int next = k;
                double prevLen = EdgeLen(prev);
                if (a < z0) {
                    path.AddLine(PtInward(prev, prevLen - (ks - a), inset), PtInward(prev, prevLen - d2, inset));
                }
                double alpha0 = (Math.Max(a, z0) - z0) / (4.0 * inset);
                double alpha1 = (Math.Min(b, z1) - z0) / (4.0 * inset);
                float startAng = EdgeAngle(prev) - 90f + 90f * (float)alpha0;
                float sweepAng = 90f * (float)(alpha1 - alpha0);
                if (sweepAng > 0.05f) {
                    PointF arcCenter = PtInward(next, d2, d2);
                    path.AddArc(arcCenter.X - inset, arcCenter.Y - inset, 2f * inset, 2f * inset, startAng, sweepAng);
                }
                if (b > z1) {
                    path.AddLine(PtInward(next, d2, inset), PtInward(next, b - ks, inset));
                }
                return path;
            }
        }

        int e;
        double u;
        LocatePerimeter(s, out e, out u);
        path.AddLine(PtInward(e, u - halfLen, inset), PtInward(e, u + halfLen, inset));
        return path;
    }

    void EnsureDockCleanupHooked()
    {
        if (!dockDisposedHooked) {
            dockDisposedHooked = true;
            Disposed += OnDockDisposed;
        }
    }

    void OnDockDisposed(object sender, EventArgs e)
    {
        DisposeDockResources();
    }

    void DisposeDockResources()
    {
        if (railPath != null) { railPath.Dispose(); railPath = null; }
        if (gripPath != null) { gripPath.Dispose(); gripPath = null; }
        if (gripPen != null) { gripPen.Dispose(); gripPen = null; }
        if (translateMatrix != null) { translateMatrix.Dispose(); translateMatrix = null; }
        lastStraightEdge = -1;
        lastStraightU = double.NaN;
    }

    bool TryGetStraightCollapsedEdge(double s, float thickness, out int straightEdge, out double straightU)
    {
        double w = AreaWidth, h = AreaHeight;
        double minDim = Math.Min(w, h);
        double maxLen = Math.Min(RailLength, minDim * 1.5);
        double t = Math.Min(thickness, minDim * 0.45);
        if (maxLen - 2.0 * t < 1.0) {
            straightEdge = -1;
            straightU = double.NaN;
            return false;
        }
        double half = maxLen * 0.5;
        double clearance = Math.Max(half, GripHalfLength + thickness) + 0.01;
        LocatePerimeter(s, out straightEdge, out straightU);
        double edgeLen = EdgeLen(straightEdge);
        if (straightU >= clearance && straightU <= edgeLen - clearance)
            return true;
        straightEdge = -1;
        straightU = double.NaN;
        return false;
    }

    RectangleF RailBoundsForEdge(int e, double startU, double endU, double t)
    {
        double len = EdgeLen(e);
        double uA = Math.Max(0.0, Math.Min(len, startU));
        double uB = Math.Max(uA, Math.Min(len, endU));
        switch (e & 3) {
            case 0: return RectangleF.FromLTRB((float)(area.Left + uA), area.Top, (float)(area.Left + uB), (float)(area.Top + t));
            case 1: return RectangleF.FromLTRB((float)(area.Right - t), (float)(area.Top + uA), area.Right, (float)(area.Top + uB));
            case 2: return RectangleF.FromLTRB((float)(area.Right - uB), (float)(area.Bottom - t), (float)(area.Right - uA), area.Bottom);
            default: return RectangleF.FromLTRB(area.Left, (float)(area.Bottom - uB), (float)(area.Left + t), (float)(area.Bottom - uA));
        }
    }

    void ComputeCollapsedRailInfo(double s, float thickness, out RectangleF railBounds, out int cornerIndex)
    {
        double w = AreaWidth, h = AreaHeight;
        double minDim = Math.Min(w, h);
        double maxLen = Math.Min(RailLength, minDim * 1.5);
        double t = Math.Min(thickness, minDim * 0.45);
        double half = maxLen * 0.5;
        double coreLen = Math.Max(1.0, maxLen - 2.0 * t);

        int e0;
        double u0;
        LocatePerimeter(s - (half - t), out e0, out u0);
        double rem0 = EdgeLen(e0) - u0;

        if (coreLen <= rem0) {
            double u1 = u0 + coreLen;
            railBounds = RailBoundsForEdge(e0, u0 - t, u1 + t, t);
            cornerIndex = -1;
            return;
        }

        int e1 = (e0 + 1) & 3;
        double u1c = Math.Min(EdgeLen(e1), coreLen - rem0);
        double spanPrev = Math.Max(t, Math.Min(EdgeLen(e0), rem0 + t));
        double spanNext = Math.Max(t, Math.Min(EdgeLen(e1), u1c + t));

        switch (e1) {
            case 0: railBounds = RectangleF.FromLTRB(area.Left, area.Top, (float)(area.Left + spanNext), (float)(area.Top + spanPrev)); break;
            case 1: railBounds = RectangleF.FromLTRB((float)(area.Right - spanPrev), area.Top, area.Right, (float)(area.Top + spanNext)); break;
            case 2: railBounds = RectangleF.FromLTRB((float)(area.Right - spanNext), (float)(area.Bottom - spanPrev), area.Right, area.Bottom); break;
            default: railBounds = RectangleF.FromLTRB(area.Left, (float)(area.Bottom - spanNext), (float)(area.Left + spanPrev), area.Bottom); break;
        }

        cornerIndex = (railBounds.Width > t + 1.0 && railBounds.Height > t + 1.0) ? e1 : -1;
    }

    RectangleF ComputeExpandedRect(RectangleF railBounds, int cards)
    {
        bool vertical = edge == Edge.Left || edge == Edge.Right;
        int fullW = vertical ? 140 : 16 + 124 * cards;
        int fullH = vertical ? 16 + 134 * cards : 150;
        int inset = (int)Math.Round(RailThickness);
        int totalW = Math.Min(area.Width, vertical ? fullW + inset : fullW);
        int totalH = Math.Min(area.Height, vertical ? fullH : fullH + inset);
        if (totalW <= 0 || totalH <= 0) return RectangleF.Empty;

        int x, y;
        if (!vertical) {
            int cx = area.Left + (int)Math.Round(fraction * area.Width);
            x = Math.Max(area.Left, Math.Min(area.Right - totalW, cx - totalW / 2));
            if (railBounds.Left <= area.Left + 0.5f && x > area.Left) x = area.Left;
            else if (railBounds.Right >= area.Right - 0.5f && x + totalW < area.Right) x = area.Right - totalW;
            y = edge == Edge.Top ? area.Top : area.Bottom - totalH;
        } else {
            int cy = area.Top + (int)Math.Round(fraction * area.Height);
            y = Math.Max(area.Top, Math.Min(area.Bottom - totalH, cy - totalH / 2));
            if (railBounds.Top <= area.Top + 0.5f && y > area.Top) y = area.Top;
            else if (railBounds.Bottom >= area.Bottom - 0.5f && y + totalH < area.Bottom) y = area.Bottom - totalH;
            x = edge == Edge.Left ? area.Left : area.Right - totalW;
        }
        return new RectangleF(x, y, totalW, totalH);
    }

    static GraphicsPath BuildEdgeFlushRoundedRect(RectangleF r, Rectangle bounds, float radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 1f || r.Height <= 1f) {
            path.AddRectangle(r);
            return path;
        }
        const float eps = 0.5f;
        bool flushL = r.Left <= bounds.Left + eps;
        bool flushT = r.Top <= bounds.Top + eps;
        bool flushR = r.Right >= bounds.Right - eps;
        bool flushB = r.Bottom >= bounds.Bottom - eps;

        float rTL = (flushL || flushT) ? 0f : Math.Min(radius, Math.Min(flushR ? r.Width : r.Width * 0.5f, flushB ? r.Height : r.Height * 0.5f));
        float rTR = (flushR || flushT) ? 0f : Math.Min(radius, Math.Min(flushL ? r.Width : r.Width * 0.5f, flushB ? r.Height : r.Height * 0.5f));
        float rBR = (flushR || flushB) ? 0f : Math.Min(radius, Math.Min(flushL ? r.Width : r.Width * 0.5f, flushT ? r.Height : r.Height * 0.5f));
        float rBL = (flushL || flushB) ? 0f : Math.Min(radius, Math.Min(flushR ? r.Width : r.Width * 0.5f, flushT ? r.Height : r.Height * 0.5f));

        if (rTL <= 0.5f) rTL = 0f;
        if (rTR <= 0.5f) rTR = 0f;
        if (rBR <= 0.5f) rBR = 0f;
        if (rBL <= 0.5f) rBL = 0f;

        if (rTL == 0f && rTR == 0f && rBR == 0f && rBL == 0f) {
            path.AddRectangle(r);
            return path;
        }

        if (r.Right - rTR > r.Left + rTL + 0.05f)
            path.AddLine(r.Left + rTL, r.Top, r.Right - rTR, r.Top);
        if (rTR > 0f)
            path.AddArc(r.Right - 2f * rTR, r.Top, 2f * rTR, 2f * rTR, 270f, 90f);

        if (r.Bottom - rBR > r.Top + rTR + 0.05f)
            path.AddLine(r.Right, r.Top + rTR, r.Right, r.Bottom - rBR);
        if (rBR > 0f)
            path.AddArc(r.Right - 2f * rBR, r.Bottom - 2f * rBR, 2f * rBR, 2f * rBR, 0f, 90f);

        if (r.Right - rBR > r.Left + rBL + 0.05f)
            path.AddLine(r.Right - rBR, r.Bottom, r.Left + rBL, r.Bottom);
        if (rBL > 0f)
            path.AddArc(r.Left, r.Bottom - 2f * rBL, 2f * rBL, 2f * rBL, 90f, 90f);

        if (r.Bottom - rBL > r.Top + rTL + 0.05f)
            path.AddLine(r.Left, r.Bottom - rBL, r.Left, r.Top + rTL);
        if (rTL > 0f)
            path.AddArc(r.Left, r.Top, 2f * rTL, 2f * rTL, 180f, 90f);

        path.CloseFigure();
        return path;
    }

    static PointF CornerPt(float cx, float cy, float sx, float sy, float ix, float iy)
    {
        return new PointF(cx + sx * ix, cy + sy * iy);
    }

    static PointF LerpPt(PointF a, PointF b, float t)
    {
        return new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

    static GraphicsPath BuildCornerMorphPath(RectangleF r, int cornerIndex, float radius, float tArm)
    {
        float cx = (cornerIndex == 0 || cornerIndex == 3) ? r.Left : r.Right;
        float cy = (cornerIndex == 0 || cornerIndex == 1) ? r.Top : r.Bottom;
        float sx = (cornerIndex == 0 || cornerIndex == 3) ? 1f : -1f;
        float sy = (cornerIndex == 0 || cornerIndex == 1) ? 1f : -1f;

        float rad = Math.Min(radius, Math.Min(r.Width, r.Height) * 0.45f);
        float armW = rad + (r.Width - rad) * tArm;
        float armH = rad + (r.Height - rad) * tArm;
        float dX = r.Width - armW;
        float dY = r.Height - armH;

        var path = new GraphicsPath();
        PointF pTopRight = CornerPt(cx, cy, sx, sy, r.Width, 0f);
        PointF pCorner = CornerPt(cx, cy, sx, sy, 0f, 0f);
        PointF pBotLeft = CornerPt(cx, cy, sx, sy, 0f, r.Height);

        path.AddLine(pTopRight, pCorner);
        path.AddLine(pCorner, pBotLeft);

        if (dX > rad && dY > rad) {
            if (armW > rad + 0.05f)
                path.AddLine(pBotLeft, CornerPt(cx, cy, sx, sy, armW - rad, r.Height));
            path.AddBezier(
                CornerPt(cx, cy, sx, sy, armW - rad, r.Height),
                CornerPt(cx, cy, sx, sy, armW - rad * 0.4477f, r.Height),
                CornerPt(cx, cy, sx, sy, armW, r.Height - rad * 0.4477f),
                CornerPt(cx, cy, sx, sy, armW, r.Height - rad));
            PointF inner = CornerPt(cx, cy, sx, sy, armW, armH);
            path.AddLine(CornerPt(cx, cy, sx, sy, armW, r.Height - rad), inner);
            path.AddLine(inner, CornerPt(cx, cy, sx, sy, r.Width - rad, armH));
            path.AddBezier(
                CornerPt(cx, cy, sx, sy, r.Width - rad, armH),
                CornerPt(cx, cy, sx, sy, r.Width - rad * 0.4477f, armH),
                CornerPt(cx, cy, sx, sy, r.Width, armH - rad * 0.4477f),
                CornerPt(cx, cy, sx, sy, r.Width, armH - rad));
            if (armH > rad + 0.05f)
                path.AddLine(CornerPt(cx, cy, sx, sy, r.Width, armH - rad), pTopRight);
        } else {
            float ux = 1f - Math.Min(1f, Math.Max(0f, dX) / Math.Max(0.001f, rad));
            float uy = 1f - Math.Min(1f, Math.Max(0f, dY) / Math.Max(0.001f, rad));
            float u = Math.Min(ux, uy);
            PointF endA = CornerPt(cx, cy, sx, sy, armW - rad, r.Height);
            PointF endB = CornerPt(cx, cy, sx, sy, r.Width, armH - rad);
            PointF inner = CornerPt(cx, cy, sx, sy, armW, armH);
            PointF c1 = LerpPt(inner, CornerPt(cx, cy, sx, sy, r.Width - rad * 0.4477f, r.Height), u);
            PointF c2 = LerpPt(inner, CornerPt(cx, cy, sx, sy, r.Width, r.Height - rad * 0.4477f), u);
            if (armW > rad + 0.05f)
                path.AddLine(pBotLeft, endA);
            path.AddBezier(endA, c1, c2, endB);
            if (armH > rad + 0.05f)
                path.AddLine(endB, pTopRight);
        }

        path.CloseFigure();
        return path;
    }

    Rectangle ComputeCompactMusicClientRect(int straightEdge, double straightU, float baseThickness, Rectangle bounds)
    {
        double maxLen = Math.Min(RailLength, Math.Min(AreaWidth, AreaHeight) * 1.5);
        double tBase = Math.Min(baseThickness, Math.Min(AreaWidth, AreaHeight) * 0.45);
        Rectangle screenCompact = EnclosingRect(
            RailBoundsForEdge(straightEdge, straightU - maxLen * 0.5, straightU + maxLen * 0.5, tBase));
        return new Rectangle(
            screenCompact.X - bounds.X,
            screenCompact.Y - bounds.Y,
            screenCompact.Width,
            screenCompact.Height);
    }

    static Rectangle EnclosingRect(RectangleF rf)
    {
        const float eps = 0.001f;
        int l = (int)Math.Floor(rf.Left + eps);
        int t = (int)Math.Floor(rf.Top + eps);
        int r = (int)Math.Ceiling(rf.Right - eps);
        int b = (int)Math.Ceiling(rf.Bottom - eps);
        return Rectangle.FromLTRB(l, t, Math.Max(l + 1, r), Math.Max(t + 1, b));
    }

    void Arrange()
    {
        EnsureDockCleanupHooked();
        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        int cards = Math.Max(0, Math.Min(3, CardCount));
        float clampedOpen = (float)Math.Max(0.0, Math.Min(1.0, openness));
        bool hasMusic = HasMusic;
        float pulsePx = Math.Max(0f, pulseOffsetPx);

        if (railPath != null && lastArrangeArea == area && lastArrangeS == s &&
            lastArrangeCards == cards && lastArrangeEdge == edge && lastArrangeOpen == clampedOpen &&
            lastArrangeMusic == hasMusic && lastArrangePulse == pulsePx) {
            return;
        }

        bool morphing = cards > 0 && clampedOpen > 0.001f;
        float baseThickness = cards == 0
            ? RailThickness + (EmptyRailThickness - RailThickness) * clampedOpen
            : RailThickness;
        float thickness = baseThickness + pulsePx;

        GraphicsPath screenRail;
        GraphicsPath screenGrip = null;
        Rectangle totalBounds;
        int cornerIndex = -1;
        float armT = -1f;
        int straightEdge = -1;
        double straightU = double.NaN;
        bool isStraight = false;

        if (!morphing) {
            if (railPath != null && cards == 0 && lastArrangeCards == 0 && lastArrangeArea == area &&
                lastArrangeS == s && lastArrangeMusic == hasMusic && clampedOpen > 0f && clampedOpen < 1f &&
                pulsePx == 0f && lastArrangePulse == 0f &&
                Math.Abs(thickness - lastThickness) < 0.25f) {
                lastArrangeOpen = clampedOpen;
                return;
            }
            isStraight = TryGetStraightCollapsedEdge(s, thickness, out straightEdge, out straightU);
            if (isStraight && railPath != null && gripPath != null && !lastRailRect.IsEmpty &&
                lastStraightEdge == straightEdge && lastArrangeArea == area &&
                lastArrangeMusic == hasMusic &&
                thickness == lastThickness && (IsHandleCreated || Bounds == lastRailRect)) {
                int du = (int)Math.Round(straightU - lastStraightU);
                int dx = 0, dy = 0;
                switch (straightEdge) {
                    case 0: dx = du; break;
                    case 1: dy = du; break;
                    case 2: dx = -du; break;
                    default: dy = -du; break;
                }
                Rectangle nextBounds = new Rectangle(lastRailRect.X + dx, lastRailRect.Y + dy, lastRailRect.Width, lastRailRect.Height);
                bool visualChanged = clampedOpen != lastArrangeOpen || cards != lastArrangeCards;
                lastArrangeS = s;
                lastArrangeCards = cards;
                lastArrangeEdge = edge;
                lastArrangeOpen = clampedOpen;
                lastArrangeMusic = hasMusic;
                lastArrangePulse = pulsePx;
                lastRailRect = nextBounds;
                lastStraightU = straightU;
                compactMusicRect = (HasMusic && pulsePx > 0f)
                    ? ComputeCompactMusicClientRect(straightEdge, straightU, baseThickness, nextBounds)
                    : new Rectangle(0, 0, nextBounds.Width, nextBounds.Height);
                if (!IsHandleCreated) {
                    if (dx != 0 || dy != 0)
                        Bounds = nextBounds;
                } else if (dx != 0 || dy != 0 || visualChanged) {
                    PresentFrame();
                }
                SyncMusicTimer();
                return;
            }
            screenRail = BuildRailScreenPath(s, RailLength, thickness);
            screenGrip = BuildGripScreenPath(s, GripHalfLength, baseThickness * 0.5f);
            totalBounds = Rectangle.Intersect(EnclosingRect(screenRail.GetBounds()), area);
            if (totalBounds.IsEmpty) totalBounds = EnclosingRect(screenRail.GetBounds());
        } else {
            RectangleF railBounds;
            ComputeCollapsedRailInfo(s, RailThickness, out railBounds, out cornerIndex);
            RectangleF expandedRect = ComputeExpandedRect(railBounds, cards);
            RectangleF morphedRect;
            if (expandedRect.IsEmpty) {
                morphedRect = railBounds;
            } else {
                morphedRect = RectangleF.FromLTRB(
                    railBounds.Left + (expandedRect.Left - railBounds.Left) * clampedOpen,
                    railBounds.Top + (expandedRect.Top - railBounds.Top) * clampedOpen,
                    railBounds.Right + (expandedRect.Right - railBounds.Right) * clampedOpen,
                    railBounds.Bottom + (expandedRect.Bottom - railBounds.Bottom) * clampedOpen);
            }

            if (pulsePx > 0f) {
                switch (edge) {
                    case Edge.Left:
                        morphedRect = RectangleF.FromLTRB(
                            morphedRect.Left,
                            morphedRect.Top,
                            Math.Min(area.Right, morphedRect.Right + pulsePx),
                            morphedRect.Bottom);
                        break;
                    case Edge.Right:
                        morphedRect = RectangleF.FromLTRB(
                            Math.Max(area.Left, morphedRect.Left - pulsePx),
                            morphedRect.Top,
                            morphedRect.Right,
                            morphedRect.Bottom);
                        break;
                    case Edge.Top:
                        morphedRect = RectangleF.FromLTRB(
                            morphedRect.Left,
                            morphedRect.Top,
                            morphedRect.Right,
                            Math.Min(area.Bottom, morphedRect.Bottom + pulsePx));
                        break;
                    default:
                        morphedRect = RectangleF.FromLTRB(
                            morphedRect.Left,
                            Math.Max(area.Top, morphedRect.Top - pulsePx),
                            morphedRect.Right,
                            morphedRect.Bottom);
                        break;
                }
            }

            totalBounds = Rectangle.Intersect(EnclosingRect(morphedRect), area);
            if (totalBounds.IsEmpty) totalBounds = EnclosingRect(morphedRect);

            if (cornerIndex >= 0 && clampedOpen < 0.30f) {
                float u = clampedOpen / 0.30f;
                armT = u * u * (3f - 2f * u);
            } else {
                cornerIndex = -1;
                armT = 1f;
            }

            bool needGrip = clampedOpen < 0.18f;
            if (railPath != null && lastArrangeArea == area && lastArrangeCards == cards &&
                lastArrangeEdge == edge && lastArrangeS == s && lastArrangeMusic == hasMusic &&
                totalBounds == lastRailRect &&
                pulsePx == 0f && lastArrangePulse == 0f &&
                cornerIndex == lastCornerIndex && Math.Abs(armT - lastArmT) < 0.015f &&
                !needGrip && gripPath == null && clampedOpen > 0.18f && clampedOpen < 1f) {
                lastArrangeOpen = clampedOpen;
                if (IsHandleCreated)
                    PresentFrame();
                return;
            }

            screenRail = cornerIndex >= 0
                ? BuildCornerMorphPath(morphedRect, cornerIndex, RailThickness + pulsePx, armT)
                : BuildEdgeFlushRoundedRect(morphedRect, area, RailThickness);

            if (needGrip) {
                screenGrip = BuildGripScreenPath(s, GripHalfLength, RailThickness * 0.5f);
            }
        }

        if (!IsHandleCreated) {
            if (Bounds != totalBounds)
                Bounds = totalBounds;
        }

        Rectangle actualBounds = totalBounds;
        if (translateMatrix == null) translateMatrix = new Matrix();
        translateMatrix.Reset();
        translateMatrix.Translate(-actualBounds.X, -actualBounds.Y);
        screenRail.Transform(translateMatrix);
        if (screenGrip != null)
            screenGrip.Transform(translateMatrix);

        Rectangle clientBounds = new Rectangle(0, 0, actualBounds.Width, actualBounds.Height);
        int insetPx = Math.Min((int)Math.Round(RailThickness), (edge == Edge.Left || edge == Edge.Right) ? actualBounds.Width : actualBounds.Height);

        if (!morphing) {
            body = Rectangle.Empty;
            dragStrip = clientBounds;
            grip = clientBounds;
        } else {
            if (edge == Edge.Right) {
                int split = Math.Max(0, actualBounds.Width - insetPx);
                body = new Rectangle(0, 0, split, actualBounds.Height);
                dragStrip = new Rectangle(split, 0, insetPx, actualBounds.Height);
            } else if (edge == Edge.Left) {
                body = new Rectangle(insetPx, 0, Math.Max(0, actualBounds.Width - insetPx), actualBounds.Height);
                dragStrip = new Rectangle(0, 0, insetPx, actualBounds.Height);
            } else if (edge == Edge.Top) {
                body = new Rectangle(0, insetPx, actualBounds.Width, Math.Max(0, actualBounds.Height - insetPx));
                dragStrip = new Rectangle(0, 0, actualBounds.Width, insetPx);
            } else {
                int split = Math.Max(0, actualBounds.Height - insetPx);
                body = new Rectangle(0, 0, actualBounds.Width, split);
                dragStrip = new Rectangle(0, split, actualBounds.Width, insetPx);
            }
            grip = dragStrip;
        }

        GraphicsPath prevRail = railPath;
        GraphicsPath prevGrip = gripPath;
        railPath = screenRail;
        gripPath = screenGrip;
        if (prevRail != null) prevRail.Dispose();
        if (prevGrip != null) prevGrip.Dispose();

        lastArrangeArea = area;
        lastArrangeS = s;
        lastArrangeCards = cards;
        lastArrangeEdge = edge;
        lastArrangeOpen = clampedOpen;
        lastArrangeMusic = hasMusic;
        lastArrangePulse = pulsePx;
        lastRailRect = actualBounds;
        lastThickness = thickness;
        lastArmT = armT;
        lastCornerIndex = cornerIndex;
        if (!morphing && isStraight) {
            lastStraightEdge = straightEdge;
            lastStraightU = straightU;
            compactMusicRect = (HasMusic && pulsePx > 0f)
                ? ComputeCompactMusicClientRect(straightEdge, straightU, baseThickness, actualBounds)
                : clientBounds;
        } else {
            lastStraightEdge = -1;
            lastStraightU = double.NaN;
            int morphStraightEdge;
            double morphStraightU;
            if (morphing && clampedOpen < 0.18f &&
                TryGetStraightCollapsedEdge(s, RailThickness, out morphStraightEdge, out morphStraightU)) {
                compactMusicRect = ComputeCompactMusicClientRect(morphStraightEdge, morphStraightU, RailThickness, actualBounds);
            } else {
                compactMusicRect = Rectangle.Empty;
            }
        }

        if (IsHandleCreated)
            PresentFrame();
        SyncMusicTimer();
    }

    void MoveTo(Point pt)
    {
        if (!area.Contains(pt))
            area = Screen.FromPoint(pt).WorkingArea;
        UpdatePerimeterFromPoint(pt);
        Arrange();
    }

    void PaintRail(Graphics g)
    {
        if (railPath == null) return;
        int cards = CardCount;
        double open = Math.Max(0.0, Math.Min(1.0, openness));
        if (cards > 0 && open >= 0.18) return;

        if (HasMusic && !compactMusicRect.IsEmpty) {
            if (music != null) {
                GraphicsState musicState = g.Save();
                try {
                    DrawCompactMusic(g, compactMusicRect, Vertical);
                } finally {
                    g.Restore(musicState);
                }
            }
            if (open > 0.001) {
                int fadeAlpha = Math.Max(0, Math.Min(255, (int)Math.Round(255.0 * (open / 0.18))));
                if (fadeAlpha > 0) {
                    using (var shade = new SolidBrush(Color.FromArgb(fadeAlpha, Color.Black)))
                        g.FillRectangle(shade, compactMusicRect);
                }
            }
            return;
        }

        if (gripPath == null) return;
        int alpha;
        if (cards > 0) {
            alpha = (int)Math.Round(145.0 * (1.0 - open / 0.18));
            if (alpha <= 0) return;
        } else {
            alpha = dropping ? 255 : 145;
        }

        if (gripPen == null) {
            gripPen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 3f);
            gripPen.StartCap = LineCap.Round;
            gripPen.EndCap = LineCap.Round;
            gripPen.LineJoin = LineJoin.Round;
        } else {
            Color c = Color.FromArgb(alpha, 255, 255, 255);
            if (gripPen.Color != c) gripPen.Color = c;
        }

        g.DrawPath(gripPen, gripPath);
    }

    internal bool ContainsShelfPoint(Point client)
    {
        return railPath != null && railPath.IsVisible(client.X + 0.5f, client.Y + 0.5f);
    }

    bool RailHit(Point p)
    {
        if (!dragStrip.Contains(p)) return false;
        if (CardCount > 0 && openness >= 0.999) return true;
        return ContainsShelfPoint(p);
    }
}
