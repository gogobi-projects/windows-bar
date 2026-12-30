using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

sealed partial class Shelf
{
    const int MusicCompactArtSize = 12;
    const int MusicExpandedArtSize = 54;

    static readonly Color MusicCardBorderColor = Color.FromArgb(26, 255, 255, 255);
    static readonly Color MusicArtFallbackBg = Color.FromArgb(22, 22, 26);
    static readonly Color MusicArtBorderColor = Color.FromArgb(38, 255, 255, 255);
    static readonly Color MusicTitleColor = Color.FromArgb(248, 248, 250);
    static readonly Color MusicArtistColor = Color.FromArgb(148, 148, 156);
    static readonly Color MusicTrackBgColor = Color.FromArgb(52, 255, 255, 255);
    static readonly Color MusicTrackHoverBgColor = Color.FromArgb(74, 255, 255, 255);
    static readonly Color MusicTrackFillColor = Color.FromArgb(242, 242, 246);
    static readonly Color MusicControlEnabledColor = Color.FromArgb(242, 242, 246);
    static readonly Color MusicControlDisabledColor = Color.FromArgb(72, 255, 255, 255);
    static readonly Color MusicControlHoverPillColor = Color.FromArgb(34, 255, 255, 255);
    static readonly Color MusicPlayPillColor = Color.FromArgb(20, 255, 255, 255);
    static readonly Color MusicPlayHoverPillColor = Color.FromArgb(44, 255, 255, 255);
    static readonly Color MusicDefaultEqTint = Color.FromArgb(250, 74, 92);

    WeakReference musicArtCacheSourceRef;
    int musicArtCacheW;
    int musicArtCacheH;
    Color musicCachedTint = MusicDefaultEqTint;
    Bitmap musicCompactArtCache;
    Bitmap musicExpandedArtCache;

    struct ExpandedMusicLayout
    {
        public RectangleF CardRect;
        public RectangleF ArtRect;
        public RectangleF TitleRect;
        public RectangleF ArtistRect;
        public RectangleF TrackRect;
        public RectangleF ProgressHitRect;
        public RectangleF PrevRect;
        public RectangleF ToggleRect;
        public RectangleF NextRect;
    }

    static ExpandedMusicLayout ComputeExpandedMusicLayout(Rectangle rect)
    {
        float x = rect.X;
        float y = rect.Y;
        float w = rect.Width;
        float h = rect.Height;
        float cx = x + w * 0.5f;

        const float cardInsetX = 4f;
        const float cardInsetY = 4f;
        const float artSize = 54f;
        const float trackW = 98f;
        const float ctrlRowY = 106f;
        const float ctrlH = 24f;

        var layout = new ExpandedMusicLayout();
        layout.CardRect = new RectangleF(x + cardInsetX, y + cardInsetY, Math.Max(1f, w - cardInsetX * 2f), Math.Max(1f, h - cardInsetY * 2f));
        layout.ArtRect = new RectangleF(cx - artSize * 0.5f, y + 9f, artSize, artSize);
        layout.TitleRect = new RectangleF(x + 8f, y + 67f, Math.Max(1f, w - 16f), 15f);
        layout.ArtistRect = new RectangleF(x + 8f, y + 82f, Math.Max(1f, w - 16f), 13f);
        layout.TrackRect = new RectangleF(cx - trackW * 0.5f, y + 100f, trackW, 3f);
        layout.ProgressHitRect = new RectangleF(cx - trackW * 0.5f - 4f, y + 95f, trackW + 8f, 13f);
        layout.PrevRect = new RectangleF(cx - 46f, y + ctrlRowY, 28f, ctrlH);
        layout.ToggleRect = new RectangleF(cx - 17f, y + ctrlRowY, 34f, ctrlH);
        layout.NextRect = new RectangleF(cx + 18f, y + ctrlRowY, 28f, ctrlH);
        return layout;
    }

