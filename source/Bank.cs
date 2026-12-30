using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal sealed class Bank
{
    internal interface IPasteDataObject
    {
        bool GetDataPresent(string format, bool autoConvert);
        object GetData(string format, bool autoConvert);
    }

    internal sealed class PastePayload
    {
        public string[] Paths { get; private set; }
        public string Text { get; private set; }

        public PastePayload(string[] paths, string text)
        {
            Paths = paths;
            Text = text;
        }
    }

    public static readonly TimeSpan MinArchiveGrace = TimeSpan.FromHours(24);

    readonly DirectoryInfo root;
    readonly string archivePath;
    readonly object index = new object();
    long lastTick;
    string lastTextStamp;
    int lastTextSeq;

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

    string NextUniqueTextFileNameLocked()
    {
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in root.GetDirectories())
        {
            if (!IsEntry(dir)) continue;
            foreach (var item in dir.GetFileSystemInfos())
                existingNames.Add(item.Name);
        }

        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        if (!string.Equals(lastTextStamp, stamp, StringComparison.Ordinal))
        {
            lastTextStamp = stamp;
            lastTextSeq = 0;
        }

        int seq = lastTextSeq + 1;
        while (true)
        {
            string candidate = seq == 1
                ? "Text " + stamp + ".txt"
                : "Text " + stamp + " (" + seq.ToString(CultureInfo.InvariantCulture) + ").txt";
            if (!existingNames.Contains(candidate))
            {
                lastTextSeq = seq;
                return candidate;
            }
            seq++;
        }
    }

    public FileSystemInfo AddText(string text)
    {
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("Clipboard does not contain text.", "text");

        var staging = root.CreateSubdirectory("." + Guid.NewGuid().ToString("N"));
        string tempPath = Path.Combine(staging.FullName, "paste.tmp");
        try
        {
            File.WriteAllText(tempPath, text, new UTF8Encoding(false));
            lock (index)
            {
                string fileName = NextUniqueTextFileNameLocked();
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

    internal static PastePayload ExtractPastePayload(IPasteDataObject data)
    {
        if (data == null) return null;

        if (data.GetDataPresent("FileDrop", true))
        {
            object raw = data.GetData("FileDrop", true);
            var paths = ExtractDropPaths(raw);
            if (paths.Length > 0)
                return new PastePayload(paths, null);
        }

        string text = ExtractPlainText(data);
        if (!string.IsNullOrEmpty(text))
            return new PastePayload(null, text);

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
            try
            {
                return ExtractPastePayload(readDataObject());
            }
            catch (ExternalException)
            {
                if (attempt >= maxAttempts) throw;
                if (delayMs > 0) Thread.Sleep(delayMs);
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
