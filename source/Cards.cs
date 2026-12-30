using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;

sealed partial class Shelf
{
    const int MaxCachedIcons = 24;
    const string FolderIconKey = "<DIR>";

    const int FolderBitmapWidth = 64;
    const int FolderBitmapHeight = 52;
    const float FolderArtWidth = 62f;
    const float FolderArtHeight = 50f;

    const int FileBitmapWidth = 48;
    const int FileBitmapHeight = 56;
    const float FileArtWidth = 45f;
    const float FileArtHeight = 54f;

    enum DocGlyphKind
    {
        Lines,
        Code,
        Image,
        Sheet,
        Slide,
        Audio,
        Video,
        Archive,
        Shortcut,
        App
    }

    struct DocStyle
    {
        public Color AccentTop;
        public Color AccentBottom;
        public Color Tint;
        public DocGlyphKind Glyph;

        public DocStyle(Color accentTop, Color accentBottom, Color tint, DocGlyphKind glyph)
        {
            AccentTop = accentTop;
            AccentBottom = accentBottom;
            Tint = tint;
            Glyph = glyph;
        }
    }

    sealed class IconCacheEntry
    {
        public string Key;
        public Bitmap Image;
    }

    readonly Dictionary<string, LinkedListNode<IconCacheEntry>> iconLookup =
        new Dictionary<string, LinkedListNode<IconCacheEntry>>(StringComparer.Ordinal);
    readonly LinkedList<IconCacheEntry> iconOrder = new LinkedList<IconCacheEntry>();

    Font cardNameFont;
    StringFormat cardNameFormat;
    SolidBrush hoverFrameBrush;
    Pen hoverFramePen;
    SolidBrush selectedFrameBrush;
    Pen selectedFramePen;
    SolidBrush pillTextNormalBrush;
    SolidBrush pillTextHoverBrush;
    SolidBrush pillTextSelectedBrush;
    SolidBrush pillBgNormalBrush;
    SolidBrush pillBgHoverBrush;
    SolidBrush pillBgSelectedBrush;
    ImageAttributes mutedIconAttributes;

    int CardCount
    {
        get { return files == null ? 0 : Math.Min(3, files.Length); }
    }

    Rectangle FixedExpandedBodyRect()
    {
        int count = CardCount;
        if (count <= 0) return Rectangle.Empty;

        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        RectangleF railBounds;
        int cornerIndex;
        ComputeCollapsedRailInfo(s, RailThickness, out railBounds, out cornerIndex);
        RectangleF expanded = ComputeExpandedRect(railBounds, count);
        if (expanded.IsEmpty) return Rectangle.Empty;

        int expX = (int)Math.Round(expanded.X);
        int expY = (int)Math.Round(expanded.Y);
        int expW = (int)Math.Round(expanded.Width);
        int expH = (int)Math.Round(expanded.Height);
        int insetPx = Math.Min((int)Math.Round(RailThickness), Vertical ? expW : expH);

        int originX = lastRailRect.IsEmpty ? expX : lastRailRect.X;
        int originY = lastRailRect.IsEmpty ? expY : lastRailRect.Y;

        int bodyX = expX - originX;
        int bodyY = expY - originY;
        int bodyW = expW;
        int bodyH = expH;

        if (edge == Edge.Right)
            bodyW = Math.Max(0, expW - insetPx);
        else if (edge == Edge.Left)
        {
            bodyX += insetPx;
            bodyW = Math.Max(0, expW - insetPx);
        }
        else if (edge == Edge.Top)
        {
            bodyY += insetPx;
            bodyH = Math.Max(0, expH - insetPx);
        }
        else
            bodyH = Math.Max(0, expH - insetPx);

        return new Rectangle(bodyX, bodyY, bodyW, bodyH);
    }

    Rectangle CardRect(int slot)
    {
        int count = CardCount;
        if (slot < 0 || slot >= count) return Rectangle.Empty;
        Rectangle anchorBody = FixedExpandedBodyRect();
        if (anchorBody.IsEmpty) anchorBody = body;
        int fullW = Vertical ? 140 : 16 + 124 * count;
        int fullH = Vertical ? 16 + 134 * count : 150;
        int ox = anchorBody.Left + (anchorBody.Width - fullW) / 2;
        int oy = anchorBody.Top + (anchorBody.Height - fullH) / 2;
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DisposeCardResources();
        base.Dispose(disposing);
    }