    void DrawCompactMusic(Graphics g, Rectangle bounds, bool vertical)
    {
        if (g == null || !HasMusic || bounds.Width <= 0 || bounds.Height <= 0)
        {
            ClearMusicArtCache();
            return;
        }

        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            DrawCompactCenterGrip(g, bounds, vertical);

            const float artSize = MusicCompactArtSize;
            const float endOffset = 15f;

            RectangleF artRect = vertical
                ? new RectangleF(bounds.X + (bounds.Width - artSize) * 0.5f, bounds.Y + endOffset, artSize, artSize)
                : new RectangleF(bounds.X + endOffset, bounds.Y + (bounds.Height - artSize) * 0.5f, artSize, artSize);

            Bitmap artwork = music != null ? music.Artwork : null;
            EnsureMusicArtCache(artwork);
            DrawCachedOrFallbackArtwork(g, artRect, 3f, musicCompactArtCache, false);

            Color tint = artwork != null ? musicCachedTint : MusicDefaultEqTint;
            DrawCompactEqualizer(g, bounds, vertical, endOffset, tint, IsMusicPlaying);
        }
        finally
        {
            g.Restore(state);
        }
    }

    void DrawCompactCenterGrip(Graphics g, Rectangle bounds, bool vertical)
    {
        int alpha = dropping ? 255 : 145;
        float cx = bounds.X + bounds.Width * 0.5f;
        float cy = bounds.Y + bounds.Height * 0.5f;
        using (var pen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 3f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            if (vertical)
                g.DrawLine(pen, cx, cy - 18f, cx, cy + 18f);
            else
                g.DrawLine(pen, cx - 18f, cy, cx + 18f, cy);
        }
    }

    void DrawCompactEqualizer(Graphics g, Rectangle bounds, bool vertical, float endOffset, Color tint, bool playing)
    {
        int barCount = vertical ? 4 : 5;
        float barW = 2.0f;
        float gap = vertical ? 1.5f : 2.0f;
        float clusterW = barCount * barW + (barCount - 1) * gap;
        float maxH = 11f;
        float minH = 2.4f;

        float startX = vertical
            ? bounds.X + (bounds.Width - clusterW) * 0.5f
            : bounds.Right - endOffset - clusterW;
        float centerY = vertical
            ? bounds.Bottom - endOffset - 6.0f
            : bounds.Y + bounds.Height * 0.5f;

        double timeSec = playing ? (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency : 0.0;
        double beatEnv = playing ? (0.84 + 0.16 * Math.Sin(timeSec * 3.1)) : 1.0;

        float[] pausedLevels = new float[] { 0.20f, 0.36f, 0.26f, 0.40f, 0.18f };
        double[] freqs = new double[] { 6.2, 8.7, 7.4, 9.6, 5.8 };
        double[] phases = new double[] { 0.0, 1.35, 2.7, 0.65, 4.1 };
        float[] weights = new float[] { 0.78f, 0.96f, 1.00f, 0.92f, 0.74f };

        for (int i = 0; i < barCount; i++)
        {
            float level;
            if (playing)
            {
                double waveA = 0.5 + 0.5 * Math.Sin(timeSec * freqs[i] + phases[i]);
                double waveB = 0.5 + 0.5 * Math.Sin(timeSec * (freqs[i] * 1.63) - phases[i] * 0.7);
                double combined = 0.68 * waveA + 0.32 * waveB;
                level = (float)(0.22 + 0.78 * combined * beatEnv) * weights[i];
                if (level > 1f) level = 1f;
            }
            else
            {
                level = pausedLevels[i];
            }

            float h = minH + (maxH - minH) * level;
            float bx = startX + i * (barW + gap);
            float by = centerY - h * 0.5f;

            float boost = playing ? (0.08f + 0.22f * level) : 0f;
            Color barColor = BlendColor(tint, Color.White, boost);
            if (!playing)
                barColor = Color.FromArgb(190, barColor.R, barColor.G, barColor.B);

            using (var barPath = MakeRoundedRect(new RectangleF(bx, by, barW, h), barW * 0.5f))
            using (var barBrush = new SolidBrush(barColor))
            {
                g.FillPath(barBrush, barPath);
            }
        }
    }

    void DrawExpandedMusic(Graphics g, Rectangle rect)
    {
        if (g == null || rect.Width <= 0 || rect.Height <= 0)
            return;

        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            ExpandedMusicLayout layout = ComputeExpandedMusicLayout(rect);

            using (var cardPath = MakeRoundedRect(layout.CardRect, 14f))
            using (var cardBorder = new Pen(MusicCardBorderColor, 1f))
            {
                g.FillPath(Brushes.Black, cardPath);
                g.DrawPath(cardBorder, cardPath);
            }

            if (music == null || !music.Available)
            {
                ClearMusicArtCache();
                DrawCachedOrFallbackArtwork(g, layout.ArtRect, 10f, null, true);
                using (var titleFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var artistFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fmt = CreateSingleLineEllipsisFormat())
                using (var mutedBrush = new SolidBrush(MusicArtistColor))
                {
                    g.DrawString("Not Playing", titleFont, mutedBrush, layout.TitleRect, fmt);
                    g.DrawString("Apple Music", artistFont, mutedBrush, layout.ArtistRect, fmt);
                }
                return;
            }

            Point hoverPt = GetMusicHoverPoint();
            bool hasHover = rect.Contains(hoverPt);

            EnsureMusicArtCache(music.Artwork);
            DrawCachedOrFallbackArtwork(g, layout.ArtRect, 10f, musicExpandedArtCache, true);

            string title = string.IsNullOrWhiteSpace(music.Title) ? "Unknown Track" : music.Title.Trim();
            string artist = string.IsNullOrWhiteSpace(music.Artist) ? "Unknown Artist" : music.Artist.Trim();

            using (var titleFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var artistFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fmt = CreateSingleLineEllipsisFormat())
            using (var titleBrush = new SolidBrush(MusicTitleColor))
            using (var artistBrush = new SolidBrush(MusicArtistColor))
            {
                g.DrawString(title, titleFont, titleBrush, layout.TitleRect, fmt);
                g.DrawString(artist, artistFont, artistBrush, layout.ArtistRect, fmt);
            }

            bool hoverProgress = hasHover && music.CanSeek && music.Duration > 0.0 && layout.ProgressHitRect.Contains(hoverPt);
            DrawMusicProgressBar(g, layout.TrackRect, music.Position, music.Duration, hoverProgress);

            bool hoverPrev = hasHover && music.CanPrevious && layout.PrevRect.Contains(hoverPt);
            bool hoverToggle = hasHover && music.CanToggle && layout.ToggleRect.Contains(hoverPt);
            bool hoverNext = hasHover && music.CanNext && layout.NextRect.Contains(hoverPt);

            DrawSkipButton(g, layout.PrevRect, false, music.CanPrevious, hoverPrev);
            DrawToggleButton(g, layout.ToggleRect, music.Playing, music.CanToggle, hoverToggle);
            DrawSkipButton(g, layout.NextRect, true, music.CanNext, hoverNext);
        }
        finally
        {
            g.Restore(state);
        }
    }

    bool HandleMusicClick(Point point, Rectangle rect)
    {
        if (music == null || !music.Available || rect.IsEmpty || !rect.Contains(point))
            return false;

        ExpandedMusicLayout layout = ComputeExpandedMusicLayout(rect);

        if (layout.PrevRect.Contains(point))
        {
            if (music.CanPrevious) music.Previous();
            return true;
        }
        if (layout.ToggleRect.Contains(point))
        {
            if (music.CanToggle) music.Toggle();
            return true;
        }
        if (layout.NextRect.Contains(point))
        {
            if (music.CanNext) music.Next();
            return true;
        }
        if (layout.ProgressHitRect.Contains(point))
        {
            if (music.CanSeek && music.Duration > 0.0)
            {
                double ratio = (point.X - layout.TrackRect.Left) / Math.Max(1.0, layout.TrackRect.Width);
                if (ratio < 0.0) ratio = 0.0;
                else if (ratio > 1.0) ratio = 1.0;
                music.Seek(ratio * music.Duration);
            }
            return true;
        }

        return false;
    }

    Point GetMusicHoverPoint()
    {
        if (!IsHandleCreated || IsDisposed)
            return new Point(-10000, -10000);
        return PointToClient(CurrentCursorPosition());
    }

    static StringFormat CreateSingleLineEllipsisFormat()
    {
        return new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
    }

    static void DrawCachedOrFallbackArtwork(Graphics g, RectangleF artRect, float radius, Bitmap cachedArt, bool largeNoteFallback)
    {
        if (cachedArt != null)
        {
            g.DrawImage(
                cachedArt,
                artRect,
                new RectangleF(0f, 0f, cachedArt.Width, cachedArt.Height),
                GraphicsUnit.Pixel);
            return;
        }

        using (var artPath = MakeRoundedRect(artRect, radius))
        using (var fallbackBrush = new SolidBrush(MusicArtFallbackBg))
        using (var rimPen = new Pen(MusicArtBorderColor, 1f))
        {
            g.FillPath(fallbackBrush, artPath);
            DrawMusicNotePlaceholder(g, artRect, largeNoteFallback);
            g.DrawPath(rimPen, artPath);
        }
    }

    void ClearMusicArtCache()
    {
        musicArtCacheSourceRef = null;
        musicArtCacheW = 0;
        musicArtCacheH = 0;
        musicCachedTint = MusicDefaultEqTint;
        if (musicCompactArtCache != null)
        {
            musicCompactArtCache.Dispose();
            musicCompactArtCache = null;
        }
        if (musicExpandedArtCache != null)
        {
            musicExpandedArtCache.Dispose();
            musicExpandedArtCache = null;
        }
    }

    void EnsureMusicArtCache(Bitmap artwork)
    {
        if (artwork == null || artwork.Width <= 0 || artwork.Height <= 0)
        {
            ClearMusicArtCache();
            return;
        }

        if (musicArtCacheSourceRef != null &&
            object.ReferenceEquals(musicArtCacheSourceRef.Target, artwork) &&
            musicArtCacheW == artwork.Width &&
            musicArtCacheH == artwork.Height &&
            musicCompactArtCache != null &&
            musicExpandedArtCache != null)
        {
            return;
        }

        ClearMusicArtCache();

        using (Bitmap expandedScaled = BuildCenterCroppedOpaqueBitmap(artwork, MusicExpandedArtSize))
        {
            musicExpandedArtCache = BuildRoundedThumbFromScaled(expandedScaled, MusicExpandedArtSize, 10f);
            musicCachedTint = ExtractCoverAccentColor(expandedScaled);

            using (Bitmap compactScaled = BuildCenterCroppedOpaqueBitmap(expandedScaled, MusicCompactArtSize))
            {
                musicCompactArtCache = BuildRoundedThumbFromScaled(compactScaled, MusicCompactArtSize, 3f);
            }
        }

        musicArtCacheSourceRef = new WeakReference(artwork);
        musicArtCacheW = artwork.Width;
        musicArtCacheH = artwork.Height;
    }

    static Bitmap BuildCenterCroppedOpaqueBitmap(Bitmap src, int size)
    {
        Rectangle crop = ComputeCenterCropSrcRect(src.Width, src.Height);
        if (Math.Max(crop.Width, crop.Height) > size * 4)
        {
            int midSize = size * 4;
            using (var mid = new Bitmap(midSize, midSize, PixelFormat.Format32bppPArgb))
            {
                using (var mg = Graphics.FromImage(mid))
                {
                    mg.CompositingMode = CompositingMode.SourceCopy;
                    mg.Clear(Color.Black);
                    mg.CompositingMode = CompositingMode.SourceOver;
                    mg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    mg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    mg.DrawImage(src, new Rectangle(0, 0, midSize, midSize), crop, GraphicsUnit.Pixel);
                }
                return ScaleOpaqueSquare(mid, new Rectangle(0, 0, midSize, midSize), size);
            }
        }
        return ScaleOpaqueSquare(src, crop, size);
    }

    static Bitmap ScaleOpaqueSquare(Bitmap src, Rectangle srcRect, int size)
    {
        var scaled = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Black);
            g.CompositingMode = CompositingMode.SourceOver;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, size, size), srcRect, GraphicsUnit.Pixel);
        }
        return scaled;
    }

    static Bitmap BuildRoundedThumbFromScaled(Bitmap scaledOpaque, int size, float radius)
    {
        var rounded = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(rounded))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            RectangleF rect = new RectangleF(0f, 0f, size, size);
            using (var path = MakeRoundedRect(rect, radius))
            using (var brush = new TextureBrush(scaledOpaque, WrapMode.Clamp))
            using (var rimPen = new Pen(MusicArtBorderColor, 1f))
            {
                g.FillPath(brush, path);
                g.DrawPath(rimPen, path);
            }
        }
        return rounded;
    }

    static Rectangle ComputeCenterCropSrcRect(int width, int height)
    {
        int side = Math.Min(width, height);
        int sx = (width - side) / 2;
        int sy = (height - side) / 2;
        return new Rectangle(sx, sy, side, side);
    }

    static void DrawMusicNotePlaceholder(Graphics g, RectangleF artRect, bool large)
    {
        float cx = artRect.X + artRect.Width * 0.5f;
        float cy = artRect.Y + artRect.Height * 0.5f;
        float s = large ? 1.0f : 0.42f;
        Color noteColor = Color.FromArgb(145, 255, 255, 255);

        using (var brush = new SolidBrush(noteColor))
        using (var stemPen = new Pen(noteColor, Math.Max(1.2f, 2.0f * s)))
        {
            stemPen.StartCap = LineCap.Round;
            stemPen.EndCap = LineCap.Round;

            float headW = 6.2f * s;
            float headH = 4.6f * s;
            g.FillEllipse(brush, cx - 7.0f * s, cy + 3.0f * s, headW, headH);
            g.FillEllipse(brush, cx + 1.8f * s, cy + 1.4f * s, headW, headH);

            float sx1 = cx - 1.6f * s;
            float sx2 = cx + 7.2f * s;
            g.DrawLine(stemPen, sx1, cy + 5.0f * s, sx1, cy - 6.2f * s);
            g.DrawLine(stemPen, sx2, cy + 3.4f * s, sx2, cy - 7.8f * s);
            using (var beamPen = new Pen(noteColor, Math.Max(1.6f, 3.0f * s)))
            {
                beamPen.StartCap = LineCap.Round;
                beamPen.EndCap = LineCap.Round;
                g.DrawLine(beamPen, sx1, cy - 6.2f * s, sx2, cy - 7.8f * s);
            }
        }
    }

    static void DrawMusicProgressBar(Graphics g, RectangleF trackRect, double position, double duration, bool hovered)
    {
        float barH = hovered ? 4.2f : trackRect.Height;
        float barY = trackRect.Y + (trackRect.Height - barH) * 0.5f;
        RectangleF bar = new RectangleF(trackRect.X, barY, trackRect.Width, barH);
        float radius = barH * 0.5f;

        using (var bgPath = MakeRoundedRect(bar, radius))
        using (var bgBrush = new SolidBrush(hovered ? MusicTrackHoverBgColor : MusicTrackBgColor))
        {
            g.FillPath(bgBrush, bgPath);
        }

        double ratio = duration > 0.0 ? position / duration : 0.0;
        if (ratio < 0.0) ratio = 0.0;
        else if (ratio > 1.0) ratio = 1.0;

        float fillW = (float)(bar.Width * ratio);
        if (fillW >= barH)
        {
            RectangleF fillRect = new RectangleF(bar.X, bar.Y, fillW, barH);
            using (var fillPath = MakeRoundedRect(fillRect, radius))
            using (var fillBrush = new SolidBrush(MusicTrackFillColor))
            {
                g.FillPath(fillBrush, fillPath);
            }
        }
        else if (fillW > 0.5f)
        {
            using (var fillBrush = new SolidBrush(MusicTrackFillColor))
                g.FillEllipse(fillBrush, bar.X, bar.Y, barH, barH);
        }

        if (hovered && duration > 0.0)
        {
            const float knobD = 7.4f;
            float kx = bar.X + fillW - knobD * 0.5f;
            if (kx < bar.X) kx = bar.X;
            else if (kx > bar.Right - knobD) kx = bar.Right - knobD;
            float ky = bar.Y + (barH - knobD) * 0.5f;
            using (var knobBrush = new SolidBrush(Color.White))
                g.FillEllipse(knobBrush, kx, ky, knobD, knobD);
        }
    }

    static void DrawSkipButton(Graphics g, RectangleF hitRect, bool next, bool enabled, bool hovered)
    {
        if (hovered)
            DrawControlHoverBackdrop(g, hitRect, false);

        Color col = enabled ? (hovered ? Color.White : MusicControlEnabledColor) : MusicControlDisabledColor;
        float cx = hitRect.X + hitRect.Width * 0.5f;
        float cy = hitRect.Y + hitRect.Height * 0.5f;
        float dir = next ? 1f : -1f;
        float barX = next ? (cx + 3.4f) : (cx - 5.2f);

        using (var brush = new SolidBrush(col))
        using (var pen = new Pen(col, 0.9f) { LineJoin = LineJoin.Round })
        {
            PointF[] tri = new PointF[]
            {
                new PointF(cx + 2.6f * dir, cy),
                new PointF(cx - 4.8f * dir, cy - 4.3f),
                new PointF(cx - 4.8f * dir, cy + 4.3f)
            };
            g.FillPolygon(brush, tri);
            g.DrawPolygon(pen, tri);

            using (var barPath = MakeRoundedRect(new RectangleF(barX, cy - 4.5f, 1.8f, 9.0f), 0.8f))
                g.FillPath(brush, barPath);
        }
    }

    static void DrawToggleButton(Graphics g, RectangleF hitRect, bool playing, bool enabled, bool hovered)
    {
        DrawControlHoverBackdrop(g, hitRect, true, hovered, enabled);

        Color col = enabled ? (hovered ? Color.White : MusicControlEnabledColor) : MusicControlDisabledColor;
        float cx = hitRect.X + hitRect.Width * 0.5f;
        float cy = hitRect.Y + hitRect.Height * 0.5f;

        using (var brush = new SolidBrush(col))
        {
            if (playing)
            {
                using (var leftBar = MakeRoundedRect(new RectangleF(cx - 4.4f, cy - 5.2f, 3.0f, 10.4f), 1.0f))
                using (var rightBar = MakeRoundedRect(new RectangleF(cx + 1.4f, cy - 5.2f, 3.0f, 10.4f), 1.0f))
                {
                    g.FillPath(brush, leftBar);
                    g.FillPath(brush, rightBar);
                }
            }
            else
            {
                using (var pen = new Pen(col, 1.1f) { LineJoin = LineJoin.Round })
                {
                    PointF[] tri = new PointF[]
                    {
                        new PointF(cx - 3.2f, cy - 5.0f),
                        new PointF(cx + 5.2f, cy),
                        new PointF(cx - 3.2f, cy + 5.0f)
                    };
                    g.FillPolygon(brush, tri);
                    g.DrawPolygon(pen, tri);
                }
            }
        }
    }

    static void DrawControlHoverBackdrop(Graphics g, RectangleF hitRect, bool primary, bool hovered = true, bool enabled = true)
    {
        if (!enabled) return;
        float cx = hitRect.X + hitRect.Width * 0.5f;
        float cy = hitRect.Y + hitRect.Height * 0.5f;
        float d = primary ? 24f : 22f;
        Color pillColor = primary
            ? (hovered ? MusicPlayHoverPillColor : MusicPlayPillColor)
            : MusicControlHoverPillColor;

        using (var pillBrush = new SolidBrush(pillColor))
            g.FillEllipse(pillBrush, cx - d * 0.5f, cy - d * 0.5f, d, d);
    }

    static Color ExtractCoverAccentColor(Bitmap artwork)
    {
        const int grid = 7;
        int w = artwork.Width;
        int h = artwork.Height;
        double sumR = 0.0, sumG = 0.0, sumB = 0.0, sumW = 0.0;

        for (int gy = 0; gy < grid; gy++)
        {
            int py = (int)Math.Round((0.12 + 0.76 * gy / (grid - 1)) * (h - 1));
            if (py < 0) py = 0;
            if (py >= h) py = h - 1;

            for (int gx = 0; gx < grid; gx++)
            {
                int px = (int)Math.Round((0.12 + 0.76 * gx / (grid - 1)) * (w - 1));
                if (px < 0) px = 0;
                if (px >= w) px = w - 1;

                Color c = artwork.GetPixel(px, py);
                if (c.A < 32) continue;

                float r = c.R / 255f;
                float g = c.G / 255f;
                float b = c.B / 255f;
                float max = Math.Max(r, Math.Max(g, b));
                float min = Math.Min(r, Math.Min(g, b));
                float delta = max - min;
                float luma = 0.299f * r + 0.587f * g + 0.114f * b;

                if (luma < 0.08f || luma > 0.96f) continue;

                float sat = max > 0.001f ? delta / max : 0f;
                float weight = (0.15f + sat * sat * 2.4f) * (1.0f - Math.Abs(luma - 0.55f) * 0.65f);
                sumR += c.R * weight;
                sumG += c.G * weight;
                sumB += c.B * weight;
                sumW += weight;
            }
        }

        if (sumW <= 0.001)
            return MusicDefaultEqTint;

        Color avg = Color.FromArgb(
            Math.Max(0, Math.Min(255, (int)Math.Round(sumR / sumW))),
            Math.Max(0, Math.Min(255, (int)Math.Round(sumG / sumW))),
            Math.Max(0, Math.Min(255, (int)Math.Round(sumB / sumW))));

        float hue, satHsl, lightHsl;
        RgbToHsl(avg, out hue, out satHsl, out lightHsl);
        if (satHsl < 0.12f)
            return Color.FromArgb(228, 228, 236);

        float targetSat = Math.Max(0.62f, Math.Min(0.92f, satHsl * 1.15f));
        float targetLight = Math.Max(0.58f, Math.Min(0.72f, lightHsl < 0.5f ? 0.62f : lightHsl));
        return ColorFromHsl(hue, targetSat, targetLight);
    }

    static void RgbToHsl(Color c, out float hue, out float sat, out float light)
    {
        float r = c.R / 255f;
        float g = c.G / 255f;
        float b = c.B / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        light = (max + min) * 0.5f;

        if (Math.Abs(max - min) < 0.0001f)
        {
            hue = 0f;
            sat = 0f;
            return;
        }

        float d = max - min;
        sat = light > 0.5f ? d / (2f - max - min) : d / (max + min);
        if (max == r)
            hue = ((g - b) / d + (g < b ? 6f : 0f)) * 60f;
        else if (max == g)
            hue = ((b - r) / d + 2f) * 60f;
        else
            hue = ((r - g) / d + 4f) * 60f;
    }
}
