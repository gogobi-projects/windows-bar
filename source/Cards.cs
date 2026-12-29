using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;

sealed partial class Shelf
{
    int CardCount
    {
        get { return files == null ? 0 : Math.Min(3, files.Length); }
    }

    Rectangle CardRect(int slot)
    {
        int count = CardCount;
        if (slot < 0 || slot >= count) return Rectangle.Empty;
        int fullW = Vertical ? 140 : 16 + 124 * count;
        int fullH = Vertical ? 16 + 134 * count : 150;
        int ox = body.Left + (body.Width - fullW) / 2;
        int oy = body.Top + (body.Height - fullH) / 2;
        int x = ox + 8 + (Vertical ? 0 : slot * 124);
        int y = oy + 8 + (Vertical ? slot * 134 : 0);
        return new Rectangle(x, y, 124, 134);
    }

    int Hit(Point p)
    {
        if (!expanded || animation.Enabled || files == null || files.Length == 0 || !body.Contains(p))
            return -1;
        int count = CardCount;
        for (int slot = 0; slot < count; slot++)
        {
            int index = first + slot;
            if (index >= files.Length) break;
            if (CardRect(slot).Contains(p)) return index;
        }
        return -1;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Black);
        PaintRail(g);

        int count = CardCount;
        if (count == 0 || body.Width <= 2 || body.Height <= 2) return;

        double t = (openness - 0.18) / 0.82;
        if (t <= 0) return;
        if (t > 1) t = 1;
        double ease = t * t * (3.0 - 2.0 * t);
        float scale = 0.85f + 0.15f * (float)ease;

        GraphicsState state = g.Save();
        g.SetClip(body);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        if (scale < 0.999f)
        {
            float cx = body.Left + body.Width * 0.5f;
            float cy = body.Top + body.Height * 0.5f;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(scale, scale);
            g.TranslateTransform(-cx, -cy);
        }