    void DisposeCardResources()
    {
        for (LinkedListNode<IconCacheEntry> node = iconOrder.First; node != null; node = node.Next)
        {
            if (node.Value != null && node.Value.Image != null)
                node.Value.Image.Dispose();
        }
        iconOrder.Clear();
        iconLookup.Clear();

        if (cardNameFont != null) { cardNameFont.Dispose(); cardNameFont = null; }
        if (cardNameFormat != null) { cardNameFormat.Dispose(); cardNameFormat = null; }
        if (hoverFrameBrush != null) { hoverFrameBrush.Dispose(); hoverFrameBrush = null; }
        if (hoverFramePen != null) { hoverFramePen.Dispose(); hoverFramePen = null; }
        if (selectedFrameBrush != null) { selectedFrameBrush.Dispose(); selectedFrameBrush = null; }
        if (selectedFramePen != null) { selectedFramePen.Dispose(); selectedFramePen = null; }
        if (pillTextNormalBrush != null) { pillTextNormalBrush.Dispose(); pillTextNormalBrush = null; }
        if (pillTextHoverBrush != null) { pillTextHoverBrush.Dispose(); pillTextHoverBrush = null; }
        if (pillTextSelectedBrush != null) { pillTextSelectedBrush.Dispose(); pillTextSelectedBrush = null; }
        if (pillBgNormalBrush != null) { pillBgNormalBrush.Dispose(); pillBgNormalBrush = null; }
        if (pillBgHoverBrush != null) { pillBgHoverBrush.Dispose(); pillBgHoverBrush = null; }
        if (pillBgSelectedBrush != null) { pillBgSelectedBrush.Dispose(); pillBgSelectedBrush = null; }
        if (mutedIconAttributes != null) { mutedIconAttributes.Dispose(); mutedIconAttributes = null; }
    }

