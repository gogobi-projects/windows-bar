using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal sealed class Bank
{
    internal const int MaxClipboardImageBytes = 64 * 1024 * 1024;
    internal const int MaxImageDimension = 16384;
    internal const long MaxImagePixels = 64L * 1024 * 1024;
    internal const string NoteExtension = ".fbnote";
    static readonly byte[] PngSignature = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    internal interface IPasteDataObject
    {
        bool GetDataPresent(string format, bool autoConvert);
        object GetData(string format, bool autoConvert);
    }

    internal sealed class PastePayload
    {
        public string[] Paths { get; private set; }
        public byte[] PngBytes { get; private set; }
        public string Text { get; private set; }

        public PastePayload(string[] paths, string text)
            : this(paths, null, text)
        {
        }

        public PastePayload(string[] paths, byte[] pngBytes, string text)
        {
            Paths = paths;
            PngBytes = pngBytes;
            Text = text;
        }
    }

    sealed class StampSequence
    {
        public string LastStamp;
        public int LastSeq;
    }

    public static readonly TimeSpan MinArchiveGrace = TimeSpan.FromHours(24);

    readonly DirectoryInfo root;
    readonly string archivePath;
    readonly object index = new object();
    long lastTick;
    readonly StampSequence textSequence = new StampSequence();
    readonly StampSequence imageSequence = new StampSequence();

    public Bank(string root)
    {
        this.root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), "."));
        archivePath = Path.Combine(this.root.FullName, ".archive");
    }

    static bool IsValidEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length != 19) return false;
        for (int i = 0; i < 19; i++)
        {
            char c = name[i];
            if (c < '0' || c > '9') return false;
        }
        long tick;
        return long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out tick);
    }

    static bool IsReparsePoint(FileSystemInfo info)
    {
        return info != null && (info.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    static bool IsEntryIn(DirectoryInfo folder, DirectoryInfo container)
    {
        return folder != null && folder.Parent != null &&
            String.Equals(folder.Parent.FullName, container.FullName, StringComparison.OrdinalIgnoreCase) &&
            IsValidEntryName(folder.Name) &&
            !IsReparsePoint(folder);
    }

    bool IsEntry(DirectoryInfo folder)
    {
        return IsEntryIn(folder, root);
    }

    static bool IsValidMarker(FileInfo marker)
    {
        return marker != null && marker.Exists && IsValidEntryName(marker.Name) && !IsReparsePoint(marker);
    }

    FileInfo[] GetValidArchiveMarkersLocked()
    {
        if (!Directory.Exists(archivePath)) return new FileInfo[0];
        var archiveDir = new DirectoryInfo(archivePath);
        if (IsReparsePoint(archiveDir)) return new FileInfo[0];
        return archiveDir.GetFiles()
            .Where(IsValidMarker)
            .OrderByDescending(m => m.LastWriteTimeUtc)
            .ThenByDescending(m => m.Name, StringComparer.Ordinal)
            .ToArray();
    }

    HashSet<string> GetArchivedEntryNamesLocked()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var marker in GetValidArchiveMarkersLocked())
            names.Add(marker.Name);
        return names;
    }

    bool IsArchivedLocked(string entryName)
    {
        if (!IsValidEntryName(entryName) || !Directory.Exists(archivePath)) return false;
        var archiveDir = new DirectoryInfo(archivePath);
        if (IsReparsePoint(archiveDir)) return false;
        var marker = new FileInfo(Path.Combine(archivePath, entryName));
        return IsValidMarker(marker);
    }

    static bool HasReparsePointInTree(DirectoryInfo dir)
    {
        if (dir == null || !dir.Exists || IsReparsePoint(dir)) return true;
        foreach (var file in dir.EnumerateFiles())
            if (IsReparsePoint(file)) return true;
        foreach (var sub in dir.EnumerateDirectories())
            if (HasReparsePointInTree(sub)) return true;
        return false;
    }

    static void EnsureHiddenDirectory(string path)
    {
        var info = Directory.CreateDirectory(path);
        if (IsReparsePoint(info))
            throw new IOException("Cannot use a reparse point directory: " + path);
        try
        {
            if ((info.Attributes & FileAttributes.Hidden) == 0)
                info.Attributes |= FileAttributes.Hidden;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    string NextEntryPath(string containerPath)
    {
        string destination;
        do
        {
            lastTick = Math.Max(DateTime.UtcNow.Ticks, lastTick + 1);
            destination = Path.Combine(containerPath, lastTick.ToString("D19", CultureInfo.InvariantCulture));
        } while (Directory.Exists(destination));
        return destination;
    }

    public FileSystemInfo[] Load()
    {
        lock (index)
        {
            var archived = GetArchivedEntryNamesLocked();
            return root.GetDirectories()
                .Where(dir => IsEntry(dir) && !archived.Contains(dir.Name))
                .OrderByDescending(dir => dir.Name, StringComparer.Ordinal)
                .SelectMany(dir => dir.GetFileSystemInfos())
                .ToArray();
        }
    }

    internal static void CopyItem(FileSystemInfo source, string target)
    {
        if (IsReparsePoint(source))
            throw new IOException("Cannot copy a link or reparse point: " + source.FullName);
        var directory = source as DirectoryInfo;
        if (directory == null)
        {
            File.Copy(source.FullName, target);
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (var child in directory.EnumerateFileSystemInfos())
            CopyItem(child, Path.Combine(target, child.Name));
        Directory.SetLastWriteTimeUtc(target, directory.LastWriteTimeUtc);
    }

    public FileSystemInfo Add(string path)
    {
        FileSystemInfo source = Directory.Exists(path)
            ? (FileSystemInfo)new DirectoryInfo(Path.Combine(Path.GetFullPath(path), "."))
            : new FileInfo(path);
        if (!source.Exists) throw new FileNotFoundException("Choose an existing file or folder.", path);
        if (source is DirectoryInfo)
        {
            if (((DirectoryInfo)source).Parent == null)
                throw new IOException("Choose a folder inside the drive.");
            for (var parent = root; parent != null; parent = parent.Parent)
                if (String.Equals(parent.FullName, source.FullName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("This folder contains the bank itself.");
        }
        var staging = root.CreateSubdirectory("." + Guid.NewGuid().ToString("N"));
        string copy = Path.Combine(staging.FullName, source.Name);
        try
        {
            CopyItem(source, copy);
            lock (index)
            {
                string destination = NextEntryPath(root.FullName);
                Directory.Move(staging.FullName, destination);
                string saved = Path.Combine(destination, source.Name);
                return source is DirectoryInfo ? (FileSystemInfo)new DirectoryInfo(saved) : new FileInfo(saved);
            }
        }
        catch
        {
            TryDeleteDirectory(staging.FullName);
            throw;
        }
    }

    string NextUniqueStampedFileNameLocked(string prefix, string extension, StampSequence sequence)
    {
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in root.GetDirectories())
        {
            if (!IsEntry(dir)) continue;
            foreach (var item in dir.GetFileSystemInfos())
                existingNames.Add(item.Name);
        }

        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        if (!string.Equals(sequence.LastStamp, stamp, StringComparison.Ordinal))
        {
            sequence.LastStamp = stamp;
            sequence.LastSeq = 0;
        }

        int seq = sequence.LastSeq + 1;
        while (true)
        {
            string candidate = seq == 1
                ? prefix + stamp + extension
                : prefix + stamp + " (" + seq.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            if (!existingNames.Contains(candidate))
            {
                sequence.LastSeq = seq;
                return candidate;
            }
            seq++;
        }
    }

    FileInfo AddGeneratedFile(byte[] content, string prefix, string extension, StampSequence sequence)
    {
        var staging = root.CreateSubdirectory("." + Guid.NewGuid().ToString("N"));
        string tempPath = Path.Combine(staging.FullName, "paste.tmp");
        try
        {
            File.WriteAllBytes(tempPath, content);
            lock (index)
            {
                string fileName = NextUniqueStampedFileNameLocked(prefix, extension, sequence);
                string stagedFile = Path.Combine(staging.FullName, fileName);
                File.Move(tempPath, stagedFile);
                string destination = NextEntryPath(root.FullName);
                Directory.Move(staging.FullName, destination);
                return new FileInfo(Path.Combine(destination, fileName));
            }
        }
        catch
        {
            TryDeleteDirectory(staging.FullName);
            throw;
        }
    }

    public FileSystemInfo AddText(string text)
    {
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("Clipboard does not contain text.", "text");
        return AddGeneratedFile(new UTF8Encoding(false).GetBytes(text), "Note ", NoteExtension, textSequence);
    }

    internal static bool IsNoteFile(FileSystemInfo item)
    {
        return item != null && !(item is DirectoryInfo) &&
            string.Equals(item.Extension, NoteExtension, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryReadNoteText(string path, out string text)
    {
        bool truncated;
        return TryReadNoteStream(path, 0, out text, out truncated);
    }

    internal static bool TryReadNoteTextPrefix(string path, int maxChars, out string text, out bool truncated)
    {
        if (maxChars <= 0)
        {
            text = string.Empty;
            truncated = false;
            return false;
        }
        return TryReadNoteStream(path, maxChars, out text, out truncated);
    }

    static bool TryReadNoteStream(string path, int maxChars, out string text, out bool truncated)
    {
        text = null;
        truncated = false;
        if (string.IsNullOrEmpty(path)) return false;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                return false;

            using (var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan))
            using (var sr = new StreamReader(fs, new UTF8Encoding(false, true), false, 1024))
            {
                if (maxChars <= 0)
                {
                    text = sr.ReadToEnd();
                    return true;
                }

                var buf = new char[maxChars + 1];
                int total = 0;
                while (total < buf.Length)
                {
                    int read = sr.Read(buf, total, buf.Length - total);
                    if (read <= 0) break;
                    total += read;
                }
                if (total > maxChars)
                {
                    truncated = true;
                    total = maxChars;
                    if (total > 0 && char.IsHighSurrogate(buf[total - 1]))
                        total--;
                }
                text = new string(buf, 0, total);
                return true;
            }
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.Security.SecurityException) { return false; }
    }

    public FileSystemInfo AddPng(byte[] pngBytes)
    {
        byte[] validated = ValidateAndTrimPngBytes(pngBytes);
        if (validated == null)
            throw new ArgumentException("Clipboard does not contain a valid PNG image.", "pngBytes");
        return AddGeneratedFile(validated, "Image ", ".png", imageSequence);
    }

    internal static PastePayload ExtractPastePayload(IPasteDataObject data)
    {
        if (data == null) return null;

        if (data.GetDataPresent("FileDrop", true))
        {
            object raw = data.GetData("FileDrop", true);
            var paths = ExtractDropPaths(raw);
            if (paths.Length > 0)
                return new PastePayload(paths, null, null);
        }

        byte[] pngBytes = ExtractImageAsPngBytes(data);
        if (pngBytes != null && pngBytes.Length > 0)
            return new PastePayload(null, pngBytes, null);

        string text = ExtractPlainText(data);
        if (!string.IsNullOrEmpty(text))
            return new PastePayload(null, null, text);

        return null;
    }

    static bool IsValidImageDimensions(int width, int height)
    {
        return width > 0 && height > 0 &&
            width <= MaxImageDimension && height <= MaxImageDimension &&
            (long)width * height <= MaxImagePixels;
    }

    static uint ReadBigEndianUInt32(byte[] data, int offset)
    {
        return ((uint)data[offset] << 24) |
            ((uint)data[offset + 1] << 16) |
            ((uint)data[offset + 2] << 8) |
            data[offset + 3];
    }

    static bool MatchesTag(byte[] data, int offset, byte a, byte b, byte c, byte d)
    {
        return data[offset] == a && data[offset + 1] == b && data[offset + 2] == c && data[offset + 3] == d;
    }

    internal static byte[] ValidateAndTrimPngBytes(byte[] raw)
    {
        if (raw == null || raw.Length < 45 || raw.Length > MaxClipboardImageBytes) return null;
        for (int i = 0; i < PngSignature.Length; i++)
        {
            if (raw[i] != PngSignature[i]) return null;
        }

        int offset = 8;
        if (offset + 25 > raw.Length) return null;
        uint ihdrLen = ReadBigEndianUInt32(raw, offset);
        if (ihdrLen != 13 || !MatchesTag(raw, offset + 4, (byte)'I', (byte)'H', (byte)'D', (byte)'R'))
            return null;
        if (raw[offset + 8] >= 0x80 || raw[offset + 12] >= 0x80) return null;
        int width = (int)ReadBigEndianUInt32(raw, offset + 8);
        int height = (int)ReadBigEndianUInt32(raw, offset + 12);
        if (!IsValidImageDimensions(width, height)) return null;

        bool sawIdat = false;
        int endLength = -1;
        while (offset + 12 <= raw.Length)
        {
            uint chunkLen = ReadBigEndianUInt32(raw, offset);
            if (chunkLen > MaxClipboardImageBytes) return null;
            long nextOffset = (long)offset + 12L + chunkLen;
            if (nextOffset > raw.Length) return null;

            if (MatchesTag(raw, offset + 4, (byte)'I', (byte)'D', (byte)'A', (byte)'T'))
            {
                if (chunkLen > 0) sawIdat = true;
            }
            else if (MatchesTag(raw, offset + 4, (byte)'I', (byte)'E', (byte)'N', (byte)'D'))
            {
                if (chunkLen != 0 || !sawIdat) return null;
                endLength = (int)nextOffset;
                break;
            }
            offset = (int)nextOffset;
        }

        if (endLength < 45) return null;
        var trimmed = new byte[endLength];
        Buffer.BlockCopy(raw, 0, trimmed, 0, endLength);

        try
        {
            using (var ms = new MemoryStream(trimmed, false))
            using (var img = Image.FromStream(ms, false, true))
            {
                if (!img.RawFormat.Equals(ImageFormat.Png)) return null;
                if (img.Width != width || img.Height != height) return null;
            }
            return trimmed;
        }
        catch (ArgumentException) { return null; }
        catch (ExternalException) { return null; }
        catch (OutOfMemoryException) { return null; }
        catch (IOException) { return null; }
    }

    static byte[] ReadStreamBounded(Stream stream, int maxBytes)
    {
        if (stream == null || !stream.CanRead) return null;
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining <= 0 || remaining > maxBytes) return null;
        }

        var buffer = new byte[81920];
        int initialCapacity = stream.CanSeek ? (int)(stream.Length - stream.Position) : 0;
        using (var ms = new MemoryStream(initialCapacity))
        {
            int total = 0;
            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                if (read > maxBytes - total) return null;
                ms.Write(buffer, 0, read);
                total += read;
            }
            return total > 0 ? ms.ToArray() : null;
        }
    }

    static byte[] ExtractRawBytes(object raw, int maxBytes)
    {
        if (raw == null) return null;
        var bytes = raw as byte[];
        if (bytes != null)
            return bytes.Length > 0 && bytes.Length <= maxBytes ? bytes : null;
        var stream = raw as Stream;
        if (stream != null)
        {
            try { return ReadStreamBounded(stream, maxBytes); }
            catch (IOException) { return null; }
            catch (ObjectDisposedException) { return null; }
            catch (NotSupportedException) { return null; }
        }
        return null;
    }

    static byte[] EncodeImageToPngBytes(Image image)
    {
        if (image == null) return null;
        try
        {
            if (!IsValidImageDimensions(image.Width, image.Height)) return null;
            using (var ms = new MemoryStream())
            {
                image.Save(ms, ImageFormat.Png);
                if (ms.Length <= 0 || ms.Length > MaxClipboardImageBytes) return null;
                return ms.ToArray();
            }
        }
        catch (ArgumentException) { return null; }
        catch (ExternalException) { return null; }
        catch (OutOfMemoryException) { return null; }
        catch (IOException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal static byte[] DecodeDibToPngBytes(byte[] dib)
    {
        if (dib == null || dib.Length < 16 || dib.Length > MaxClipboardImageBytes) return null;
        int biSize = BitConverter.ToInt32(dib, 0);
        int width;
        int height;
        long offset;

        if (biSize == 12)
        {
            width = BitConverter.ToUInt16(dib, 4);
            height = BitConverter.ToUInt16(dib, 6);
            ushort planes = BitConverter.ToUInt16(dib, 8);
            ushort bitCount = BitConverter.ToUInt16(dib, 10);
            if (planes != 1 || !IsValidImageDimensions(width, height)) return null;
            if (bitCount != 1 && bitCount != 4 && bitCount != 8 && bitCount != 24) return null;
            int paletteEntries = bitCount <= 8 ? (1 << bitCount) : 0;
            offset = 14L + 12L + paletteEntries * 3L;
        }
        else if (biSize >= 40 && biSize <= 256 && dib.Length >= biSize)
        {
            width = BitConverter.ToInt32(dib, 4);
            int rawHeight = BitConverter.ToInt32(dib, 8);
            height = rawHeight == int.MinValue ? 0 : Math.Abs(rawHeight);
            ushort planes = BitConverter.ToUInt16(dib, 12);
            ushort bitCount = BitConverter.ToUInt16(dib, 14);
            uint compression = BitConverter.ToUInt32(dib, 16);
            uint clrUsed = BitConverter.ToUInt32(dib, 32);
            if (planes != 1 || !IsValidImageDimensions(width, height)) return null;
            if (bitCount != 1 && bitCount != 4 && bitCount != 8 && bitCount != 16 && bitCount != 24 && bitCount != 32)
                return null;
            if (compression > 3) return null;
            long masksSize = (biSize == 40 && compression == 3) ? 12L : 0L;
            uint paletteEntries = bitCount <= 8
                ? (clrUsed > 0 ? Math.Min(clrUsed, 256u) : (1u << bitCount))
                : (clrUsed <= 256 ? clrUsed : 0u);
            offset = 14L + biSize + masksSize + paletteEntries * 4L;
        }
        else
        {
            return null;
        }

        if (dib.Length < offset - 14L) return null;
        long totalSize = 14L + dib.Length;
        if (totalSize > int.MaxValue || offset > int.MaxValue) return null;

        try
        {
            using (var bmpStream = new MemoryStream((int)totalSize))
            {
                bmpStream.WriteByte((byte)'B');
                bmpStream.WriteByte((byte)'M');
                bmpStream.Write(BitConverter.GetBytes((int)totalSize), 0, 4);
                bmpStream.Write(new byte[4], 0, 4);
                bmpStream.Write(BitConverter.GetBytes((int)offset), 0, 4);
                bmpStream.Write(dib, 0, dib.Length);
                bmpStream.Position = 0;

                using (var img = Image.FromStream(bmpStream, false, true))
                {
                    if (img.Width != width || img.Height != height) return null;
                    return EncodeImageToPngBytes(img);
                }
            }
        }
        catch (ArgumentException) { return null; }
        catch (ExternalException) { return null; }
        catch (OutOfMemoryException) { return null; }
        catch (IOException) { return null; }
    }

    static byte[] TryExtractPngFormat(IPasteDataObject data, string format)
    {
        if (!data.GetDataPresent(format, false)) return null;
        byte[] raw = ExtractRawBytes(data.GetData(format, false), MaxClipboardImageBytes);
        return ValidateAndTrimPngBytes(raw);
    }

    static byte[] ExtractImageAsPngBytes(IPasteDataObject data)
    {
        byte[] png = TryExtractPngFormat(data, "PNG");
        if (png != null) return png;

        png = TryExtractPngFormat(data, "image/png");
        if (png != null) return png;

        if (data.GetDataPresent("Bitmap", false))
        {
            var bmp = data.GetData("Bitmap", false) as Image;
            byte[] encoded = EncodeImageToPngBytes(bmp);
            if (encoded != null) return encoded;
        }

        if (data.GetDataPresent("DeviceIndependentBitmap", false))
        {
            object rawDib = data.GetData("DeviceIndependentBitmap", false);
            var dibImage = rawDib as Image;
            if (dibImage != null)
            {
                byte[] encoded = EncodeImageToPngBytes(dibImage);
                if (encoded != null) return encoded;
            }
            byte[] dibBytes = ExtractRawBytes(rawDib, MaxClipboardImageBytes);
            byte[] decoded = DecodeDibToPngBytes(dibBytes);
            if (decoded != null) return decoded;
        }

        return null;
    }

    static string[] ExtractDropPaths(object raw)
    {
        var list = new List<string>();
        var array = raw as string[];
        if (array != null)
        {
            for (int i = 0; i < array.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(array[i]))
                    list.Add(array[i]);
            }
            return list.ToArray();
        }

        var collection = raw as StringCollection;
        if (collection != null)
        {
            foreach (string item in collection)
            {
                if (!string.IsNullOrWhiteSpace(item))
                    list.Add(item);
            }
            return list.ToArray();
        }

        var enumerable = raw as IEnumerable<string>;
        if (enumerable != null)
        {
            foreach (string item in enumerable)
            {
                if (!string.IsNullOrWhiteSpace(item))
                    list.Add(item);
            }
        }
        return list.ToArray();
    }

    static string ExtractPlainText(IPasteDataObject data)
    {
        string text = null;
        if (data.GetDataPresent("UnicodeText", true))
            text = data.GetData("UnicodeText", true) as string;
        if (string.IsNullOrEmpty(text) && data.GetDataPresent("Text", true))
            text = data.GetData("Text", true) as string;
        return string.IsNullOrEmpty(text) ? null : text;
    }

    internal static PastePayload ReadPastePayloadWithRetry(Func<IPasteDataObject> readDataObject, int maxAttempts, int delayMs)
    {
        if (readDataObject == null) throw new ArgumentNullException("readDataObject");
        if (maxAttempts < 1) maxAttempts = 1;
        for (int attempt = 1; ; attempt++)
        {
            IPasteDataObject data = null;
            try
            {
                data = readDataObject();
                return ExtractPastePayload(data);
            }
            catch (ExternalException)
            {
                if (attempt >= maxAttempts) throw;
                if (delayMs > 0) Thread.Sleep(delayMs);
            }
            finally
            {
                var disposable = data as IDisposable;
                if (disposable != null) disposable.Dispose();
            }
        }
    }

    internal FileSystemInfo[] AddPaste(IPasteDataObject data)
    {
        var payload = ExtractPastePayload(data);
        if (payload == null) return new FileSystemInfo[0];
        if (payload.Paths != null && payload.Paths.Length > 0)
        {
            var added = new List<FileSystemInfo>(payload.Paths.Length);
            for (int i = 0; i < payload.Paths.Length; i++)
                added.Add(Add(payload.Paths[i]));
            return added.ToArray();
        }
        if (payload.PngBytes != null && payload.PngBytes.Length > 0)
            return new FileSystemInfo[] { AddPng(payload.PngBytes) };
        if (!string.IsNullOrEmpty(payload.Text))
            return new FileSystemInfo[] { AddText(payload.Text) };
        return new FileSystemInfo[0];
    }

    public void Remove(FileSystemInfo item)
    {
        lock (index)
        {
            var folder = item == null ? null : Directory.GetParent(item.FullName);
            if (!IsEntry(folder) || IsArchivedLocked(folder.Name))
                throw new InvalidOperationException("File is outside the bank.");
            if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot delete a reparse point: " + item.FullName);
            var dirItem = item as DirectoryInfo;
            if (dirItem != null)
            {
                if (HasReparsePointInTree(new DirectoryInfo(item.FullName)))
                    throw new IOException("Cannot delete a directory containing a reparse point: " + item.FullName);
                dirItem.Delete(true);
            }
            else
            {
                item.Delete();
            }
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        }
    }

    /// <summary>
    /// Marks an active bank entry as logically archived in place via a marker under Files/.archive/&lt;entryTick&gt;
    /// so its on-disk path remains stable for asynchronous drag-out reads.
    /// </summary>
    public FileSystemInfo Archive(FileSystemInfo item)
    {
        lock (index)
        {
            var folder = item == null ? null : Directory.GetParent(item.FullName);
            if (!IsEntry(folder)) throw new InvalidOperationException("File is outside the bank.");
            item.Refresh();
            if (!item.Exists) throw new FileNotFoundException("Bank item no longer exists.", item.FullName);

            EnsureHiddenDirectory(archivePath);
            string markerPath = Path.Combine(archivePath, folder.Name);
            if (File.Exists(markerPath))
                throw new InvalidOperationException("Item is already archived.");

            using (new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            DateTime now = DateTime.UtcNow;
            File.SetCreationTimeUtc(markerPath, now);
            File.SetLastWriteTimeUtc(markerPath, now);

            return item is DirectoryInfo ? (FileSystemInfo)new DirectoryInfo(item.FullName) : new FileInfo(item.FullName);
        }
    }

    public FileSystemInfo[] LoadArchived()
    {
        lock (index)
        {
            var markers = GetValidArchiveMarkersLocked();
            var items = new List<FileSystemInfo>();
            foreach (var marker in markers)
            {
                var entryDir = new DirectoryInfo(Path.Combine(root.FullName, marker.Name));
                if (entryDir.Exists && IsEntry(entryDir))
                    items.AddRange(entryDir.GetFileSystemInfos());
            }
            return items.ToArray();
        }
    }

    public FileSystemInfo Restore(FileSystemInfo archivedItem)
    {
        lock (index)
        {
            var folder = archivedItem == null ? null : Directory.GetParent(archivedItem.FullName);
            if (!IsEntry(folder) || !IsArchivedLocked(folder.Name))
                throw new InvalidOperationException("Item is outside the bank archive.");
            archivedItem.Refresh();
            if (!archivedItem.Exists)
                throw new FileNotFoundException("Archived item no longer exists.", archivedItem.FullName);

            File.Delete(Path.Combine(archivePath, folder.Name));
            return archivedItem is DirectoryInfo
                ? (FileSystemInfo)new DirectoryInfo(archivedItem.FullName)
                : new FileInfo(archivedItem.FullName);
        }
    }

    public void PurgeArchived(FileSystemInfo archivedItem)
    {
        lock (index)
        {
            var folder = archivedItem == null ? null : Directory.GetParent(archivedItem.FullName);
            if (!IsEntry(folder) || !IsArchivedLocked(folder.Name))
                throw new InvalidOperationException("Item is outside the bank archive.");
            if (folder.Exists && !TryDeleteDirectoryIfUnlocked(folder.FullName))
                throw new IOException("Archived item is currently in use: " + archivedItem.FullName);
            File.Delete(Path.Combine(archivePath, folder.Name));
        }
    }

    public int CleanupArchive(TimeSpan maxAge, int maxKeep)
    {
        return CleanupArchiveEntries(maxAge, maxKeep, true);
    }

    public int ClearArchive()
    {
        return CleanupArchiveEntries(TimeSpan.Zero, 0, false);
    }

    int CleanupArchiveEntries(TimeSpan maxAge, int maxKeep, bool enforceGrace)
    {
        if (maxKeep < 0) maxKeep = 0;
        TimeSpan effectiveMaxAge = enforceGrace && maxAge < MinArchiveGrace ? MinArchiveGrace : maxAge;
        DateTime now = DateTime.UtcNow;
        DateTime graceCutoff = now - MinArchiveGrace;
        DateTime ageCutoff = now - effectiveMaxAge;

        string[] candidates;
        lock (index)
        {
            var markers = GetValidArchiveMarkersLocked();
            var list = new List<string>(markers.Length);
            for (int i = 0; i < markers.Length; i++)
            {
                DateTime archivedUtc = markers[i].LastWriteTimeUtc;
                if (enforceGrace && archivedUtc > graceCutoff) continue;
                if (!enforceGrace || i >= maxKeep || archivedUtc <= ageCutoff)
                    list.Add(markers[i].Name);
            }
            candidates = list.ToArray();
        }

        int removed = 0;
        foreach (string entryName in candidates)
        {
            if (!IsValidEntryName(entryName)) continue;
            string entryPath = Path.Combine(root.FullName, entryName);
            if (Directory.Exists(entryPath))
            {
                var probeDir = new DirectoryInfo(entryPath);
                if (!IsEntry(probeDir) || !AreTreeFilesUnlocked(probeDir))
                    continue;
            }

            lock (index)
            {
                if (!Directory.Exists(archivePath)) continue;
                var archiveDir = new DirectoryInfo(archivePath);
                if (IsReparsePoint(archiveDir)) continue;

                string markerPath = Path.Combine(archivePath, entryName);
                var marker = new FileInfo(markerPath);
                if (!IsValidMarker(marker)) continue;
                if (enforceGrace && marker.LastWriteTimeUtc > DateTime.UtcNow - MinArchiveGrace) continue;

                var entryDir = new DirectoryInfo(entryPath);
                if (entryDir.Exists)
                {
                    if (!IsEntry(entryDir) || !TryDeleteDirectoryIfUnlocked(entryDir.FullName))
                        continue;
                }

                try
                {
                    marker.Delete();
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return removed;
    }

    public static bool TryDeleteDirectoryIfUnlocked(string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return true;
        try
        {
            var rootDir = new DirectoryInfo(dirPath);
            if (IsReparsePoint(rootDir)) return false;
            if (!AreTreeFilesUnlocked(rootDir)) return false;
            ClearReadOnlyAttributes(rootDir);
            Directory.Delete(dirPath, true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    static bool AreTreeFilesUnlocked(DirectoryInfo dir)
    {
        if (dir == null || !dir.Exists || IsReparsePoint(dir)) return false;
        foreach (var file in dir.EnumerateFiles())
        {
            if (IsReparsePoint(file)) return false;
            try
            {
                // Requesting FileShare.None fails if Explorer or another process holds an active read/write handle.
                using (new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        foreach (var sub in dir.EnumerateDirectories())
        {
            if (IsReparsePoint(sub) || !AreTreeFilesUnlocked(sub)) return false;
        }
        return true;
    }

    static void ClearReadOnlyAttributes(DirectoryInfo dir)
    {
        if (dir == null || !dir.Exists || IsReparsePoint(dir)) return;
        foreach (var file in dir.EnumerateFiles())
        {
            if (!IsReparsePoint(file) && (file.Attributes & FileAttributes.ReadOnly) != 0)
                file.Attributes &= ~FileAttributes.ReadOnly;
        }
        foreach (var sub in dir.EnumerateDirectories())
        {
            if (!IsReparsePoint(sub))
                ClearReadOnlyAttributes(sub);
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