        using (var nameFont = new Font("Segoe UI", 8.5f, FontStyle.Regular))
        using (var nameFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        })
        {
            for (int slot = 0; slot < count; slot++)
            {
                int index = first + slot;
                if (index < 0 || index >= files.Length) break;
                Rectangle rect = CardRect(slot);
                DrawCard(g, rect, files[index], index == hover, index == selected, nameFont, nameFormat);
            }
        }

        g.Restore(state);

        if (ease < 0.999)
        {
            int alpha = (int)Math.Round(255.0 * (1.0 - ease));
            if (alpha > 0)
            {
                if (alpha > 255) alpha = 255;
                using (var shade = new SolidBrush(Color.FromArgb(alpha, Color.Black)))
                    g.FillRectangle(shade, body);
            }
        }
    }

    static void DrawCard(Graphics g, Rectangle rect, FileSystemInfo item, bool isHover, bool isSelected, Font nameFont, StringFormat nameFormat)
    {
        if (isHover || isSelected)
        {
            RectangleF cardFrame = new RectangleF(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height - 6);
            using (var cardPath = MakeRoundedRect(cardFrame, 16f))
            using (var fill = new SolidBrush(isSelected ? Color.FromArgb(26, 26, 30) : Color.FromArgb(16, 16, 18)))
            using (var border = new Pen(isSelected ? Color.FromArgb(115, 115, 124) : Color.FromArgb(46, 46, 52), 1f))
            {
                g.FillPath(fill, cardPath);
                g.DrawPath(border, cardPath);
            }
        }

        float lift = isHover && !isSelected ? -1f : 0f;
        if (item is DirectoryInfo)
            DrawFolderIcon(g, rect.X + 23f, rect.Y + 15f + lift, 78f, 62f, isHover, isSelected);
        else
            DrawFileIcon(g, rect.X + 34f, rect.Y + 12f + lift, 56f, 68f, item.Extension, isHover, isSelected, nameFormat);

        DrawFilenamePill(g, new RectangleF(rect.X + 8f, rect.Y + 94f, rect.Width - 16f, 28f), item.Name, isHover, isSelected, nameFont, nameFormat);
    }

    static void DrawFolderIcon(Graphics g, float x, float y, float w, float h, bool isHover, bool isSelected)
    {
        int boost = isSelected ? 10 : isHover ? 6 : 0;

        using (var backPath = MakeFolderBackPath(x, y, w, h))
        using (var backBrush = new LinearGradientBrush(
            new RectangleF(x, y, w, h),
            Color.FromArgb(148 + boost, 148 + boost, 155 + boost),
            Color.FromArgb(98 + boost, 98 + boost, 104 + boost),
            LinearGradientMode.Vertical))
        using (var backRim = new Pen(Color.FromArgb(196 + boost, 196 + boost, 204 + boost), 1f))
        {
            g.FillPath(backBrush, backPath);
            g.DrawPath(backRim, backPath);
        }

        RectangleF paperBack = new RectangleF(x + 8.5f, y + 11f, w - 17f, 18f);
        using (var paperBackPath = MakeRoundedRect(paperBack, 3.5f))
        using (var paperBackBrush = new LinearGradientBrush(
            paperBack,
            Color.FromArgb(218, 218, 224),
            Color.FromArgb(190, 190, 198),
            LinearGradientMode.Vertical))
        {
            g.FillPath(paperBackBrush, paperBackPath);
        }

        RectangleF paperFront = new RectangleF(x + 5.5f, y + 14f, w - 11f, 20f);
        using (var paperPath = MakeRoundedRect(paperFront, 4f))
        using (var paperBrush = new LinearGradientBrush(
            paperFront,
            Color.FromArgb(254, 254, 255),
            Color.FromArgb(230, 230, 236),
            LinearGradientMode.Vertical))
        using (var paperBorder = new Pen(Color.FromArgb(155, 155, 164), 0.9f))
        {
            g.FillPath(paperBrush, paperPath);
            g.DrawPath(paperBorder, paperPath);
        }

        using (var paperTop = new Pen(Color.White, 1f))
            g.DrawLine(paperTop, paperFront.X + 4f, paperFront.Y + 0.8f, paperFront.Right - 4f, paperFront.Y + 0.8f);

        RectangleF contactShadow = new RectangleF(x + 2f, y + 17.5f, w - 4f, 4f);
        using (var shadowBrush = new LinearGradientBrush(
            contactShadow,
            Color.FromArgb(0, 0, 0, 0),
            Color.FromArgb(72, 0, 0, 0),
            LinearGradientMode.Vertical))
        {
            g.FillRectangle(shadowBrush, contactShadow);
        }

        RectangleF flapRect = new RectangleF(x, y + 20f, w, h - 20f);
        using (var flapPath = MakeRoundedRect(flapRect, 8f))
        {
            using (var flapBrush = new LinearGradientBrush(
                flapRect,
                Color.FromArgb(Math.Min(255, 245 + boost), Math.Min(255, 245 + boost), Math.Min(255, 249 + boost)),
                Color.FromArgb(174 + boost, 174 + boost, 182 + boost),
                LinearGradientMode.Vertical))
            {
                g.FillPath(flapBrush, flapPath);
            }

            RectangleF sheenRect = new RectangleF(flapRect.X, flapRect.Y, flapRect.Width, flapRect.Height * 0.52f);
            using (var sheenBrush = new LinearGradientBrush(
                sheenRect,
                Color.FromArgb(52, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Vertical))
            {
                GraphicsState flapClip = g.Save();
                g.SetClip(flapPath);
                g.FillRectangle(sheenBrush, sheenRect);
                g.Restore(flapClip);
            }

            using (var grooveDark = new Pen(Color.FromArgb(24, 0, 0, 0), 1f))
            using (var grooveLight = new Pen(Color.FromArgb(56, 255, 255, 255), 1f))
            {
                g.DrawLine(grooveDark, flapRect.X + 8f, flapRect.Y + 5.5f, flapRect.Right - 8f, flapRect.Y + 5.5f);
                g.DrawLine(grooveLight, flapRect.X + 8f, flapRect.Y + 6.5f, flapRect.Right - 8f, flapRect.Y + 6.5f);
            }

            RectangleF innerBevel = new RectangleF(flapRect.X + 1f, flapRect.Y + 1f, flapRect.Width - 2f, flapRect.Height - 2f);
            using (var bevelPath = MakeRoundedRect(innerBevel, 7f))
            using (var bevelBrush = new LinearGradientBrush(
                innerBevel,
                Color.FromArgb(185, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Vertical))
            using (var bevelPen = new Pen(bevelBrush, 1f))
            {
                g.DrawPath(bevelPen, bevelPath);
            }

            using (var rimBrush = new LinearGradientBrush(
                flapRect,
                Color.FromArgb(230, 255, 255, 255),
                Color.FromArgb(110, 110, 118),
                LinearGradientMode.Vertical))
            using (var rimPen = new Pen(rimBrush, 1f))
            {
                g.DrawPath(rimPen, flapPath);
            }
        }
    }

    static void DrawFileIcon(Graphics g, float x, float y, float w, float h, string extension, bool isHover, bool isSelected, StringFormat format)
    {
        float fold = 16f;
        int boost = isSelected ? 10 : isHover ? 6 : 0;
        RectangleF pageBounds = new RectangleF(x, y, w, h);

        using (var pagePath = MakeFoldedPagePath(x, y, w, h, fold, 7f))
        {
            using (var pageBrush = new LinearGradientBrush(
                pageBounds,
                Color.FromArgb(Math.Min(255, 245 + boost), Math.Min(255, 245 + boost), Math.Min(255, 249 + boost)),
                Color.FromArgb(182 + boost, 182 + boost, 190 + boost),
                LinearGradientMode.Vertical))
            {
                g.FillPath(pageBrush, pagePath);
            }

            RectangleF innerBounds = new RectangleF(x + 1f, y + 1f, w - 2f, h - 2f);
            using (var innerPath = MakeFoldedPagePath(innerBounds.X, innerBounds.Y, innerBounds.Width, innerBounds.Height, fold - 1f, 6f))
            using (var innerPen = new Pen(Color.FromArgb(135, 255, 255, 255), 1f))
            {
                g.DrawPath(innerPen, innerPath);
            }

            using (var rimBrush = new LinearGradientBrush(
                pageBounds,
                Color.FromArgb(225, 255, 255, 255),
                Color.FromArgb(108, 108, 116),
                LinearGradientMode.Vertical))
            using (var rimPen = new Pen(rimBrush, 1f))
            {
                g.DrawPath(rimPen, pagePath);
            }
        }

        using (var foldShadow = new GraphicsPath())
        {
            foldShadow.AddLine(x + w - fold - 1.5f, y + 1.5f, x + w - fold - 1.5f, y + fold + 2.5f);
            foldShadow.AddLine(x + w - fold - 1.5f, y + fold + 2.5f, x + w - 1f, y + fold + 2.5f);
            foldShadow.CloseFigure();
            using (var shadowBrush = new SolidBrush(Color.FromArgb(46, 0, 0, 0)))
                g.FillPath(shadowBrush, foldShadow);
        }

        using (var flapPath = new GraphicsPath())
        {
            float fx = x + w - fold;
            flapPath.AddLine(fx, y, fx, y + fold - 3.5f);
            flapPath.AddBezier(fx, y + fold - 3.5f, fx, y + fold, fx, y + fold, fx + 3.5f, y + fold);
            flapPath.AddLine(fx + 3.5f, y + fold, x + w, y + fold);
            flapPath.CloseFigure();

            using (var flapBrush = new LinearGradientBrush(
                new PointF(fx, y + fold),
                new PointF(x + w, y),
                Color.FromArgb(254, 254, 255),
                Color.FromArgb(196, 196, 204)))
            using (var flapPen = new Pen(Color.FromArgb(132, 132, 140), 0.9f))
            {
                g.FillPath(flapBrush, flapPath);
                g.DrawPath(flapPen, flapPath);
            }
        }

        using (var linePen = new Pen(Color.FromArgb(148, 148, 156), 2f))
        {
            linePen.StartCap = linePen.EndCap = LineCap.Round;
            g.DrawLine(linePen, x + 9f, y + 18f, x + 29f, y + 18f);
            g.DrawLine(linePen, x + 9f, y + 24.5f, x + 37f, y + 24.5f);
            g.DrawLine(linePen, x + 9f, y + 31f, x + 24f, y + 31f);
        }

        string ext = (extension ?? string.Empty).TrimStart('.').ToUpperInvariant();
        if (ext.Length == 0) ext = "FILE";
        if (ext.Length > 5) ext = ext.Substring(0, 5);

        RectangleF badgeRect = new RectangleF(x + 6f, y + 40f, w - 12f, 19f);
        using (var badgePath = MakeRoundedRect(badgeRect, 5f))
        using (var badgeFill = new LinearGradientBrush(
            badgeRect,
            Color.FromArgb(44, 44, 48),
            Color.FromArgb(20, 20, 23),
            LinearGradientMode.Vertical))
        using (var badgeBorder = new Pen(Color.FromArgb(105, 105, 114), 1f))
        using (var extFont = new Font("Segoe UI", ext.Length >= 5 ? 7f : 8f, FontStyle.Bold))
        using (var textBrush = new SolidBrush(Color.White))
        {
            g.FillPath(badgeFill, badgePath);
            g.DrawPath(badgeBorder, badgePath);
            g.DrawString(ext, extFont, textBrush, badgeRect, format);
        }
    }

    static void DrawFilenamePill(Graphics g, RectangleF pillRect, string text, bool isHover, bool isSelected, Font nameFont, StringFormat nameFormat)
    {
        Color fillTop = isSelected ? Color.FromArgb(62, 62, 68) : isHover ? Color.FromArgb(50, 50, 54) : Color.FromArgb(38, 38, 42);
        Color fillBot = isSelected ? Color.FromArgb(34, 34, 38) : isHover ? Color.FromArgb(26, 26, 29) : Color.FromArgb(19, 19, 22);
        Color borderTop = isSelected ? Color.FromArgb(190, 190, 198) : isHover ? Color.FromArgb(132, 132, 140) : Color.FromArgb(102, 102, 110);
        Color borderBot = isSelected ? Color.FromArgb(84, 84, 92) : isHover ? Color.FromArgb(52, 52, 58) : Color.FromArgb(34, 34, 38);
        int highlightAlpha = isSelected ? 82 : isHover ? 58 : 42;

        using (var pillPath = MakeRoundedRect(pillRect, 9f))
        {
            using (var pillBrush = new LinearGradientBrush(pillRect, fillTop, fillBot, LinearGradientMode.Vertical))
                g.FillPath(pillBrush, pillPath);

            RectangleF bevelRect = new RectangleF(pillRect.X + 1f, pillRect.Y + 1f, pillRect.Width - 2f, pillRect.Height - 2f);
            using (var bevelPath = MakeRoundedRect(bevelRect, 8f))
            using (var bevelBrush = new LinearGradientBrush(
                bevelRect,
                Color.FromArgb(highlightAlpha, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Vertical))
            using (var bevelPen = new Pen(bevelBrush, 1f))
            {
                g.DrawPath(bevelPen, bevelPath);
            }

            using (var borderBrush = new LinearGradientBrush(pillRect, borderTop, borderBot, LinearGradientMode.Vertical))
            using (var borderPen = new Pen(borderBrush, 1f))
            {
                g.DrawPath(borderPen, pillPath);
            }
        }

        RectangleF textRect = new RectangleF(pillRect.X + 6f, pillRect.Y + 0.5f, pillRect.Width - 12f, pillRect.Height - 1f);
        Color textColor = isSelected ? Color.White : isHover ? Color.FromArgb(245, 245, 248) : Color.FromArgb(232, 232, 236);
        using (var textBrush = new SolidBrush(textColor))
            g.DrawString(text ?? string.Empty, nameFont, textBrush, textRect, nameFormat);
    }

    static GraphicsPath MakeRoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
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

    static GraphicsPath MakeFolderBackPath(float x, float y, float w, float h)
    {
        var path = new GraphicsPath();
        float rTop = 7f * 2f;
        float rBot = 8f * 2f;
        path.AddArc(x, y, rTop, rTop, 180f, 90f);
        path.AddLine(x + 7f, y, x + 27f, y);
        path.AddBezier(x + 27f, y, x + 31f, y, x + 33f, y + 8f, x + 37f, y + 8f);
        path.AddLine(x + 37f, y + 8f, x + w - 7f, y + 8f);
        path.AddArc(x + w - rTop, y + 8f, rTop, rTop, 270f, 90f);
        path.AddArc(x + w - rBot, y + h - rBot, rBot, rBot, 0f, 90f);
        path.AddArc(x, y + h - rBot, rBot, rBot, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    static GraphicsPath MakeFoldedPagePath(float x, float y, float w, float h, float fold, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2f;
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddLine(x + radius, y, x + w - fold, y);
        path.AddLine(x + w - fold, y, x + w, y + fold);
        path.AddLine(x + w, y + fold, x + w, y + h - radius);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