    void EnsurePaintResources()
    {
        if (cardNameFont == null)
            cardNameFont = new Font("Segoe UI Semibold", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        if (cardNameFormat == null)
        {
            cardNameFormat = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
        }
        if (hoverFrameBrush == null) hoverFrameBrush = new SolidBrush(Color.FromArgb(16, 16, 16));
        if (hoverFramePen == null) hoverFramePen = new Pen(Color.FromArgb(48, 48, 48), 1f);
        if (selectedFrameBrush == null) selectedFrameBrush = new SolidBrush(Color.FromArgb(26, 26, 26));
        if (selectedFramePen == null) selectedFramePen = new Pen(Color.FromArgb(118, 118, 118), 1f);
        if (pillTextNormalBrush == null) pillTextNormalBrush = new SolidBrush(Color.FromArgb(236, 236, 236));
        if (pillTextHoverBrush == null) pillTextHoverBrush = new SolidBrush(Color.FromArgb(246, 246, 246));
        if (pillTextSelectedBrush == null) pillTextSelectedBrush = new SolidBrush(Color.White);
        if (pillBgNormalBrush == null) pillBgNormalBrush = new SolidBrush(Color.FromArgb(28, 28, 30));
        if (pillBgHoverBrush == null) pillBgHoverBrush = new SolidBrush(Color.FromArgb(36, 36, 39));
        if (pillBgSelectedBrush == null) pillBgSelectedBrush = new SolidBrush(Color.FromArgb(46, 46, 50));
        if (mutedIconAttributes == null)
        {
            const float lumaR = 0.299f;
            const float lumaG = 0.587f;
            const float lumaB = 0.114f;
            const float mutedAlpha = 0.45f;
            var mutedMatrix = new ColorMatrix(new float[][]
            {
                new float[] { lumaR, lumaR, lumaR, 0f, 0f },
                new float[] { lumaG, lumaG, lumaG, 0f, 0f },
                new float[] { lumaB, lumaB, lumaB, 0f, 0f },
                new float[] { 0f,    0f,    0f,    mutedAlpha, 0f },
                new float[] { 0f,    0f,    0f,    0f, 1f }
            });
            mutedIconAttributes = new ImageAttributes();
            mutedIconAttributes.SetColorMatrix(mutedMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
        }
    }

    void DrawShelf(Graphics g)
    {
        if (g == null) return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF clipBounds = g.VisibleClipBounds;
        if (!clipBounds.IsEmpty)
            g.FillRectangle(Brushes.Black, clipBounds);
        PaintRail(g);

        int count = CardCount;
        if (count == 0 || body.Width <= 2 || body.Height <= 2) return;

        double t = (openness - 0.18) / 0.82;
        if (t <= 0) return;
        if (t > 1) t = 1;
        double ease = t * t * (3.0 - 2.0 * t);

        EnsurePaintResources();

        GraphicsState state = g.Save();
        g.IntersectClip(body);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        for (int slot = 0; slot < count; slot++)
        {
            int index = first + slot;
            if (index < 0 || index >= files.Length) break;
            Rectangle rect = CardRect(slot);
            DrawCard(g, rect, files[index], index == hover, index == selected);
        }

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

        g.Restore(state);
    }

    void DrawCard(Graphics g, Rectangle rect, FileSystemInfo item, bool isHover, bool isSelected)
    {
        if (isHover || isSelected)
        {
            RectangleF cardFrame = new RectangleF(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height - 6);
            using (var cardPath = MakeRoundedRect(cardFrame, 16f))
            {
                g.FillPath(isSelected ? selectedFrameBrush : hoverFrameBrush, cardPath);
                g.DrawPath(isSelected ? selectedFramePen : hoverFramePen, cardPath);
            }
        }

        if (item != null)
        {
            Bitmap icon = GetCachedIcon(item);
            if (icon != null)
            {
                if (Math.Abs(icon.HorizontalResolution - g.DpiX) > 0.1f ||
                    Math.Abs(icon.VerticalResolution - g.DpiY) > 0.1f)
                {
                    icon.SetResolution(g.DpiX, g.DpiY);
                }
                int ix = rect.X + (rect.Width - icon.Width) / 2;
                int iy = item is DirectoryInfo ? rect.Y + 26 : rect.Y + 23;
                if (IsTransferring(item))
                {
                    if (mutedIconAttributes == null)
                        EnsurePaintResources();
                    g.DrawImage(
                        icon,
                        new Rectangle(ix, iy, icon.Width, icon.Height),
                        0,
                        0,
                        icon.Width,
                        icon.Height,
                        GraphicsUnit.Pixel,
                        mutedIconAttributes);
                }
                else
                {
                    g.DrawImageUnscaled(icon, ix, iy);
                }
            }
        }

        DrawFilenamePill(
            g,
            rect,
            item != null ? item.Name : string.Empty,
            isHover,
            isSelected);
    }

    void DrawFilenamePill(Graphics g, Rectangle cardRect, string text, bool isHover, bool isSelected)
    {
        string label = text ?? string.Empty;
        const float horizPad = 8f;
        const float pillH = 22f;
        const float pillRadius = 7f;
        float maxPillW = cardRect.Width - 14f;
        float minPillW = 28f;

        float measuredW = label.Length > 0
            ? g.MeasureString(label, cardNameFont, 10000, cardNameFormat).Width
            : 0f;
        float pillW = Math.Min(maxPillW, Math.Max(minPillW, (float)Math.Ceiling(measuredW) + horizPad * 2f));
        float pillX = (float)Math.Floor(cardRect.X + (cardRect.Width - pillW) * 0.5f);
        float pillY = cardRect.Y + 88f;

        RectangleF pillRect = new RectangleF(pillX, pillY, pillW, pillH);
        Brush bgBrush = isSelected ? pillBgSelectedBrush : isHover ? pillBgHoverBrush : pillBgNormalBrush;
        using (var pillPath = MakeRoundedRect(pillRect, pillRadius))
            g.FillPath(bgBrush, pillPath);

        if (label.Length > 0)
        {
            float textPad = Math.Min(horizPad - 2f, 6f);
            RectangleF textRect = new RectangleF(
                pillRect.X + textPad,
                pillRect.Y,
                Math.Max(1f, pillRect.Width - textPad * 2f),
                pillRect.Height);
            Brush textBrush = isSelected ? pillTextSelectedBrush : isHover ? pillTextHoverBrush : pillTextNormalBrush;
            g.DrawString(label, cardNameFont, textBrush, textRect, cardNameFormat);
        }
    }

    Bitmap GetCachedIcon(FileSystemInfo item)
    {
        bool isDir = item is DirectoryInfo;
        string ext = isDir ? string.Empty : NormalizeExtension(item.Extension);
        string key = isDir ? FolderIconKey : (ext.Length == 0 ? "FILE" : ext);

        LinkedListNode<IconCacheEntry> existing;
        if (iconLookup.TryGetValue(key, out existing))
        {
            if (existing != iconOrder.First)
            {
                iconOrder.Remove(existing);
                iconOrder.AddFirst(existing);
            }
            return existing.Value.Image;
        }

        Bitmap created = isDir ? RenderGoldFolderBitmap() : RenderFileBitmap(key);
        var entry = new IconCacheEntry { Key = key, Image = created };
        var node = new LinkedListNode<IconCacheEntry>(entry);
        iconOrder.AddFirst(node);
        iconLookup[key] = node;

        while (iconOrder.Count > MaxCachedIcons)
        {
            LinkedListNode<IconCacheEntry> oldest = iconOrder.Last;
            if (oldest == null) break;
            iconOrder.RemoveLast();
            iconLookup.Remove(oldest.Value.Key);
            if (oldest.Value.Image != null)
                oldest.Value.Image.Dispose();
        }

        return created;
    }

    static string NormalizeExtension(string extension)
    {
        string ext = (extension ?? string.Empty).TrimStart('.').Trim().ToUpperInvariant();
        if (ext.Length > 5) ext = ext.Substring(0, 5);
        return ext;
    }

    static Bitmap RenderGoldFolderBitmap()
    {
        var bmp = new Bitmap(FolderBitmapWidth, FolderBitmapHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float x = 1f;
            float y = 1f;
            float w = FolderArtWidth;
            float h = FolderArtHeight;

            using (var backPath = MakeFolderBackPath(x, y, w, h))
            using (var backBrush = new LinearGradientBrush(
                new RectangleF(x, y, w, h),
                Color.FromArgb(246, 192, 62),
                Color.FromArgb(196, 134, 20),
                LinearGradientMode.Vertical))
            using (var backRim = new Pen(Color.FromArgb(255, 224, 126), 1f))
            {
                g.FillPath(backBrush, backPath);
                g.DrawPath(backRim, backPath);
            }

            RectangleF paperBack = new RectangleF(x + 7f, y + 9f, w - 14f, 14f);
            using (var paperBackPath = MakeRoundedRect(paperBack, 3f))
            using (var paperBackBrush = new LinearGradientBrush(
                paperBack,
                Color.FromArgb(244, 240, 230),
                Color.FromArgb(224, 217, 202),
                LinearGradientMode.Vertical))
            {
                g.FillPath(paperBackBrush, paperBackPath);
            }

            RectangleF paperFront = new RectangleF(x + 4.5f, y + 11.5f, w - 9f, 16f);
            using (var paperPath = MakeRoundedRect(paperFront, 3.5f))
            using (var paperBrush = new LinearGradientBrush(
                paperFront,
                Color.FromArgb(255, 255, 253),
                Color.FromArgb(240, 236, 226),
                LinearGradientMode.Vertical))
            using (var paperBorder = new Pen(Color.FromArgb(198, 174, 126), 0.85f))
            {
                g.FillPath(paperBrush, paperPath);
                g.DrawPath(paperBorder, paperPath);
            }

            using (var paperTop = new Pen(Color.FromArgb(230, 255, 255, 255), 0.9f))
                g.DrawLine(paperTop, paperFront.X + 3f, paperFront.Y + 0.8f, paperFront.Right - 3f, paperFront.Y + 0.8f);

            RectangleF contactShadow = new RectangleF(x + 2f, y + 14f, w - 4f, 3.5f);
            using (var shadowBrush = new LinearGradientBrush(
                contactShadow,
                Color.FromArgb(0, 110, 62, 4),
                Color.FromArgb(72, 110, 62, 4),
                LinearGradientMode.Vertical))
            {
                g.FillRectangle(shadowBrush, contactShadow);
            }

            RectangleF flapRect = new RectangleF(x, y + 16f, w, h - 16f);
            using (var flapPath = MakeRoundedRect(flapRect, 6.5f))
            {
                using (var flapBrush = new LinearGradientBrush(
                    flapRect,
                    Color.FromArgb(255, 223, 98),
                    Color.FromArgb(232, 164, 30),
                    LinearGradientMode.Vertical))
                {
                    flapBrush.WrapMode = WrapMode.TileFlipXY;
                    g.FillPath(flapBrush, flapPath);
                }

                RectangleF sheenRect = new RectangleF(flapRect.X, flapRect.Y, flapRect.Width, flapRect.Height * 0.48f);
                using (var sheenBrush = new LinearGradientBrush(
                    sheenRect,
                    Color.FromArgb(74, 255, 252, 220),
                    Color.FromArgb(0, 255, 252, 220),
                    LinearGradientMode.Vertical))
                {
                    sheenBrush.WrapMode = WrapMode.TileFlipXY;
                    GraphicsState flapClip = g.Save();
                    g.SetClip(flapPath);
                    g.FillRectangle(sheenBrush, sheenRect);
                    g.Restore(flapClip);
                }

                using (var grooveDark = new Pen(Color.FromArgb(34, 128, 76, 6), 1f))
                using (var grooveLight = new Pen(Color.FromArgb(76, 255, 246, 196), 1f))
                {
                    g.DrawLine(grooveDark, flapRect.X + 6.5f, flapRect.Y + 4.5f, flapRect.Right - 6.5f, flapRect.Y + 4.5f);
                    g.DrawLine(grooveLight, flapRect.X + 6.5f, flapRect.Y + 5.5f, flapRect.Right - 6.5f, flapRect.Y + 5.5f);
                }

                RectangleF innerBevel = new RectangleF(flapRect.X + 1f, flapRect.Y + 1f, flapRect.Width - 2f, flapRect.Height - 2f);
                using (var bevelPath = MakeRoundedRect(innerBevel, 5.5f))
                using (var bevelBrush = new LinearGradientBrush(
                    innerBevel,
                    Color.FromArgb(165, 255, 248, 200),
                    Color.FromArgb(0, 255, 248, 200),
                    LinearGradientMode.Vertical))
                using (var bevelPen = new Pen(bevelBrush, 1f))
                {
                    g.DrawPath(bevelPen, bevelPath);
                }

                using (var rimBrush = new LinearGradientBrush(
                    flapRect,
                    Color.FromArgb(255, 240, 174),
                    Color.FromArgb(176, 118, 16),
                    LinearGradientMode.Vertical))
                using (var rimPen = new Pen(rimBrush, 1f))
                {
                    g.DrawPath(rimPen, flapPath);
                }
            }
        }
        return bmp;
    }

    static Bitmap RenderFileBitmap(string ext)
    {
        DocStyle style = GetDocStyle(ext);
        var bmp = new Bitmap(FileBitmapWidth, FileBitmapHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            float x = 1.5f;
            float y = 1f;
            float w = FileArtWidth;
            float h = FileArtHeight;
            float fold = 12.5f;

            Color pageTop = BlendColor(Color.FromArgb(252, 253, 255), style.Tint, 0.08f);
            Color pageBot = BlendColor(Color.FromArgb(224, 228, 234), style.Tint, 0.16f);
            Color rimBot = BlendColor(Color.FromArgb(156, 162, 172), style.AccentBottom, 0.35f);
            RectangleF pageBounds = new RectangleF(x, y, w, h);

            using (var pagePath = MakeFoldedPagePath(x, y, w, h, fold, 5.5f))
            {
                using (var pageBrush = new LinearGradientBrush(pageBounds, pageTop, pageBot, LinearGradientMode.Vertical))
                    g.FillPath(pageBrush, pagePath);

                RectangleF innerBounds = new RectangleF(x + 1f, y + 1f, w - 2f, h - 2f);
                using (var innerPath = MakeFoldedPagePath(innerBounds.X, innerBounds.Y, innerBounds.Width, innerBounds.Height, fold - 1f, 4.5f))
                using (var innerPen = new Pen(Color.FromArgb(170, 255, 255, 255), 1f))
                {
                    g.DrawPath(innerPen, innerPath);
                }

                using (var rimBrush = new LinearGradientBrush(pageBounds, Color.FromArgb(238, 255, 255, 255), rimBot, LinearGradientMode.Vertical))
                using (var rimPen = new Pen(rimBrush, 1f))
                {
                    g.DrawPath(rimPen, pagePath);
                }
            }

            using (var foldShadow = new GraphicsPath())
            {
                foldShadow.AddLine(x + w - fold - 1.2f, y + 1.2f, x + w - fold - 1.2f, y + fold + 2f);
                foldShadow.AddLine(x + w - fold - 1.2f, y + fold + 2f, x + w - 0.8f, y + fold + 2f);
                foldShadow.CloseFigure();
                using (var shadowBrush = new SolidBrush(Color.FromArgb(38, 0, 0, 0)))
                    g.FillPath(shadowBrush, foldShadow);
            }

            using (var flapPath = new GraphicsPath())
            {
                float fx = x + w - fold;
                flapPath.AddLine(fx, y, fx, y + fold - 2.8f);
                flapPath.AddBezier(fx, y + fold - 2.8f, fx, y + fold, fx, y + fold, fx + 2.8f, y + fold);
                flapPath.AddLine(fx + 2.8f, y + fold, x + w, y + fold);
                flapPath.CloseFigure();

                Color flapLight = BlendColor(Color.White, style.AccentTop, 0.28f);
                Color flapDark = BlendColor(Color.FromArgb(210, 214, 222), style.AccentBottom, 0.42f);
                using (var flapBrush = new LinearGradientBrush(new PointF(fx, y + fold), new PointF(x + w, y), flapLight, flapDark))
                using (var flapPen = new Pen(BlendColor(Color.FromArgb(148, 154, 164), style.AccentBottom, 0.45f), 0.9f))
                {
                    g.FillPath(flapBrush, flapPath);
                    g.DrawPath(flapPen, flapPath);
                }
            }

            DrawDocGlyph(g, x, y, w, style);

            RectangleF badgeRect = new RectangleF(x + 4.5f, y + 32.5f, w - 9f, 15.5f);
            using (var badgePath = MakeRoundedRect(badgeRect, 4f))
            using (var badgeFill = new LinearGradientBrush(badgeRect, style.AccentTop, style.AccentBottom, LinearGradientMode.Vertical))
            using (var badgeBorder = new Pen(BlendColor(style.AccentBottom, Color.Black, 0.28f), 0.9f))
            using (var extFont = new Font("Segoe UI", ext.Length >= 5 ? 6.0f : ext.Length == 4 ? 6.8f : 7.5f, FontStyle.Bold))
            using (var textBrush = new SolidBrush(Color.White))
            using (var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.FillPath(badgeFill, badgePath);

                RectangleF badgeBevel = new RectangleF(badgeRect.X + 0.8f, badgeRect.Y + 0.8f, badgeRect.Width - 1.6f, badgeRect.Height * 0.45f);
                using (var sheen = new LinearGradientBrush(
                    badgeBevel,
                    Color.FromArgb(65, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    LinearGradientMode.Vertical))
                {
                    sheen.WrapMode = WrapMode.TileFlipXY;
                    GraphicsState clip = g.Save();
                    g.SetClip(badgePath);
                    g.FillRectangle(sheen, badgeBevel);
                    g.Restore(clip);
                }

                g.DrawPath(badgeBorder, badgePath);
                g.DrawString(ext, extFont, textBrush, badgeRect, format);
            }
        }
        return bmp;
    }

    static void DrawDocGlyph(Graphics g, float x, float y, float w, DocStyle style)
    {
        Color primary = style.AccentBottom;
        Color secondary = BlendColor(style.AccentTop, Color.FromArgb(140, 148, 160), 0.35f);

        switch (style.Glyph)
        {
            case DocGlyphKind.Image:
                {
                    RectangleF frame = new RectangleF(x + 9f, y + 10.5f, w - 18f, 17f);
                    using (var framePath = MakeRoundedRect(frame, 2.5f))
                    using (var frameFill = new SolidBrush(BlendColor(Color.White, style.Tint, 0.25f)))
                    using (var framePen = new Pen(primary, 1.3f))
                    using (var sunBrush = new SolidBrush(BlendColor(style.AccentTop, Color.FromArgb(255, 210, 90), 0.45f)))
                    using (var mtnBrush = new SolidBrush(primary))
                    {
                        g.FillPath(frameFill, framePath);
                        GraphicsState clip = g.Save();
                        g.SetClip(framePath);
                        g.FillEllipse(sunBrush, frame.X + 4f, frame.Y + 3f, 4.2f, 4.2f);
                        PointF[] mtn = new PointF[]
                        {
                            new PointF(frame.X - 1f, frame.Bottom),
                            new PointF(frame.X + 8f, frame.Y + 8.5f),
                            new PointF(frame.X + 14.5f, frame.Y + 13f),
                            new PointF(frame.X + 20f, frame.Y + 7f),
                            new PointF(frame.Right + 1f, frame.Bottom)
                        };
                        g.FillPolygon(mtnBrush, mtn);
                        g.Restore(clip);
                        g.DrawPath(framePen, framePath);
                    }
                    break;
                }
            case DocGlyphKind.Sheet:
                {
                    RectangleF grid = new RectangleF(x + 8.5f, y + 11.5f, w - 17f, 15.5f);
                    using (var headerBrush = new SolidBrush(style.AccentTop))
                    using (var pen = new Pen(primary, 1.1f))
                    {
                        g.FillRectangle(headerBrush, grid.X, grid.Y, grid.Width, 4.5f);
                        g.DrawRectangle(pen, grid.X, grid.Y, grid.Width, grid.Height);
                        g.DrawLine(pen, grid.X, grid.Y + 5f, grid.Right, grid.Y + 5f);
                        g.DrawLine(pen, grid.X, grid.Y + 10.2f, grid.Right, grid.Y + 10.2f);
                        g.DrawLine(pen, grid.X + grid.Width * 0.42f, grid.Y, grid.X + grid.Width * 0.42f, grid.Bottom);
                        g.DrawLine(pen, grid.X + grid.Width * 0.72f, grid.Y, grid.X + grid.Width * 0.72f, grid.Bottom);
                    }
                    break;
                }
            case DocGlyphKind.Slide:
                {
                    float baseY = y + 26.5f;
                    using (var bar1 = new SolidBrush(secondary))
                    using (var bar2 = new SolidBrush(style.AccentTop))
                    using (var bar3 = new SolidBrush(primary))
                    using (var axis = new Pen(primary, 1.2f))
                    {
                        g.FillRectangle(bar1, x + 10.5f, baseY - 7f, 5f, 7f);
                        g.FillRectangle(bar2, x + 18.5f, baseY - 12f, 5f, 12f);
                        g.FillRectangle(bar3, x + 26.5f, baseY - 15f, 5f, 15f);
                        g.DrawLine(axis, x + 8.5f, baseY, x + w - 8.5f, baseY);
                    }
                    break;
                }
            case DocGlyphKind.Audio:
                {
                    float midY = y + 19.5f;
                    float[] heights = new float[] { 6f, 13f, 9f, 15f, 7f };
                    using (var pen = new Pen(primary, 2.2f))
                    {
                        pen.StartCap = pen.EndCap = LineCap.Round;
                        for (int i = 0; i < heights.Length; i++)
                        {
                            float bx = x + 11f + i * 5.6f;
                            float half = heights[i] * 0.5f;
                            g.DrawLine(pen, bx, midY - half, bx, midY + half);
                        }
                    }
                    break;
                }
            case DocGlyphKind.Video:
                {
                    RectangleF box = new RectangleF(x + 9.5f, y + 11f, w - 19f, 16.5f);
                    using (var boxPath = MakeRoundedRect(box, 3.5f))
                    using (var fill = new SolidBrush(primary))
                    using (var triBrush = new SolidBrush(Color.White))
                    {
                        g.FillPath(fill, boxPath);
                        float cx = box.X + box.Width * 0.5f;
                        float cy = box.Y + box.Height * 0.5f;
                        PointF[] tri = new PointF[]
                        {
                            new PointF(cx - 3.2f, cy - 4.2f),
                            new PointF(cx + 4.5f, cy),
                            new PointF(cx - 3.2f, cy + 4.2f)
                        };
                        g.FillPolygon(triBrush, tri);
                    }
                    break;
                }
            case DocGlyphKind.Archive:
                {
                    float cx = x + w * 0.5f - 2.5f;
                    using (var trackPen = new Pen(secondary, 1.4f))
                    using (var toothBrush = new SolidBrush(primary))
                    {
                        g.DrawLine(trackPen, cx, y + 7f, cx, y + 27f);
                        for (int i = 0; i < 5; i++)
                        {
                            float ty = y + 8.5f + i * 3.6f;
                            float tx = (i & 1) == 0 ? cx - 4f : cx + 0.8f;
                            g.FillRectangle(toothBrush, tx, ty, 3.2f, 2.2f);
                        }
                        using (var pullPath = MakeRoundedRect(new RectangleF(cx - 2.6f, y + 24.5f, 5.2f, 4.5f), 1.5f))
                            g.FillPath(toothBrush, pullPath);
                    }
                    break;
                }
            case DocGlyphKind.Code:
                {
                    using (var p1 = new Pen(primary, 2f))
                    using (var p2 = new Pen(secondary, 2f))
                    {
                        p1.StartCap = p1.EndCap = LineCap.Round;
                        p2.StartCap = p2.EndCap = LineCap.Round;
                        g.DrawLine(p1, x + 8f, y + 13.5f, x + 22f, y + 13.5f);
                        g.DrawLine(p2, x + 12f, y + 19f, x + 31f, y + 19f);
                        g.DrawLine(p1, x + 12f, y + 24.5f, x + 26f, y + 24.5f);
                    }
                    break;
                }
            case DocGlyphKind.Shortcut:
                {
                    RectangleF box = new RectangleF(x + 11f, y + 11f, 17f, 17f);
                    using (var boxPath = MakeRoundedRect(box, 3.5f))
                    using (var fill = new SolidBrush(BlendColor(Color.White, style.Tint, 0.3f)))
                    using (var border = new Pen(primary, 1.3f))
                    using (var arrowPen = new Pen(primary, 2f))
                    {
                        arrowPen.StartCap = arrowPen.EndCap = LineCap.Round;
                        arrowPen.LineJoin = LineJoin.Round;
                        g.FillPath(fill, boxPath);
                        g.DrawPath(border, boxPath);
                        g.DrawLine(arrowPen, box.X + 4.5f, box.Bottom - 4.5f, box.Right - 4.5f, box.Y + 4.5f);
                        g.DrawLine(arrowPen, box.Right - 9.5f, box.Y + 4.5f, box.Right - 4.5f, box.Y + 4.5f);
                        g.DrawLine(arrowPen, box.Right - 4.5f, box.Y + 4.5f, box.Right - 4.5f, box.Y + 9.5f);
                    }
                    break;
                }
            case DocGlyphKind.App:
                {
                    RectangleF win = new RectangleF(x + 9.5f, y + 11f, w - 19f, 16.5f);
                    using (var winPath = MakeRoundedRect(win, 3f))
                    using (var header = new SolidBrush(primary))
                    using (var border = new Pen(primary, 1.2f))
                    {
                        GraphicsState clip = g.Save();
                        g.SetClip(winPath);
                        g.FillRectangle(header, win.X, win.Y, win.Width, 5.2f);
                        g.Restore(clip);
                        g.DrawPath(border, winPath);
                    }
                    break;
                }
            default:
                {
                    using (var p1 = new Pen(primary, 2.2f))
                    using (var p2 = new Pen(secondary, 1.9f))
                    {
                        p1.StartCap = p1.EndCap = LineCap.Round;
                        p2.StartCap = p2.EndCap = LineCap.Round;
                        g.DrawLine(p1, x + 8f, y + 13.5f, x + 24f, y + 13.5f);
                        g.DrawLine(p2, x + 8f, y + 19.2f, x + 31.5f, y + 19.2f);
                        g.DrawLine(p2, x + 8f, y + 24.9f, x + 22f, y + 24.9f);
                    }
                    break;
                }
        }
    }

    static DocStyle GetDocStyle(string ext)
    {
        switch (ext)
        {
            case "PDF":
                return new DocStyle(Color.FromArgb(239, 68, 68), Color.FromArgb(185, 28, 28), Color.FromArgb(254, 226, 226), DocGlyphKind.Lines);

            case "TXT":
            case "MD":
            case "RTF":
            case "LOG":
            case "DOC":
            case "DOCX":
            case "ODT":
                return new DocStyle(Color.FromArgb(59, 130, 246), Color.FromArgb(29, 78, 216), Color.FromArgb(219, 234, 254), DocGlyphKind.Lines);

            case "XLS":
            case "XLSX":
            case "CSV":
            case "TSV":
            case "ODS":
                return new DocStyle(Color.FromArgb(16, 185, 129), Color.FromArgb(4, 120, 87), Color.FromArgb(209, 250, 229), DocGlyphKind.Sheet);

            case "PPT":
            case "PPTX":
            case "ODP":
            case "KEY":
                return new DocStyle(Color.FromArgb(249, 115, 22), Color.FromArgb(194, 65, 12), Color.FromArgb(255, 237, 213), DocGlyphKind.Slide);

            case "PNG":
            case "JPG":
            case "JPEG":
            case "GIF":
            case "WEBP":
            case "BMP":
            case "SVG":
            case "ICO":
            case "PSD":
            case "TIF":
            case "TIFF":
                return new DocStyle(Color.FromArgb(139, 92, 246), Color.FromArgb(109, 40, 217), Color.FromArgb(237, 233, 254), DocGlyphKind.Image);

            case "MP3":
            case "WAV":
            case "FLAC":
            case "AAC":
            case "OGG":
            case "M4A":
            case "WMA":
                return new DocStyle(Color.FromArgb(236, 72, 153), Color.FromArgb(190, 24, 93), Color.FromArgb(252, 231, 243), DocGlyphKind.Audio);

            case "MP4":
            case "MOV":
            case "MKV":
            case "AVI":
            case "WEBM":
            case "WMV":
                return new DocStyle(Color.FromArgb(99, 102, 241), Color.FromArgb(67, 56, 202), Color.FromArgb(224, 231, 255), DocGlyphKind.Video);

            case "ZIP":
            case "7Z":
            case "RAR":
            case "TAR":
            case "GZ":
            case "BZ2":
            case "XZ":
                return new DocStyle(Color.FromArgb(245, 158, 11), Color.FromArgb(180, 83, 9), Color.FromArgb(254, 243, 199), DocGlyphKind.Archive);

            case "CS":
            case "JS":
            case "TS":
            case "JSX":
            case "TSX":
            case "PY":
            case "GO":
            case "RS":
            case "JAVA":
            case "C":
            case "CPP":
            case "H":
            case "HTML":
            case "HTM":
            case "CSS":
            case "JSON":
            case "XML":
            case "YAML":
            case "YML":
            case "SQL":
            case "PS1":
            case "SH":
            case "BAT":
            case "CMD":
                return new DocStyle(Color.FromArgb(6, 182, 212), Color.FromArgb(14, 116, 144), Color.FromArgb(207, 250, 254), DocGlyphKind.Code);

            case "LNK":
            case "URL":
                return new DocStyle(Color.FromArgb(14, 165, 233), Color.FromArgb(3, 105, 161), Color.FromArgb(224, 242, 254), DocGlyphKind.Shortcut);

            case "EXE":
            case "MSI":
            case "APPX":
                return new DocStyle(Color.FromArgb(56, 189, 248), Color.FromArgb(2, 132, 199), Color.FromArgb(224, 242, 254), DocGlyphKind.App);

            case "FILE":
            case "":
                return new DocStyle(Color.FromArgb(71, 85, 105), Color.FromArgb(51, 65, 85), Color.FromArgb(226, 232, 240), DocGlyphKind.Lines);

            default:
                {
                    uint hash = 2166136261u;
                    for (int i = 0; i < ext.Length; i++)
                        hash = (hash ^ ext[i]) * 16777619u;
                    float hue = (hash % 360u);
                    Color top = ColorFromHsl(hue, 0.72f, 0.54f);
                    Color bot = ColorFromHsl(hue, 0.76f, 0.38f);
                    Color tint = ColorFromHsl(hue, 0.65f, 0.90f);
                    return new DocStyle(top, bot, tint, DocGlyphKind.Lines);
                }
        }
    }

    static Color BlendColor(Color a, Color b, float t)
    {
        if (t <= 0f) return a;
        if (t >= 1f) return b;
        int r = (int)Math.Round(a.R + (b.R - a.R) * t);
        int g = (int)Math.Round(a.G + (b.G - a.G) * t);
        int bl = (int)Math.Round(a.B + (b.B - a.B) * t);
        int al = (int)Math.Round(a.A + (b.A - a.A) * t);
        return Color.FromArgb(al, r, g, bl);
    }

    static Color ColorFromHsl(float h, float s, float l)
    {
        float c = (1f - Math.Abs(2f * l - 1f)) * s;
        float hp = h / 60f;
        float x = c * (1f - Math.Abs(hp % 2f - 1f));
        float r1 = 0f, g1 = 0f, b1 = 0f;
        if (hp < 1f) { r1 = c; g1 = x; }
        else if (hp < 2f) { r1 = x; g1 = c; }
        else if (hp < 3f) { g1 = c; b1 = x; }
        else if (hp < 4f) { g1 = x; b1 = c; }
        else if (hp < 5f) { r1 = x; b1 = c; }
        else { r1 = c; b1 = x; }
        float m = l - c * 0.5f;
        int r = Math.Max(0, Math.Min(255, (int)Math.Round((r1 + m) * 255f)));
        int g = Math.Max(0, Math.Min(255, (int)Math.Round((g1 + m) * 255f)));
        int b = Math.Max(0, Math.Min(255, (int)Math.Round((b1 + m) * 255f)));
        return Color.FromArgb(r, g, b);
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
        float rTop = 5.5f * 2f;
        float rBot = 6.5f * 2f;
        path.AddArc(x, y, rTop, rTop, 180f, 90f);
        path.AddLine(x + 5.5f, y, x + 21.5f, y);
        path.AddBezier(x + 21.5f, y, x + 24.5f, y, x + 26.5f, y + 6.5f, x + 29.5f, y + 6.5f);
        path.AddLine(x + 29.5f, y + 6.5f, x + w - 5.5f, y + 6.5f);
        path.AddArc(x + w - rTop, y + 6.5f, rTop, rTop, 270f, 90f);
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
