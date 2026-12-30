using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;

sealed partial class Shelf
{
    const int MaxCachedIcons = 48;
    const int MaxFallbackIcons = 24;
    const int MaxCachedLabels = 64;
    const int MaxFailedShellKeys = 128;
    const int MaxPendingShellQueue = 64;
    const string FolderIconKey = "<DIR>";

    // 20% smaller than original 64x52 folder and 48x56 file icons.
    const int FolderBitmapWidth = 52;
    const int FolderBitmapHeight = 42;
    const float FolderArtWidth = 50f;
    const float FolderArtHeight = 40f;

    const int ShellIconSize = 42;
    const int FileBitmapWidth = 38;
    const int FileBitmapHeight = 44;
    const float FileArtWidth = 34f;
    const float FileArtHeight = 42f;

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

    sealed class LabelCacheEntry
    {
        public string Key;
        public string Line1;
        public string Line2;
    }

    sealed class ShellIconRequest
    {
        public string Key;
        public string FullPath;
        public string Ext;
    }

    readonly Dictionary<string, LinkedListNode<IconCacheEntry>> iconLookup =
        new Dictionary<string, LinkedListNode<IconCacheEntry>>(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<IconCacheEntry> iconOrder = new LinkedList<IconCacheEntry>();

    readonly Dictionary<string, LinkedListNode<IconCacheEntry>> fallbackLookup =
        new Dictionary<string, LinkedListNode<IconCacheEntry>>(StringComparer.Ordinal);
    readonly LinkedList<IconCacheEntry> fallbackOrder = new LinkedList<IconCacheEntry>();

    readonly Dictionary<string, LinkedListNode<LabelCacheEntry>> labelLookup =
        new Dictionary<string, LinkedListNode<LabelCacheEntry>>(StringComparer.Ordinal);
    readonly LinkedList<LabelCacheEntry> labelOrder = new LinkedList<LabelCacheEntry>();

    readonly object shellSync = new object();
    readonly Queue<ShellIconRequest> shellQueue = new Queue<ShellIconRequest>();
    readonly HashSet<string> shellPendingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> shellFailedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly List<IconCacheEntry> shellCompleted = new List<IconCacheEntry>();
    AutoResetEvent shellWakeEvent;
    Thread shellWorkerThread;
    bool shellWorkerDisposed;
    bool shellFlushQueued;

    Font cardNameFont;
    StringFormat cardNameFormat;
    StringFormat cardMeasureFormat;
    SolidBrush hoverSurfaceBrush;
    Pen hoverSurfacePen;
    SolidBrush selectedSurfaceBrush;
    Pen selectedSurfacePen;
    SolidBrush selectedHoverSurfaceBrush;
    Pen selectedHoverSurfacePen;
    SolidBrush cardNameBrush;
    SolidBrush cardNameActiveBrush;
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
        Thread workerToJoin = null;
        AutoResetEvent wakeToClose = null;
        lock (shellSync)
        {
            shellWorkerDisposed = true;
            shellQueue.Clear();
            shellPendingKeys.Clear();
            for (int i = 0; i < shellCompleted.Count; i++)
            {
                if (shellCompleted[i] != null && shellCompleted[i].Image != null)
                    shellCompleted[i].Image.Dispose();
            }
            shellCompleted.Clear();
            workerToJoin = shellWorkerThread;
            wakeToClose = shellWakeEvent;
            shellWorkerThread = null;
            shellWakeEvent = null;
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

        DisposeLruCache(iconLookup, iconOrder);
        DisposeLruCache(fallbackLookup, fallbackOrder);
        labelLookup.Clear();
        labelOrder.Clear();

        if (cardNameFont != null) { cardNameFont.Dispose(); cardNameFont = null; }
        if (cardNameFormat != null) { cardNameFormat.Dispose(); cardNameFormat = null; }
        if (cardMeasureFormat != null) { cardMeasureFormat.Dispose(); cardMeasureFormat = null; }
        if (hoverSurfaceBrush != null) { hoverSurfaceBrush.Dispose(); hoverSurfaceBrush = null; }
        if (hoverSurfacePen != null) { hoverSurfacePen.Dispose(); hoverSurfacePen = null; }
        if (selectedSurfaceBrush != null) { selectedSurfaceBrush.Dispose(); selectedSurfaceBrush = null; }
        if (selectedSurfacePen != null) { selectedSurfacePen.Dispose(); selectedSurfacePen = null; }
        if (selectedHoverSurfaceBrush != null) { selectedHoverSurfaceBrush.Dispose(); selectedHoverSurfaceBrush = null; }
        if (selectedHoverSurfacePen != null) { selectedHoverSurfacePen.Dispose(); selectedHoverSurfacePen = null; }
        if (cardNameBrush != null) { cardNameBrush.Dispose(); cardNameBrush = null; }
        if (cardNameActiveBrush != null) { cardNameActiveBrush.Dispose(); cardNameActiveBrush = null; }
        if (mutedIconAttributes != null) { mutedIconAttributes.Dispose(); mutedIconAttributes = null; }
    }

    static void DisposeLruCache(
        Dictionary<string, LinkedListNode<IconCacheEntry>> lookup,
        LinkedList<IconCacheEntry> order)
    {
        for (LinkedListNode<IconCacheEntry> node = order.First; node != null; node = node.Next)
        {
            if (node.Value != null && node.Value.Image != null)
                node.Value.Image.Dispose();
        }
        order.Clear();
        lookup.Clear();
    }

    void EnsurePaintResources()
    {
        if (cardNameFont == null)
            cardNameFont = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        if (cardNameFormat == null)
        {
            cardNameFormat = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Near,
                FormatFlags = StringFormatFlags.NoWrap
            };
        }
        if (cardMeasureFormat == null)
        {
            cardMeasureFormat = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };
        }
        if (hoverSurfaceBrush == null)
            hoverSurfaceBrush = new SolidBrush(Color.FromArgb(24, 255, 255, 255));
        if (hoverSurfacePen == null)
            hoverSurfacePen = new Pen(Color.FromArgb(20, 255, 255, 255), 1f);
        if (selectedSurfaceBrush == null)
            selectedSurfaceBrush = new SolidBrush(Color.FromArgb(38, 255, 255, 255));
        if (selectedSurfacePen == null)
            selectedSurfacePen = new Pen(Color.FromArgb(52, 255, 255, 255), 1f);
        if (selectedHoverSurfaceBrush == null)
            selectedHoverSurfaceBrush = new SolidBrush(Color.FromArgb(48, 255, 255, 255));
        if (selectedHoverSurfacePen == null)
            selectedHoverSurfacePen = new Pen(Color.FromArgb(66, 255, 255, 255), 1f);
        if (cardNameBrush == null)
            cardNameBrush = new SolidBrush(Color.FromArgb(244, 244, 244));
        if (cardNameActiveBrush == null)
            cardNameActiveBrush = new SolidBrush(Color.White);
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
            RectangleF surfaceRect = new RectangleF(rect.X + 4f, rect.Y + 6f, rect.Width - 8f, rect.Height - 12f);
            Brush fillBrush = isSelected
                ? (isHover ? selectedHoverSurfaceBrush : selectedSurfaceBrush)
                : hoverSurfaceBrush;
            Pen borderPen = isSelected
                ? (isHover ? selectedHoverSurfacePen : selectedSurfacePen)
                : hoverSurfacePen;
            using (var surfacePath = MakeRoundedRect(surfaceRect, 8f))
            {
                g.FillPath(fillBrush, surfacePath);
                g.DrawPath(borderPen, surfacePath);
            }
        }

        bool isDir = item is DirectoryInfo;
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
                int iy = rect.Y + 69 - icon.Height;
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

        DrawFilenameLabel(
            g,
            rect,
            item != null ? item.Name : string.Empty,
            isDir,
            isHover || isSelected);
    }

    void DrawFilenameLabel(Graphics g, Rectangle cardRect, string text, bool isDirectory, bool isActive)
    {
        string label = text ?? string.Empty;
        if (label.Length == 0) return;

        const float maxWrapWidth = 104f;
        const float textTop = 76f;
        const float lineStep = 16f;

        string line1;
        string line2;
        GetWrappedLines(g, label, isDirectory, maxWrapWidth, out line1, out line2);

        Brush brush = isActive ? cardNameActiveBrush : cardNameBrush;
        float drawLeft = cardRect.X + 6f;
        float drawWidth = cardRect.Width - 12f;

        if (!string.IsNullOrEmpty(line1))
        {
            RectangleF r1 = new RectangleF(drawLeft, cardRect.Y + textTop, drawWidth, 18f);
            g.DrawString(line1, cardNameFont, brush, r1, cardNameFormat);
        }
        if (!string.IsNullOrEmpty(line2))
        {
            RectangleF r2 = new RectangleF(drawLeft, cardRect.Y + textTop + lineStep, drawWidth, 18f);
            g.DrawString(line2, cardNameFont, brush, r2, cardNameFormat);
        }
    }

    void GetWrappedLines(Graphics g, string text, bool isDirectory, float maxWidth, out string line1, out string line2)
    {
        string cacheKey = (isDirectory ? "D:" : "F:") + text;
        LinkedListNode<LabelCacheEntry> cached;
        if (labelLookup.TryGetValue(cacheKey, out cached))
        {
            if (cached != labelOrder.First)
            {
                labelOrder.Remove(cached);
                labelOrder.AddFirst(cached);
            }
            line1 = cached.Value.Line1;
            line2 = cached.Value.Line2;
            return;
        }

        WrapTwoLines(g, text, isDirectory, maxWidth, out line1, out line2);

        var entry = new LabelCacheEntry { Key = cacheKey, Line1 = line1, Line2 = line2 };
        var node = new LinkedListNode<LabelCacheEntry>(entry);
        labelOrder.AddFirst(node);
        labelLookup[cacheKey] = node;

        while (labelOrder.Count > MaxCachedLabels)
        {
            LinkedListNode<LabelCacheEntry> oldest = labelOrder.Last;
            if (oldest == null) break;
            labelOrder.RemoveLast();
            labelLookup.Remove(oldest.Value.Key);
        }
    }

    float MeasureTextWidth(Graphics g, string s)
    {
        if (string.IsNullOrEmpty(s)) return 0f;
        return g.MeasureString(s, cardNameFont, 10000, cardMeasureFormat).Width;
    }

    void WrapTwoLines(Graphics g, string text, bool isDirectory, float maxWidth, out string line1, out string line2)
    {
        line1 = text;
        line2 = null;
        if (MeasureTextWidth(g, text) <= maxWidth)
            return;

        int splitIdx = FindLineSplitIndex(g, text, maxWidth);
        string firstPart = text.Substring(0, splitIdx).TrimEnd();
        string remainder = text.Substring(splitIdx).TrimStart();

        if (remainder.Length == 0)
        {
            line1 = FitPrefixWithEllipsis(g, firstPart, string.Empty, maxWidth);
            return;
        }

        if (MeasureTextWidth(g, remainder) <= maxWidth)
        {
            line1 = firstPart;
            line2 = remainder;
            return;
        }

        // Needs truncation on line 2; preserve extension when possible.
        if (!isDirectory)
        {
            int lastDot = text.LastIndexOf('.');
            if (lastDot > 0 && lastDot < text.Length - 1)
            {
                string ext = text.Substring(lastDot);
                if (ext.Length <= 10 && MeasureTextWidth(g, "\u2026" + ext) <= maxWidth * 0.78f)
                {
                    string stem = text.Substring(0, lastDot);
                    if (MeasureTextWidth(g, stem) <= maxWidth && MeasureTextWidth(g, ext) <= maxWidth)
                    {
                        line1 = stem;
                        line2 = ext;
                        return;
                    }

                    int stemSplit = FindLineSplitIndex(g, stem, maxWidth);
                    string stemFirst = stem.Substring(0, stemSplit).TrimEnd();
                    string stemRem = stem.Substring(stemSplit).TrimStart();
                    if (stemRem.Length == 0)
                    {
                        line1 = stemFirst;
                        line2 = ext;
                        return;
                    }
                    line1 = stemFirst;
                    line2 = FitPrefixWithEllipsis(g, stemRem, ext, maxWidth);
                    return;
                }
            }
        }

        line1 = firstPart;
        line2 = FitPrefixWithEllipsis(g, remainder, string.Empty, maxWidth);
    }

    int FindLineSplitIndex(Graphics g, string text, float maxWidth)
    {
        int maxFit = FindMaxPrefixLength(g, text, maxWidth);
        if (maxFit <= 0) return Math.Min(1, text.Length);
        if (maxFit >= text.Length) return text.Length;

        int minBreak = Math.Max(1, (int)(maxFit * 0.35f));

        // Prefer breaking on whitespace first so extensions/words stay intact.
        for (int i = maxFit; i >= minBreak; i--)
        {
            if (char.IsWhiteSpace(text[i]) || char.IsWhiteSpace(text[i - 1]))
                return i;
        }

        // Next prefer '-' or '_', keeping the separator on the first line.
        for (int i = maxFit; i >= minBreak; i--)
        {
            char prev = text[i - 1];
            if (prev == '-' || prev == '_')
                return i;
        }

        // Next allow breaking before '.' (except don't split a short extension alone unless forced).
        for (int i = maxFit; i >= minBreak; i--)
        {
            if (text[i] == '.' && (text.Length - i) > 6)
                return i;
        }

        return maxFit;
    }

    int FindMaxPrefixLength(Graphics g, string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int lo = 1;
        int hi = text.Length;
        int best = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (MeasureTextWidth(g, text.Substring(0, mid)) <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    string FitPrefixWithEllipsis(Graphics g, string text, string suffix, float maxWidth)
    {
        const string ellipsis = "\u2026";
        string tail = ellipsis + (suffix ?? string.Empty);
        if (MeasureTextWidth(g, tail) > maxWidth)
            return FitPrefixWithEllipsis(g, text, string.Empty, maxWidth);

        int lo = 0;
        int hi = text.Length;
        int best = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            string candidate = text.Substring(0, mid).TrimEnd() + tail;
            if (MeasureTextWidth(g, candidate) <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return text.Substring(0, best).TrimEnd() + tail;
    }

    Bitmap GetCachedIcon(FileSystemInfo item)
    {
        if (item is DirectoryInfo)
            return GetOrCreateFallbackIcon(FolderIconKey, true);

        string ext = NormalizeExtension(item.Extension);
        string key = BuildShellCacheKey(item.FullName, ext);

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

        EnqueueShellIconRequest(key, item.FullName, ext);
        return GetOrCreateFallbackIcon(ext.Length == 0 ? "FILE" : ext, false);
    }

    static string BuildShellCacheKey(string fullPath, string ext)
    {
        if (IsPerFileIconExtension(ext) && !string.IsNullOrEmpty(fullPath))
            return "PATH:" + fullPath;
        return "EXT:" + (ext.Length == 0 ? "FILE" : ext);
    }

    static bool IsPerFileIconExtension(string ext)
    {
        return ext == "LNK" || ext == "EXE" || ext == "ICO" || ext == "URL" ||
               ext == "SCR" || ext == "CPL" || ext == "CUR" || ext == "ANI" ||
               ext == "APPREF-MS";
    }

    Bitmap GetOrCreateFallbackIcon(string key, bool isDir)
    {
        LinkedListNode<IconCacheEntry> existing;
        if (fallbackLookup.TryGetValue(key, out existing))
        {
            if (existing != fallbackOrder.First)
            {
                fallbackOrder.Remove(existing);
                fallbackOrder.AddFirst(existing);
            }
            return existing.Value.Image;
        }

        Bitmap created = isDir ? RenderGoldFolderBitmap() : RenderFluentFileFallbackBitmap(key);
        PutLruCache(fallbackLookup, fallbackOrder, MaxFallbackIcons, key, created);
        return created;
    }

    static void PutLruCache(
        Dictionary<string, LinkedListNode<IconCacheEntry>> lookup,
        LinkedList<IconCacheEntry> order,
        int maxCount,
        string key,
        Bitmap image)
    {
        LinkedListNode<IconCacheEntry> existing;
        if (lookup.TryGetValue(key, out existing))
        {
            if (existing.Value.Image != null && existing.Value.Image != image)
                existing.Value.Image.Dispose();
            existing.Value.Image = image;
            if (existing != order.First)
            {
                order.Remove(existing);
                order.AddFirst(existing);
            }
            return;
        }

        var entry = new IconCacheEntry { Key = key, Image = image };
        var node = new LinkedListNode<IconCacheEntry>(entry);
        order.AddFirst(node);
        lookup[key] = node;

        while (order.Count > maxCount)
        {
            LinkedListNode<IconCacheEntry> oldest = order.Last;
            if (oldest == null) break;
            order.RemoveLast();
            lookup.Remove(oldest.Value.Key);
            if (oldest.Value.Image != null)
                oldest.Value.Image.Dispose();
        }
    }

    void EnqueueShellIconRequest(string key, string fullPath, string ext)
    {
        if (string.IsNullOrEmpty(fullPath)) return;
        lock (shellSync)
        {
            if (shellWorkerDisposed) return;
            if (shellFailedKeys.Contains(key) || shellPendingKeys.Contains(key))
                return;
            if (shellQueue.Count >= MaxPendingShellQueue)
                return;

            EnsureShellWorkerLocked();
            if (shellWakeEvent == null) return;

            shellPendingKeys.Add(key);
            shellQueue.Enqueue(new ShellIconRequest { Key = key, FullPath = fullPath, Ext = ext });
            shellWakeEvent.Set();
        }
    }

    void EnsureShellWorkerLocked()
    {
        if (shellWorkerThread != null) return;
        shellWakeEvent = new AutoResetEvent(false);
        shellWorkerThread = new Thread(ShellIconWorkerLoop);
        shellWorkerThread.IsBackground = true;
        shellWorkerThread.Name = "ShelfShellIconWorker";
        shellWorkerThread.SetApartmentState(ApartmentState.STA);
        shellWorkerThread.Start();
    }

    void ShellIconWorkerLoop()
    {
        while (true)
        {
            AutoResetEvent wake;
            lock (shellSync)
            {
                if (shellWorkerDisposed) return;
                wake = shellWakeEvent;
            }
            if (wake == null) return;

            ShellIconRequest req = null;
            lock (shellSync)
            {
                if (shellWorkerDisposed) return;
                if (shellQueue.Count > 0)
                    req = shellQueue.Dequeue();
            }

            if (req == null)
            {
                wake.WaitOne();
                continue;
            }

            Bitmap bmp = null;
            try
            {
                bmp = LoadShellIconOffUiThread(req.FullPath, req.Ext);
            }
            catch
            {
                bmp = null;
            }

            bool postFlush = false;
            lock (shellSync)
            {
                shellPendingKeys.Remove(req.Key);
                if (shellWorkerDisposed)
                {
                    if (bmp != null) bmp.Dispose();
                    return;
                }
                if (bmp != null)
                {
                    shellCompleted.Add(new IconCacheEntry { Key = req.Key, Image = bmp });
                    if (!shellFlushQueued)
                    {
                        shellFlushQueued = true;
                        postFlush = true;
                    }
                }
                else
                {
                    if (shellFailedKeys.Count >= MaxFailedShellKeys)
                        shellFailedKeys.Clear();
                    shellFailedKeys.Add(req.Key);
                }
            }

            if (postFlush)
            {
                if (!TryBeginInvokeOnUi((Action)FlushCompletedShellIcons))
                {
                    lock (shellSync)
                    {
                        shellFlushQueued = false;
                        for (int i = 0; i < shellCompleted.Count; i++)
                        {
                            if (shellCompleted[i] != null && shellCompleted[i].Image != null)
                                shellCompleted[i].Image.Dispose();
                        }
                        shellCompleted.Clear();
                    }
                }
            }
        }
    }

    bool TryBeginInvokeOnUi(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return false;
        try
        {
            BeginInvoke(action);
            return true;
        }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    void FlushCompletedShellIcons()
    {
        List<IconCacheEntry> batch = null;
        lock (shellSync)
        {
            shellFlushQueued = false;
            if (shellWorkerDisposed || IsDisposed || Disposing)
            {
                for (int i = 0; i < shellCompleted.Count; i++)
                {
                    if (shellCompleted[i] != null && shellCompleted[i].Image != null)
                        shellCompleted[i].Image.Dispose();
                }
                shellCompleted.Clear();
                return;
            }
            if (shellCompleted.Count > 0)
            {
                batch = new List<IconCacheEntry>(shellCompleted);
                shellCompleted.Clear();
            }
        }

        if (batch == null || batch.Count == 0) return;

        for (int i = 0; i < batch.Count; i++)
        {
            IconCacheEntry entry = batch[i];
            if (entry != null && entry.Image != null)
                PutLruCache(iconLookup, iconOrder, MaxCachedIcons, entry.Key, entry.Image);
        }

        if (IsHandleCreated && !IsDisposed && (expanded || openness > 0.01))
            PresentFrame();
    }

    static string NormalizeExtension(string extension)
    {
        string ext = (extension ?? string.Empty).TrimStart('.').Trim().ToUpperInvariant();
        if (ext.Length > 10) ext = ext.Substring(0, 10);
        return ext;
    }

    // --- Windows Shell Icon Extraction (runs strictly off UI thread) ---

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLinkCom { }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        int GetIDList(out IntPtr ppidl);
        int SetIDList(IntPtr pidl);
        int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        int GetHotkey(out short pwHotkey);
        int SetHotkey(short wHotkey);
        int GetShowCmd(out int piShowCmd);
        int SetShowCmd(int iShowCmd);
        int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        int Resolve(IntPtr hwnd, int fFlags);
        int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SHELL_SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SHELL_SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GDI_BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public short bmPlanes;
        public short bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GDI_BITMAPINFOHEADER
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint PrivateExtractIcons(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        IntPtr[] phicon,
        uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    static extern int GetObject(IntPtr hObject, int nCount, out GDI_BITMAP lpObject);

    [DllImport("gdi32.dll")]
    static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        byte[] lpvBits,
        ref GDI_BITMAPINFOHEADER lpbmi,
        uint uUsage);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    static Bitmap LoadShellIconOffUiThread(string fullPath, string ext)
    {
        if (string.IsNullOrEmpty(fullPath) || IsNetworkPath(fullPath))
            return null;
        if (!File.Exists(fullPath))
            return null;

        if (ext == "URL")
            return ExtractAttributeShellIcon("shortcut.url");

        if (ext == "LNK")
            return LoadLocalShortcutIcon(fullPath);

        Bitmap bmp = ExtractShellItemBitmap(fullPath, ShellIconSize);
        if (bmp != null) return bmp;

        if (ext.Length > 0)
            return ExtractAttributeShellIcon("file." + ext);
        return null;
    }

    static Bitmap LoadLocalShortcutIcon(string lnkPath)
    {
        string targetPath;
        string iconPath;
        int iconIndex;
        if (!TryInspectLocalShortcut(lnkPath, out targetPath, out iconPath, out iconIndex))
            return null;

        Bitmap baseIcon = null;

        if (!string.IsNullOrEmpty(iconPath))
        {
            string expandedIcon = ExpandLocalPath(iconPath);
            if (!IsNetworkPath(expandedIcon) && File.Exists(expandedIcon))
            {
                if (iconIndex == 0 && !expandedIcon.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    baseIcon = ExtractShellItemBitmap(expandedIcon, ShellIconSize);
                if (baseIcon == null)
                    baseIcon = ExtractIndexedIconBitmap(expandedIcon, iconIndex, ShellIconSize);
            }
        }

        if (baseIcon == null && !string.IsNullOrEmpty(targetPath))
        {
            string expandedTarget = ExpandLocalPath(targetPath);
            if (IsNetworkPath(expandedTarget))
                return null;
            if (File.Exists(expandedTarget) || Directory.Exists(expandedTarget))
                baseIcon = ExtractShellItemBitmap(expandedTarget, ShellIconSize);
            else
                return null; // Broken local shortcut: avoid link resolution, use Fluent fallback.
        }

        if (baseIcon == null && string.IsNullOrEmpty(iconPath) && string.IsNullOrEmpty(targetPath))
        {
            // Shell namespace / advertised shortcut already checked for network LinkInfo above.
            baseIcon = ExtractShellItemBitmap(lnkPath, ShellIconSize);
        }

        if (baseIcon == null)
            return null;

        OverlayShortcutArrowBadge(baseIcon);
        return baseIcon;
    }

    static bool TryInspectLocalShortcut(string lnkPath, out string targetPath, out string iconPath, out int iconIndex)
    {
        targetPath = string.Empty;
        iconPath = string.Empty;
        iconIndex = 0;

        if (HasNetworkShortcutLinkInfo(lnkPath))
            return false;

        IShellLinkW link = null;
        try
        {
            link = (IShellLinkW)new ShellLinkCom();
            var pf = (IPersistFile)link;
            pf.Load(lnkPath, 0); // STGM_READ, never calls Resolve()

            var sbTarget = new StringBuilder(1024);
            link.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 4); // SLGP_RAWPATH
            targetPath = sbTarget.ToString();

            var sbIcon = new StringBuilder(1024);
            link.GetIconLocation(sbIcon, sbIcon.Capacity, out iconIndex);
            iconPath = sbIcon.ToString();

            if (IsNetworkPath(targetPath) || IsNetworkPath(iconPath))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (link != null) Marshal.ReleaseComObject(link);
        }
    }

    static bool HasNetworkShortcutLinkInfo(string lnkPath)
    {
        try
        {
            using (var fs = new FileStream(lnkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs))
            {
                if (fs.Length < 76) return true;
                int headerSize = br.ReadInt32();
                if (headerSize != 0x4C) return true;
                fs.Seek(20, SeekOrigin.Begin);
                uint linkFlags = br.ReadUInt32();
                const uint HasLinkTargetIDList = 0x00000001u;
                const uint HasLinkInfo = 0x00000002u;

                fs.Seek(76, SeekOrigin.Begin);
                if ((linkFlags & HasLinkTargetIDList) != 0)
                {
                    if (fs.Position + 2 > fs.Length) return true;
                    ushort idListSize = br.ReadUInt16();
                    if (fs.Position + idListSize > fs.Length) return true;
                    fs.Seek(idListSize, SeekOrigin.Current);
                }
                if ((linkFlags & HasLinkInfo) != 0)
                {
                    if (fs.Position + 12 > fs.Length) return true;
                    br.ReadInt32(); // LinkInfoSize
                    br.ReadInt32(); // LinkInfoHeaderSize
                    uint linkInfoFlags = br.ReadUInt32();
                    // CommonNetworkRelativeLinkAndPathSuffix = 0x02
                    if ((linkInfoFlags & 0x02u) != 0) return true;
                }
                return false;
            }
        }
        catch
        {
            return true;
        }
    }

    static string ExpandLocalPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        string trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return string.Empty;
        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    static bool IsNetworkPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string expanded = ExpandLocalPath(path);
        if (expanded.Length == 0) return false;
        if (expanded.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (expanded.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            expanded.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            string root = Path.GetPathRoot(expanded);
            if (!string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':')
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Network) return true;
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    static Bitmap ExtractShellItemBitmap(string path, int targetSize)
    {
        IShellItemImageFactory factory = null;
        IntPtr hbm = IntPtr.Zero;
        try
        {
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, IID_IShellItemImageFactory, out factory);
            if (hr != 0 || factory == null) return null;

            // SIIGBF_ICONONLY (0x04) | SIIGBF_BIGGERSIZEOK (0x01)
            hr = factory.GetImage(new SHELL_SIZE { cx = targetSize, cy = targetSize }, 0x05, out hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return null;

            return CopyHBitmapTo32bpp(hbm, targetSize);
        }
        finally
        {
            if (hbm != IntPtr.Zero) DeleteObject(hbm);
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }

    static Bitmap ExtractIndexedIconBitmap(string filePath, int iconIndex, int targetSize)
    {
        IntPtr[] handles = new IntPtr[1];
        uint[] ids = new uint[1];
        uint extracted = PrivateExtractIcons(
            filePath,
            iconIndex,
            targetSize,
            targetSize,
            handles,
            ids,
            1,
            0);
        if (extracted == 0 || handles[0] == IntPtr.Zero)
            return null;

        try
        {
            return CopyHIconTo32bpp(handles[0], targetSize);
        }
        finally
        {
            DestroyIcon(handles[0]);
        }
    }

    static Bitmap ExtractAttributeShellIcon(string syntheticName)
    {
        const uint SHGFI_ICON = 0x000000100;
        const uint SHGFI_LARGEICON = 0x000000000;
        const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        var shfi = new SHFILEINFO();
        IntPtr res = SHGetFileInfo(
            syntheticName,
            FILE_ATTRIBUTE_NORMAL,
            ref shfi,
            (uint)Marshal.SizeOf(typeof(SHFILEINFO)),
            SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
        if (res == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
            return null;

        try
        {
            return CopyHIconTo32bpp(shfi.hIcon, ShellIconSize);
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }

    static Bitmap CopyHIconTo32bpp(IntPtr hIcon, int targetSize)
    {
        using (Icon ico = Icon.FromHandle(hIcon))
        using (Bitmap raw = ico.ToBitmap())
        {
            if (raw.Width <= 0 || raw.Height <= 0) return null;
            return ResizeToSquare32bpp(raw, targetSize);
        }
    }

    static Bitmap CopyHBitmapTo32bpp(IntPtr hbm, int targetSize)
    {
        GDI_BITMAP bm;
        if (GetObject(hbm, Marshal.SizeOf(typeof(GDI_BITMAP)), out bm) == 0 ||
            bm.bmWidth <= 0 || bm.bmHeight <= 0)
            return null;

        int w = bm.bmWidth;
        int h = bm.bmHeight;
        var bmi = new GDI_BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf(typeof(GDI_BITMAPINFOHEADER)),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };

        byte[] pixels = new byte[w * h * 4];
        IntPtr hdc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref bmi, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { anyAlpha = true; break; }
        }
        if (!anyAlpha)
        {
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0)
                    pixels[i + 3] = 255;
            }
        }

        var raw = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        BitmapData data = raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally
        {
            raw.UnlockBits(data);
        }

        if (w == targetSize && h == targetSize)
            return raw;

        try
        {
            return ResizeToSquare32bpp(raw, targetSize);
        }
        finally
        {
            raw.Dispose();
        }
    }

    static Bitmap ResizeToSquare32bpp(Bitmap src, int targetSize)
    {
        var dst = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float scale = Math.Min((float)targetSize / src.Width, (float)targetSize / src.Height);
            float dw = src.Width * scale;
            float dh = src.Height * scale;
            float dx = (targetSize - dw) * 0.5f;
            float dy = (targetSize - dh) * 0.5f;
            g.DrawImage(src, new RectangleF(dx, dy, dw, dh));
        }
        return dst;
    }

    static void OverlayShortcutArrowBadge(Bitmap icon)
    {
        if (icon == null) return;
        using (var g = Graphics.FromImage(icon))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float s = Math.Min(icon.Width, icon.Height);
            float box = Math.Max(11f, s * 0.31f);
            float x = 1f;
            float y = icon.Height - box - 1f;
            RectangleF badgeRect = new RectangleF(x, y, box, box);

            using (var badgePath = MakeRoundedRect(badgeRect, 2.5f))
            using (var bg = new SolidBrush(Color.FromArgb(245, 250, 252, 255)))
            using (var border = new Pen(Color.FromArgb(145, 40, 48, 60), 0.9f))
            using (var arrowPen = new Pen(Color.FromArgb(0, 102, 204), 1.6f))
            {
                g.FillPath(bg, badgePath);
                g.DrawPath(border, badgePath);

                arrowPen.StartCap = LineCap.Round;
                arrowPen.EndCap = LineCap.Round;
                arrowPen.LineJoin = LineJoin.Round;

                float ax0 = x + box * 0.28f;
                float ay0 = y + box * 0.72f;
                float ax1 = x + box * 0.72f;
                float ay1 = y + box * 0.28f;
                g.DrawLine(arrowPen, ax0, ay0, ax1, ay1);
                g.DrawLine(arrowPen, ax1 - box * 0.30f, ay1, ax1, ay1);
                g.DrawLine(arrowPen, ax1, ay1, ax1, ay1 + box * 0.30f);
            }
        }
    }

    // --- Windows 11 Fluent Vector Icons (in-memory, zero file I/O) ---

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
                Color.FromArgb(236, 174, 28),
                Color.FromArgb(202, 134, 14),
                LinearGradientMode.Vertical))
            {
                g.FillPath(backBrush, backPath);
            }

            // Subtle stepped Fluent front flap (Windows 11 Explorer silhouette).
            using (var flapPath = MakeFolderFrontPath(x, y, w, h))
            {
                RectangleF flapBounds = flapPath.GetBounds();
                using (var flapBrush = new LinearGradientBrush(
                    flapBounds,
                    Color.FromArgb(255, 218, 86),
                    Color.FromArgb(245, 178, 28),
                    LinearGradientMode.Vertical))
                {
                    flapBrush.WrapMode = WrapMode.TileFlipXY;
                    g.FillPath(flapBrush, flapPath);
                }

                // Soft Fluent top edge highlight without glossy glass sheen.
                using (var topHighlight = new Pen(Color.FromArgb(72, 255, 250, 224), 1f))
                {
                    GraphicsState clip = g.Save();
                    g.SetClip(flapPath);
                    g.DrawLine(topHighlight, x + 22f, y + 10.2f, x + w - 4f, y + 10.2f);
                    g.Restore(clip);
                }

                using (var seamPen = new Pen(Color.FromArgb(36, 128, 76, 4), 0.9f))
                    g.DrawPath(seamPen, flapPath);
            }
        }
        return bmp;
    }

    static Bitmap RenderFluentFileFallbackBitmap(string ext)
    {
        DocStyle style = GetDocStyle(ext);
        var bmp = new Bitmap(FileBitmapWidth, FileBitmapHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            float x = 2f;
            float y = 1f;
            float w = FileArtWidth;
            float h = FileArtHeight;
            float fold = 9.5f;

            Color pageTop = BlendColor(Color.FromArgb(251, 252, 255), style.Tint, 0.08f);
            Color pageBot = BlendColor(Color.FromArgb(232, 236, 244), style.Tint, 0.14f);
            Color borderCol = BlendColor(Color.FromArgb(182, 190, 204), style.AccentBottom, 0.25f);
            RectangleF pageBounds = new RectangleF(x, y, w, h);

            using (var pagePath = MakeFoldedPagePath(x, y, w, h, fold, 4f))
            using (var pageBrush = new LinearGradientBrush(pageBounds, pageTop, pageBot, LinearGradientMode.Vertical))
            using (var pageBorder = new Pen(borderCol, 0.9f))
            {
                g.FillPath(pageBrush, pagePath);
                g.DrawPath(pageBorder, pagePath);
            }

            // Clean Fluent corner fold.
            using (var flapPath = new GraphicsPath())
            {
                float fx = x + w - fold;
                flapPath.AddLine(fx, y, fx, y + fold - 2f);
                flapPath.AddBezier(fx, y + fold - 2f, fx, y + fold, fx, y + fold, fx + 2f, y + fold);
                flapPath.AddLine(fx + 2f, y + fold, x + w, y + fold);
                flapPath.CloseFigure();

                Color flapTop = BlendColor(Color.FromArgb(228, 234, 244), style.AccentTop, 0.22f);
                Color flapBot = BlendColor(Color.FromArgb(204, 212, 226), style.AccentBottom, 0.28f);
                using (var flapBrush = new LinearGradientBrush(new PointF(fx, y + fold), new PointF(x + w, y), flapTop, flapBot))
                using (var flapPen = new Pen(borderCol, 0.8f))
                {
                    g.FillPath(flapBrush, flapPath);
                    g.DrawPath(flapPen, flapPath);
                }
            }

            DrawFluentDocGlyph(g, x, y, w, h, style);
        }
        return bmp;
    }

    static void DrawFluentDocGlyph(Graphics g, float x, float y, float w, float h, DocStyle style)
    {
        Color primary = style.AccentBottom;
        Color secondary = BlendColor(style.AccentTop, Color.FromArgb(148, 158, 174), 0.30f);

        switch (style.Glyph)
        {
            case DocGlyphKind.Image:
                {
                    RectangleF frame = new RectangleF(x + 6.5f, y + 14.5f, w - 13f, 16f);
                    using (var framePath = MakeRoundedRect(frame, 2.5f))
                    using (var frameFill = new SolidBrush(BlendColor(Color.White, style.Tint, 0.35f)))
                    using (var framePen = new Pen(primary, 1.2f))
                    using (var sunBrush = new SolidBrush(BlendColor(style.AccentTop, Color.FromArgb(252, 206, 84), 0.45f)))
                    using (var mtnBrush = new SolidBrush(primary))
                    {
                        g.FillPath(frameFill, framePath);
                        GraphicsState clip = g.Save();
                        g.SetClip(framePath);
                        g.FillEllipse(sunBrush, frame.X + 3.2f, frame.Y + 2.6f, 3.6f, 3.6f);
                        PointF[] mtn = new PointF[]
                        {
                            new PointF(frame.X - 1f, frame.Bottom),
                            new PointF(frame.X + 6.5f, frame.Y + 7.5f),
                            new PointF(frame.X + 11.5f, frame.Y + 11.5f),
                            new PointF(frame.X + 16f, frame.Y + 6.5f),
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
                    RectangleF grid = new RectangleF(x + 6.5f, y + 14.5f, w - 13f, 15.5f);
                    using (var headerBrush = new SolidBrush(style.AccentTop))
                    using (var pen = new Pen(primary, 1.0f))
                    {
                        g.FillRectangle(headerBrush, grid.X, grid.Y, grid.Width, 4.2f);
                        g.DrawRectangle(pen, grid.X, grid.Y, grid.Width, grid.Height);
                        g.DrawLine(pen, grid.X, grid.Y + 4.8f, grid.Right, grid.Y + 4.8f);
                        g.DrawLine(pen, grid.X, grid.Y + 10f, grid.Right, grid.Y + 10f);
                        g.DrawLine(pen, grid.X + grid.Width * 0.44f, grid.Y, grid.X + grid.Width * 0.44f, grid.Bottom);
                        g.DrawLine(pen, grid.X + grid.Width * 0.72f, grid.Y, grid.X + grid.Width * 0.72f, grid.Bottom);
                    }
                    break;
                }
            case DocGlyphKind.Slide:
                {
                    float baseY = y + 30f;
                    using (var bar1 = new SolidBrush(secondary))
                    using (var bar2 = new SolidBrush(style.AccentTop))
                    using (var bar3 = new SolidBrush(primary))
                    using (var axis = new Pen(primary, 1.1f))
                    {
                        g.FillRectangle(bar1, x + 7.5f, baseY - 6f, 4.2f, 6f);
                        g.FillRectangle(bar2, x + 14.5f, baseY - 11f, 4.2f, 11f);
                        g.FillRectangle(bar3, x + 21.5f, baseY - 14f, 4.2f, 14f);
                        g.DrawLine(axis, x + 6f, baseY, x + w - 6f, baseY);
                    }
                    break;
                }
            case DocGlyphKind.Audio:
                {
                    float midY = y + 22.5f;
                    float[] heights = new float[] { 5f, 11f, 8f, 13f, 6f };
                    using (var pen = new Pen(primary, 1.9f))
                    {
                        pen.StartCap = pen.EndCap = LineCap.Round;
                        for (int i = 0; i < heights.Length; i++)
                        {
                            float bx = x + 8.5f + i * 4.3f;
                            float half = heights[i] * 0.5f;
                            g.DrawLine(pen, bx, midY - half, bx, midY + half);
                        }
                    }
                    break;
                }
            case DocGlyphKind.Video:
                {
                    float cx = x + w * 0.5f;
                    float cy = y + 22.5f;
                    float r = 9f;
                    using (var fill = new SolidBrush(primary))
                    using (var triBrush = new SolidBrush(Color.White))
                    {
                        g.FillEllipse(fill, cx - r, cy - r, r * 2f, r * 2f);
                        PointF[] tri = new PointF[]
                        {
                            new PointF(cx - 2.6f, cy - 4f),
                            new PointF(cx + 4.2f, cy),
                            new PointF(cx - 2.6f, cy + 4f)
                        };
                        g.FillPolygon(triBrush, tri);
                    }
                    break;
                }
            case DocGlyphKind.Archive:
                {
                    float cx = x + w * 0.5f;
                    using (var trackPen = new Pen(secondary, 1.2f))
                    using (var toothBrush = new SolidBrush(primary))
                    {
                        g.DrawLine(trackPen, cx, y + 11f, cx, y + 30f);
                        for (int i = 0; i < 5; i++)
                        {
                            float ty = y + 12.5f + i * 3.2f;
                            float tx = (i & 1) == 0 ? cx - 3.5f : cx + 0.6f;
                            g.FillRectangle(toothBrush, tx, ty, 2.9f, 1.9f);
                        }
                        using (var pullPath = MakeRoundedRect(new RectangleF(cx - 2.5f, y + 27.5f, 5f, 4.5f), 1.4f))
                            g.FillPath(toothBrush, pullPath);
                    }
                    break;
                }
            case DocGlyphKind.Code:
                {
                    using (var p1 = new Pen(primary, 1.7f))
                    using (var p2 = new Pen(secondary, 1.7f))
                    {
                        p1.StartCap = p1.EndCap = LineCap.Round;
                        p1.LineJoin = LineJoin.Round;
                        p2.StartCap = p2.EndCap = LineCap.Round;

                        float cy = y + 21f;
                        // < >
                        g.DrawLines(p1, new PointF[] {
                            new PointF(x + 12.5f, cy - 4.2f),
                            new PointF(x + 7.8f, cy),
                            new PointF(x + 12.5f, cy + 4.2f)
                        });
                        g.DrawLines(p1, new PointF[] {
                            new PointF(x + w - 12.5f, cy - 4.2f),
                            new PointF(x + w - 7.8f, cy),
                            new PointF(x + w - 12.5f, cy + 4.2f)
                        });
                        g.DrawLine(p2, x + w * 0.5f + 2f, cy - 5.5f, x + w * 0.5f - 2f, cy + 5.5f);
                        g.DrawLine(p2, x + 7.5f, y + 32f, x + w - 9f, y + 32f);
                    }
                    break;
                }
            case DocGlyphKind.Shortcut:
                {
                    RectangleF box = new RectangleF(x + 8.5f, y + 14.5f, 17f, 17f);
                    using (var boxPath = MakeRoundedRect(box, 3.5f))
                    using (var fill = new SolidBrush(BlendColor(Color.White, style.Tint, 0.35f)))
                    using (var border = new Pen(primary, 1.2f))
                    using (var arrowPen = new Pen(primary, 1.8f))
                    {
                        arrowPen.StartCap = arrowPen.EndCap = LineCap.Round;
                        arrowPen.LineJoin = LineJoin.Round;
                        g.FillPath(fill, boxPath);
                        g.DrawPath(border, boxPath);
                        g.DrawLine(arrowPen, box.X + 4.5f, box.Bottom - 4.5f, box.Right - 4.5f, box.Y + 4.5f);
                        g.DrawLine(arrowPen, box.Right - 9f, box.Y + 4.5f, box.Right - 4.5f, box.Y + 4.5f);
                        g.DrawLine(arrowPen, box.Right - 4.5f, box.Y + 4.5f, box.Right - 4.5f, box.Y + 9f);
                    }
                    break;
                }
            case DocGlyphKind.App:
                {
                    RectangleF win = new RectangleF(x + 7f, y + 14.5f, w - 14f, 16f);
                    using (var winPath = MakeRoundedRect(win, 3f))
                    using (var header = new SolidBrush(primary))
                    using (var border = new Pen(primary, 1.1f))
                    {
                        GraphicsState clip = g.Save();
                        g.SetClip(winPath);
                        g.FillRectangle(header, win.X, win.Y, win.Width, 4.8f);
                        g.Restore(clip);
                        g.DrawPath(border, winPath);
                    }
                    break;
                }
            default:
                {
                    using (var p1 = new Pen(primary, 1.8f))
                    using (var p2 = new Pen(secondary, 1.6f))
                    {
                        p1.StartCap = p1.EndCap = LineCap.Round;
                        p2.StartCap = p2.EndCap = LineCap.Round;
                        g.DrawLine(p1, x + 7f, y + 16f, x + w - 12f, y + 16f);
                        g.DrawLine(p2, x + 7f, y + 21.5f, x + w - 7f, y + 21.5f);
                        g.DrawLine(p2, x + 7f, y + 27f, x + w - 7f, y + 27f);
                        g.DrawLine(p2, x + 7f, y + 32.5f, x + w - 13f, y + 32.5f);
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
                return new DocStyle(Color.FromArgb(37, 138, 246), Color.FromArgb(18, 92, 204), Color.FromArgb(219, 234, 254), DocGlyphKind.Lines);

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
                return new DocStyle(Color.FromArgb(56, 189, 248), Color.FromArgb(2, 132, 199), Color.FromArgb(224, 242, 254), DocGlyphKind.Image);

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
                return new DocStyle(Color.FromArgb(100, 116, 139), Color.FromArgb(71, 85, 105), Color.FromArgb(226, 232, 240), DocGlyphKind.Lines);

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
        float rTop = 4.5f * 2f;
        float rBot = 5.5f * 2f;
        path.AddArc(x, y, rTop, rTop, 180f, 90f);
        path.AddLine(x + 4.5f, y, x + 17.5f, y);
        path.AddBezier(x + 17.5f, y, x + 20.5f, y, x + 22f, y + 5.5f, x + 25f, y + 5.5f);
        path.AddLine(x + 25f, y + 5.5f, x + w - 4.5f, y + 5.5f);
        path.AddArc(x + w - rTop, y + 5.5f, rTop, rTop, 270f, 90f);
        path.AddArc(x + w - rBot, y + h - rBot, rBot, rBot, 0f, 90f);
        path.AddArc(x, y + h - rBot, rBot, rBot, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    static GraphicsPath MakeFolderFrontPath(float x, float y, float w, float h)
    {
        var path = new GraphicsPath();
        float rBot = 5.5f * 2f;
        float rTop = 4f * 2f;
        float leftTop = y + 12.2f;
        float rightTop = y + 9.2f;
        path.AddArc(x, leftTop, rTop, rTop, 180f, 90f);
        path.AddLine(x + 4f, leftTop, x + 16.5f, leftTop);
        path.AddBezier(x + 16.5f, leftTop, x + 19.2f, leftTop, x + 21f, rightTop, x + 23.8f, rightTop);
        path.AddLine(x + 23.8f, rightTop, x + w - 4f, rightTop);
        path.AddArc(x + w - rTop, rightTop, rTop, rTop, 270f, 90f);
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
