using System;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed class Bank
{
    readonly DirectoryInfo root;
    readonly object index = new object();
    long lastTick;

    public Bank(string root)
    {
        this.root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), "."));
    }

    bool IsEntry(DirectoryInfo folder)
    {
        long tick;
        return folder != null && folder.Parent != null &&
            String.Equals(folder.Parent.FullName, root.FullName, StringComparison.OrdinalIgnoreCase) &&
            folder.Name.Length == 19 &&
            long.TryParse(folder.Name, NumberStyles.None, CultureInfo.InvariantCulture, out tick) &&
            (folder.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    public FileSystemInfo[] Load()
    {
        lock (index)
        {
            return root.GetDirectories().Where(IsEntry)
                .OrderByDescending(dir => dir.Name, StringComparer.Ordinal)
                .SelectMany(dir => dir.GetFileSystemInfos()).ToArray();
        }
    }

    static void CopyItem(FileSystemInfo source, string target)
    {
        if ((source.Attributes & FileAttributes.ReparsePoint) != 0)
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
                string destination;
                do
                {
                    lastTick = Math.Max(DateTime.UtcNow.Ticks, lastTick + 1);
                    destination = Path.Combine(root.FullName, lastTick.ToString("D19", CultureInfo.InvariantCulture));
                } while (Directory.Exists(destination));
                Directory.Move(staging.FullName, destination);
                string saved = Path.Combine(destination, source.Name);
                return source is DirectoryInfo ? (FileSystemInfo)new DirectoryInfo(saved) : new FileInfo(saved);
            }
        }
        catch
        {
            try
            {
                staging.Delete(true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Remove(FileSystemInfo item)
    {
        lock (index)
        {
            var folder = Directory.GetParent(item.FullName);
            if (!IsEntry(folder)) throw new InvalidOperationException("File is outside the bank.");
            if (item is DirectoryInfo) ((DirectoryInfo)item).Delete(true);
            else item.Delete();
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        }
    }
}

