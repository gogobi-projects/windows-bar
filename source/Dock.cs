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

    Rectangle ComputePanelScreenRect(float railThick, int cards, float open)
    {
        if (cards <= 0 || open <= 0.001f) return Rectangle.Empty;
        bool vertical = edge == Edge.Left || edge == Edge.Right;
        int fullW = vertical ? 140 : 16 + 124 * cards;
        int fullH = vertical ? 16 + 134 * cards : 150;

        int curW, curH;
        if (vertical) {
            int startH = Math.Min(112, fullH);
            curW = (int)Math.Round(fullW * open);
            curH = startH + (int)Math.Round((fullH - startH) * open);
        } else {
            int startW = Math.Min(112, fullW);
            curW = startW + (int)Math.Round((fullW - startW) * open);
            curH = (int)Math.Round(fullH * open);
        }
        if (curW <= 0 || curH <= 0) return Rectangle.Empty;

        int inset = (int)Math.Round(railThick);
        int x, y;
        if (!vertical) {
            int cx = area.Left + (int)Math.Round(fraction * area.Width);
            x = Math.Max(area.Left, Math.Min(area.Right - curW, cx - curW / 2));
            if (edge == Edge.Top) y = Math.Min(area.Bottom - curH, area.Top + inset);
            else y = Math.Max(area.Top, area.Bottom - inset - curH);
        } else {
            int cy = area.Top + (int)Math.Round(fraction * area.Height);
            y = Math.Max(area.Top, Math.Min(area.Bottom - curH, cy - curH / 2));
            if (edge == Edge.Left) x = Math.Min(area.Right - curW, area.Left + inset);
            else x = Math.Max(area.Left, area.Right - inset - curW);
        }
        return new Rectangle(x, y, curW, curH);
    }

    static GraphicsPath BuildRoundedPanel(Rectangle r, int diameter)
    {
        var p = new GraphicsPath();
        int d = Math.Min(diameter, Math.Min(r.Width, r.Height));
        if (d <= 1) {
            p.AddRectangle(r);
            return p;
        }
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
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
        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        int cards = Math.Max(0, Math.Min(3, CardCount));
        float clampedOpen = (float)Math.Max(0.0, Math.Min(1.0, openness));
        float thickness = cards == 0
            ? RailThickness + (EmptyRailThickness - RailThickness) * clampedOpen
            : RailThickness;

        GraphicsPath screenRail = BuildRailScreenPath(s, RailLength, thickness);
        GraphicsPath screenGrip = BuildGripScreenPath(s, GripHalfLength, thickness * 0.5f);
        Rectangle railScreenBounds = Rectangle.Intersect(EnclosingRect(screenRail.GetBounds()), area);
        if (railScreenBounds.IsEmpty) railScreenBounds = EnclosingRect(screenRail.GetBounds());

        Rectangle panelScreenRect = cards > 0
            ? ComputePanelScreenRect(RailThickness, cards, clampedOpen)
            : Rectangle.Empty;

        Rectangle totalBounds = panelScreenRect.IsEmpty
            ? railScreenBounds
            : Rectangle.Union(railScreenBounds, panelScreenRect);

        Bounds = totalBounds;
        if (Bounds.Width > totalBounds.Width || Bounds.Height > totalBounds.Height) {
            int fx = Math.Max(area.Left, Math.Min(area.Right - Bounds.Width, totalBounds.X));
            int fy = Math.Max(area.Top, Math.Min(area.Bottom - Bounds.Height, totalBounds.Y));
            Bounds = new Rectangle(fx, fy, Bounds.Width, Bounds.Height);
        }

        Rectangle actualBounds = Bounds;
        using (var translate = new Matrix()) {
            translate.Translate(-actualBounds.X, -actualBounds.Y);
            screenRail.Transform(translate);
            screenGrip.Transform(translate);
        }

        Rectangle clientBounds = new Rectangle(0, 0, actualBounds.Width, actualBounds.Height);
        Rectangle clientGrip = Rectangle.Intersect(EnclosingRect(screenGrip.GetBounds()), clientBounds);
        Rectangle clientRailBounds = Rectangle.Intersect(EnclosingRect(screenRail.GetBounds()), clientBounds);
        grip = clientRailBounds.IsEmpty ? clientGrip : clientRailBounds;

        body = panelScreenRect.IsEmpty
            ? Rectangle.Empty
            : new Rectangle(panelScreenRect.X - actualBounds.X, panelScreenRect.Y - actualBounds.Y, panelScreenRect.Width, panelScreenRect.Height);

        var nextRegion = new Region(screenRail);
        if (!body.IsEmpty && body.Width >= 2 && body.Height >= 2) {
            using (var panelShape = BuildRoundedPanel(body, PanelCornerDiameter)) {
                nextRegion.Union(panelShape);
            }
            // Bridge the narrow cusp where a rounded panel meets the rail interior
            Rectangle bridge = Rectangle.Empty;
            if (edge == Edge.Top || edge == Edge.Bottom) {
                int bl = Math.Max(grip.Left + 16, body.Left);
                int br = Math.Min(grip.Right - 16, body.Right);
                if (br > bl) {
                    int bt = edge == Edge.Top ? Math.Max(0, body.Top - 1) : Math.Max(0, body.Bottom - Math.Min(18, body.Height));
                    int bb = edge == Edge.Top ? Math.Min(actualBounds.Height, body.Top + Math.Min(18, body.Height)) : Math.Min(actualBounds.Height, body.Bottom + 1);
                    if (bb > bt) bridge = Rectangle.FromLTRB(bl, bt, br, bb);
                }
            } else {
                int bt = Math.Max(grip.Top + 16, body.Top);
                int bb = Math.Min(grip.Bottom - 16, body.Bottom);
                if (bb > bt) {
                    int bl = edge == Edge.Left ? Math.Max(0, body.Left - 1) : Math.Max(0, body.Right - Math.Min(18, body.Width));
                    int br = edge == Edge.Left ? Math.Min(actualBounds.Width, body.Left + Math.Min(18, body.Width)) : Math.Min(actualBounds.Width, body.Right + 1);
                    if (br > bl) bridge = Rectangle.FromLTRB(bl, bt, br, bb);
                }
            }
            if (!bridge.IsEmpty) nextRegion.Union(bridge);
        }

        Region prevRegion = Region;
        Region = nextRegion;
        if (prevRegion != null) prevRegion.Dispose();

        GraphicsPath prevRail = railPath;
        GraphicsPath prevGrip = gripPath;
        railPath = screenRail;
        gripPath = screenGrip;
        if (prevRail != null) prevRail.Dispose();
        if (prevGrip != null) prevGrip.Dispose();

        Invalidate();
    }

    void MoveTo(Point pt)
    {
        animation.Stop();
        expanded = false;
        openness = 0;
        area = Screen.FromPoint(pt).WorkingArea;
        UpdatePerimeterFromPoint(pt);
        Arrange();
    }

    void PaintRail(Graphics g)
    {
        if (railPath == null) return;
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var black = new SolidBrush(Color.Black)) {
            g.FillPath(black, railPath);
        }
        if (gripPath != null) {
            Color gripColor = dropping ? Color.White : Color.FromArgb(145, 255, 255, 255);
            using (var pen = new Pen(gripColor, 3f)) {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawPath(pen, gripPath);
            }
        }
        g.Restore(state);
    }

    bool RailHit(Point p)
    {
        return railPath != null && railPath.IsVisible(p.X + 0.5f, p.Y + 0.5f);
    }
}
