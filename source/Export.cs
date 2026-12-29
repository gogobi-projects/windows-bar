using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Accessibility;

internal static class Export
{
    const uint GA_ROOT = 2;
    const uint OBJID_CLIENT = 0xFFFFFFFC;
    const int ERROR_FILE_EXISTS = 80;
    const int ERROR_ALREADY_EXISTS = 183;

    static readonly int CurrentPid = Process.GetCurrentProcess().Id;
    static readonly Guid IID_IAccessible = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(
        IntPtr hwnd,
        uint idObject,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible ppvObject);

    static string GetClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    /// <summary>
    /// Verifies the cursor is over the actual Desktop shell background (not Explorer windows, other apps, or desktop icons/folders).
    /// </summary>
    public static bool IsDesktopBackground(Point screenPoint)
    {
        IntPtr hwnd = WindowFromPoint(new POINT { X = screenPoint.X, Y = screenPoint.Y });
        if (hwnd == IntPtr.Zero) return false;

        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        if (pid == (uint)CurrentPid) return false;

        if (!String.Equals(GetClass(hwnd), "SysListView32", StringComparison.OrdinalIgnoreCase))
            return false;

        IntPtr parent = GetParent(hwnd);
        if (!String.Equals(GetClass(parent), "SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase))
            return false;

        IntPtr host = GetParent(parent);
        string hostClass = GetClass(host);
        if (!String.Equals(hostClass, "Progman", StringComparison.OrdinalIgnoreCase) &&
            !String.Equals(hostClass, "WorkerW", StringComparison.OrdinalIgnoreCase))
            return false;

        // Ensure the top-level root is the desktop host rather than an Explorer CabinetWClass/ExploreWClass window.
        if (GetAncestor(hwnd, GA_ROOT) != host)
            return false;

        IAccessible acc = null;
        try
        {
            Guid iid = IID_IAccessible;
            int hr = AccessibleObjectFromWindow(hwnd, OBJID_CLIENT, ref iid, out acc);
            if (hr != 0 || acc == null) return false;

            object hit = acc.accHitTest(screenPoint.X, screenPoint.Y);
            return hit is int && (int)hit == 0;
        }
        catch (COMException) { return false; }
        catch (InvalidCastException) { return false; }
        finally
        {
            if (acc != null && Marshal.IsComObject(acc))
                Marshal.ReleaseComObject(acc);
        }
    }

    /// <summary>
    /// Builds a duplicate-safe name using Windows-style " (2)", " (3)" suffixes while preserving file extensions and whole folder names.
    /// </summary>
    public static string BuildUniqueName(string name, bool isDirectory, int index)
    {
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("Name cannot be empty.", "name");
        if (index <= 1) return name;

        string suffix = " (" + index + ")";
        if (isDirectory) return name + suffix;

        string ext = Path.GetExtension(name);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) return name + suffix;
        return stem + suffix + ext;
    }

    static bool IsNameCollision(IOException ex, string candidatePath)
    {
        if (File.Exists(candidatePath) || Directory.Exists(candidatePath)) return true;
        int code = Marshal.GetHRForException(ex) & 0xFFFF;
        return code == ERROR_FILE_EXISTS || code == ERROR_ALREADY_EXISTS;
    }

    /// <summary>
    /// Performs a staged copy into a hidden folder inside targetDirectory followed by an atomic unique rename, never overwriting or merging.
    /// </summary>
    public static string CopyUniqueAtomic(FileSystemInfo source, string targetDirectory)
    {
        if (source == null) throw new ArgumentNullException("source");
        source.Refresh();
        if (!source.Exists) throw new FileNotFoundException("Source item no longer exists.", source.FullName);
        if (string.IsNullOrEmpty(targetDirectory) || !Directory.Exists(targetDirectory))
            throw new DirectoryNotFoundException("Destination directory does not exist: " + targetDirectory);

        bool isDir = source is DirectoryInfo;
        string stageDir = Path.Combine(targetDirectory, ".filebank-stage-" + Guid.NewGuid().ToString("N"));
        var stageInfo = Directory.CreateDirectory(stageDir);
        try
        {
            stageInfo.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        string stagedItem = Path.Combine(stageDir, source.Name);
        try
        {
            Bank.CopyItem(source, stagedItem);
            for (int n = 1; ; n++)
            {
                string candidate = Path.Combine(targetDirectory, BuildUniqueName(source.Name, isDir, n));
                if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
                try
                {
                    if (isDir) Directory.Move(stagedItem, candidate);
                    else File.Move(stagedItem, candidate);
                    return candidate;
                }
                catch (IOException ex)
                {
                    if (IsNameCollision(ex, candidate)) continue;
                    throw;
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
