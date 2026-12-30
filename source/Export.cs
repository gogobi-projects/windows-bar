using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Accessibility;

internal static class Export
{
    const uint GA_ROOT = 2;
    const uint OBJID_CLIENT = 0xFFFFFFFC;
    const int ERROR_FILE_EXISTS = 80;
    const int ERROR_ALREADY_EXISTS = 183;

    const int SWC_DESKTOP = 8;
    const int SWFO_NEEDDISPATCH = 1;
    const uint SVGIO_ALLVIEW = 0;
    const uint SVSI_POSITIONITEM = 0x00000080;
    const uint SHGDN_FORPARSING = 0x8000;
    const uint SHCNE_CREATE = 0x00000002;
    const uint SHCNE_MKDIR = 0x00000008;
    const uint SHCNF_PATHW = 0x0005;
    const uint SHCNF_FLUSH = 0x1000;
    const uint FWF_AUTOARRANGE = 0x00000001;
    const uint FWF_SNAPTOGRID = 0x00000004;
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const int LVM_GETEXTENDEDLISTVIEWSTYLE = 0x1037;
    const long LVS_EX_SNAPTOGRID = 0x00080000;
    const int SM_CXICONSPACING = 38;
    const int SM_CYICONSPACING = 39;

    static readonly int CurrentPid = Process.GetCurrentProcess().Id;
    static readonly Guid IID_IAccessible = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
    static readonly Guid CLSID_ShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
    static readonly Guid IID_IShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");
    static readonly Guid IID_IShellFolder = new Guid("000214E6-0000-0000-C000-000000000046");
    static readonly int[] NotificationRetryDelaysMs = { 25, 40, 60, 80, 100, 125, 150, 200, 250, 300, 350, 400 };
    static readonly object PositionQueueLock = new object();
    static Task positionQueue = Task.FromResult(0);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct STRRET
    {
        public uint uType;
        public IntPtr pOleStr;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] rest;
    }

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IShellWindows
    {
        [DispId(0x60020000)] int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item([In] object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
        void Register([In, MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int plCookie);
        void RegisterPending(int lThreadId, [In] ref object pvarloc, [In] ref object pvarlocRoot, int swClass, out int plCookie);
        void Revoke(int lCookie);
        void OnNavigate(int lCookie, [In] ref object pvarloc);
        void OnActivated(int lCookie, bool fActive);
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In] ref object pvarloc, [In] ref object pvarlocRoot, int swClass, out int phwnd, int swfwOptions);
        void OnCreated(int lCookie, [In, MarshalAs(UnmanagedType.IUnknown)] object punk);
        void ProcessAttachDetach(bool fAttach);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
        [PreserveSig] int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
        [PreserveSig] int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
        [PreserveSig] int RemoveMenusSB(IntPtr hmenuShared);
        [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);
        [PreserveSig] int EnableModelessSB(bool fEnable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint wFlags);
        [PreserveSig] int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr lphwnd);
        [PreserveSig] int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView ppshv);
        [PreserveSig] int OnViewWindowActive(IntPtr pshv);
        [PreserveSig] int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIDList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [In] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [In] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, out STRRET pName);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint ViewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT ppt);
        [PreserveSig] int GetSpacing(ref POINT ppt);
        [PreserveSig] int GetDefaultSpacing(out POINT ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] POINT[] apt, uint dwFlags);
    }

    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView2
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint ViewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT ppt);
        [PreserveSig] int GetSpacing(ref POINT ppt);
        [PreserveSig] int GetDefaultSpacing(out POINT ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] POINT[] apt, uint dwFlags);
        [PreserveSig] int SetGroupBy(IntPtr key, bool fAscending);
        [PreserveSig] int GetGroupBy(IntPtr pkey, out bool pfAscending);
        [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr propvar);
        [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr ppropvar);
        [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
        [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
        [PreserveSig] int SetText(int iType, [MarshalAs(UnmanagedType.LPWStr)] string pwszText);
        [PreserveSig] int SetCurrentFolderFlags(uint dwMask, uint dwFlags);
        [PreserveSig] int GetCurrentFolderFlags(out uint pdwFlags);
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

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

    [DllImport("user32.dll")]
    static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(
        IntPtr hwnd,
        uint idObject,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible ppvObject);

    [DllImport("ole32.dll")]
    static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int StrRetToBuf(ref STRRET pstr, IntPtr pidl, StringBuilder pszBuf, uint cchBuf);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    static void ReleaseComObjectSafe(object obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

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
            ReleaseComObjectSafe(acc);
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

    /// <summary>
    /// Queues desktop icon positioning on a serialized background STA thread without blocking the UI thread.
    /// </summary>
    public static Task PositionDesktopItemAsync(string itemPath, Point screenPoint)
    {
        if (string.IsNullOrEmpty(itemPath)) return Task.FromResult(0);
        lock (PositionQueueLock)
        {
            Task previous = positionQueue;
            Task next = RunAfterOnStaAsync(previous, itemPath, screenPoint);
            positionQueue = next;
            return next;
        }
    }

    static async Task RunAfterOnStaAsync(Task previous, string itemPath, Point screenPoint)
    {
        try { await previous.ConfigureAwait(false); }
        catch { }

        var tcs = new TaskCompletionSource<int>();
        var thread = new Thread(delegate()
        {
            try
            {
                TryPositionDesktopItemCore(itemPath, screenPoint);
            }
            catch { }
            finally
            {
                tcs.TrySetResult(0);
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Positions a newly exported Desktop item near the drop point via IFolderView.SelectAndPositionItems on STA,
    /// respecting Auto Arrange, desktop grid alignment, multi-monitor negative origins, and existing icons.
    /// </summary>
    public static bool TryPositionDesktopItem(string itemPath, Point screenPoint)
    {
        if (string.IsNullOrEmpty(itemPath)) return false;
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return TryPositionDesktopItemCore(itemPath, screenPoint);

        bool result = false;
        var thread = new Thread(delegate()
        {
            try { result = TryPositionDesktopItemCore(itemPath, screenPoint); }
            catch { result = false; }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    static bool TryPositionDesktopItemCore(string itemPath, Point screenPoint)
    {
        bool isDir = Directory.Exists(itemPath);
        if (!isDir && !File.Exists(itemPath)) return false;

        uint notifyEvent = isDir ? SHCNE_MKDIR : SHCNE_CREATE;
        SHChangeNotify(notifyEvent, SHCNF_PATHW | SHCNF_FLUSH, itemPath, IntPtr.Zero);

        IShellWindows sw = null;
        object disp = null;
        IShellBrowser sb = null;
        IShellView sv = null;
        IShellFolder sf = null;
        IntPtr targetPidl = IntPtr.Zero;

        try
        {
            Type swType = Type.GetTypeFromCLSID(CLSID_ShellWindows);
            if (swType == null) return false;
            sw = (IShellWindows)Activator.CreateInstance(swType);

            object empty = null;
            int hwndDesktop;
            disp = sw.FindWindowSW(ref empty, ref empty, SWC_DESKTOP, out hwndDesktop, SWFO_NEEDDISPATCH);
            var sp = disp as IServiceProvider;
            if (sp == null) return false;

            Guid sid = SID_STopLevelBrowser;
            Guid iidSB = IID_IShellBrowser;
            IntPtr pSB;
            if (sp.QueryService(ref sid, ref iidSB, out pSB) != 0 || pSB == IntPtr.Zero) return false;
            try { sb = (IShellBrowser)Marshal.GetObjectForIUnknown(pSB); }
            finally { Marshal.Release(pSB); }

            if (sb.QueryActiveShellView(out sv) != 0 || sv == null) return false;
            var fv = sv as IFolderView;
            if (fv == null) return false;

            IntPtr hwndView;
            if (sv.GetWindow(out hwndView) != 0 || hwndView == IntPtr.Zero) return false;
            IntPtr hwndLv = FindWindowEx(hwndView, IntPtr.Zero, "SysListView32", null);
            if (hwndLv == IntPtr.Zero) hwndLv = hwndView;

            if (fv.GetAutoArrange() == 0) return false;

            bool snapToGrid = false;
            var fv2 = sv as IFolderView2;
            uint folderFlags;
            if (fv2 != null && fv2.GetCurrentFolderFlags(out folderFlags) == 0)
            {
                if ((folderFlags & FWF_AUTOARRANGE) != 0) return false;
                snapToGrid = (folderFlags & FWF_SNAPTOGRID) != 0;
            }
            else
            {
                long exStyle = SendMessage(hwndLv, LVM_GETEXTENDEDLISTVIEWSTYLE, IntPtr.Zero, IntPtr.Zero).ToInt64();
                snapToGrid = (exStyle & LVS_EX_SNAPTOGRID) != 0;
            }

            Guid iidSF = IID_IShellFolder;
            IntPtr pSF;
            if (fv.GetFolder(ref iidSF, out pSF) != 0 || pSF == IntPtr.Zero) return false;
            try { sf = (IShellFolder)Marshal.GetObjectForIUnknown(pSF); }
            finally { Marshal.Release(pSF); }

            var occupied = new List<Point>();
            Point initialPos = Point.Empty;

            for (int attempt = 0; attempt <= NotificationRetryDelaysMs.Length; attempt++)
            {
                if (attempt == 5)
                    SHChangeNotify(notifyEvent, SHCNF_PATHW | SHCNF_FLUSH, itemPath, IntPtr.Zero);

                targetPidl = ScanDesktopItems(fv, sf, itemPath, occupied, out initialPos);
                if (targetPidl != IntPtr.Zero) break;

                if (attempt < NotificationRetryDelaysMs.Length)
                    Thread.Sleep(NotificationRetryDelaysMs[attempt]);
            }

            if (targetPidl == IntPtr.Zero) return false;

            POINT clientDrop = new POINT { X = screenPoint.X, Y = screenPoint.Y };
            ScreenToClient(hwndLv, ref clientDrop);

            Rectangle workClient = GetTargetMonitorWorkClient(hwndLv, screenPoint);
            Size spacing = GetDesktopIconSpacing(fv);
            Point target = ChooseDropPosition(clientDrop, workClient, spacing, snapToGrid, occupied, initialPos);

            POINT pos = new POINT { X = target.X, Y = target.Y };
            int hr = fv.SelectAndPositionItems(1, new[] { targetPidl }, new[] { pos }, SVSI_POSITIONITEM);
            return hr == 0;
        }
        catch (COMException) { return false; }
        catch (InvalidCastException) { return false; }
        finally
        {
            if (targetPidl != IntPtr.Zero) CoTaskMemFree(targetPidl);
            ReleaseComObjectSafe(sf);
            ReleaseComObjectSafe(sv);
            ReleaseComObjectSafe(sb);
            ReleaseComObjectSafe(disp);
            ReleaseComObjectSafe(sw);
        }
    }

    static IntPtr ScanDesktopItems(
        IFolderView fv,
        IShellFolder sf,
        string targetPath,
        List<Point> occupied,
        out Point initialPos)
    {
        occupied.Clear();
        initialPos = Point.Empty;
        IntPtr foundPidl = IntPtr.Zero;

        int count;
        if (fv.ItemCount(SVGIO_ALLVIEW, out count) != 0 || count <= 0)
            return IntPtr.Zero;

        var sbPath = new StringBuilder(1024);
        for (int i = 0; i < count; i++)
        {
            IntPtr pidl;
            if (fv.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) continue;

            string parsedPath = GetParsingPath(sf, pidl, sbPath);
            if (foundPidl == IntPtr.Zero &&
                !string.IsNullOrEmpty(parsedPath) &&
                string.Equals(parsedPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                foundPidl = pidl;
                POINT pt;
                if (fv.GetItemPosition(pidl, out pt) == 0)
                    initialPos = new Point(pt.X, pt.Y);
                continue;
            }

            POINT itemPt;
            if (fv.GetItemPosition(pidl, out itemPt) == 0)
                occupied.Add(new Point(itemPt.X, itemPt.Y));

            CoTaskMemFree(pidl);
        }

        if (foundPidl == IntPtr.Zero)
            occupied.Clear();

        return foundPidl;
    }

    static string GetParsingPath(IShellFolder sf, IntPtr pidl, StringBuilder buffer)
    {
        STRRET sr;
        if (sf.GetDisplayNameOf(pidl, SHGDN_FORPARSING, out sr) != 0)
            return null;

        buffer.Length = 0;
        if (StrRetToBuf(ref sr, pidl, buffer, (uint)buffer.Capacity) == 0)
            return buffer.ToString();

        if (sr.uType == 0 && sr.pOleStr != IntPtr.Zero)
            CoTaskMemFree(sr.pOleStr);
        return null;
    }

    static Rectangle GetTargetMonitorWorkClient(IntPtr hwndLv, Point screenPoint)
    {
        IntPtr hMonitor = MonitorFromPoint(new POINT { X = screenPoint.X, Y = screenPoint.Y }, MONITOR_DEFAULTTONEAREST);
        if (hMonitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf(typeof(MONITORINFO)) };
            if (GetMonitorInfo(hMonitor, ref mi))
            {
                POINT tl = new POINT { X = mi.rcWork.Left, Y = mi.rcWork.Top };
                POINT br = new POINT { X = mi.rcWork.Right, Y = mi.rcWork.Bottom };
                if (ScreenToClient(hwndLv, ref tl) && ScreenToClient(hwndLv, ref br))
                {
                    int width = br.X - tl.X;
                    int height = br.Y - tl.Y;
                    if (width > 0 && height > 0)
                        return new Rectangle(tl.X, tl.Y, width, height);
                }
            }
        }

        RECT rc;
        if (GetClientRect(hwndLv, out rc))
            return new Rectangle(rc.Left, rc.Top, Math.Max(1, rc.Right - rc.Left), Math.Max(1, rc.Bottom - rc.Top));

        return new Rectangle(0, 0, 1920, 1080);
    }

    static Size GetDesktopIconSpacing(IFolderView fv)
    {
        POINT spc = new POINT();
        if (fv.GetSpacing(ref spc) == 0 && spc.X >= 32 && spc.Y >= 32)
            return new Size(spc.X, spc.Y);

        int cx = GetSystemMetrics(SM_CXICONSPACING);
        int cy = GetSystemMetrics(SM_CYICONSPACING);
        return new Size(cx >= 32 ? cx : 76, cy >= 32 ? cy : 104);
    }

    static Point ChooseDropPosition(
        POINT clientDrop,
        Rectangle workClient,
        Size spacing,
        bool snapToGrid,
        List<Point> occupied,
        Point initialPos)
    {
        int maxX = Math.Max(workClient.Left, workClient.Right - spacing.Width);
        int maxY = Math.Max(workClient.Top, workClient.Bottom - spacing.Height);

        int desiredX = Math.Max(workClient.Left, Math.Min(maxX, clientDrop.X - spacing.Width / 2));
        int desiredY = Math.Max(workClient.Top, Math.Min(maxY, clientDrop.Y - spacing.Height / 2));

        int hitW = Math.Max(32, (spacing.Width * 2) / 3);
        int hitH = Math.Max(32, (spacing.Height * 2) / 3);

        if (!snapToGrid)
        {
            Point desired = new Point(desiredX, desiredY);
            if (!Collides(desired, occupied, hitW, hitH))
                return desired;

            return FindNearestFreeOffset(desired, workClient.Left, workClient.Top, maxX, maxY, spacing.Width, spacing.Height, occupied, hitW, hitH, desired);
        }

        Point phase = DetermineGridPhase(occupied, initialPos, spacing);
        int minColX = AlignUpToPhase(workClient.Left, phase.X, spacing.Width);
        int minRowY = AlignUpToPhase(workClient.Top, phase.Y, spacing.Height);
        int maxColX = AlignDownToPhase(maxX, phase.X, spacing.Width);
        int maxRowY = AlignDownToPhase(maxY, phase.Y, spacing.Height);

        if (minColX > maxColX || minRowY > maxRowY)
            return new Point(desiredX, desiredY);

        int baseX = ClampToGrid(desiredX, phase.X, spacing.Width, minColX, maxColX);
        int baseY = ClampToGrid(desiredY, phase.Y, spacing.Height, minRowY, maxRowY);
        Point baseCell = new Point(baseX, baseY);

        if (!Collides(baseCell, occupied, hitW, hitH))
            return baseCell;

        return FindNearestFreeOffset(baseCell, minColX, minRowY, maxColX, maxRowY, spacing.Width, spacing.Height, occupied, hitW, hitH, baseCell);
    }

    static Point FindNearestFreeOffset(
        Point origin,
        int minX,
        int minY,
        int maxX,
        int maxY,
        int stepX,
        int stepY,
        List<Point> occupied,
        int hitW,
        int hitH,
        Point fallback)
    {
        int maxCols = Math.Max(1, (maxX - minX) / stepX + 1);
        int maxRows = Math.Max(1, (maxY - minY) / stepY + 1);
        int maxRadius = Math.Max(maxCols, maxRows);

        var ring = new List<Point>();
        for (int radius = 1; radius <= maxRadius; radius++)
        {
            ring.Clear();
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                    int x = origin.X + dx * stepX;
                    int y = origin.Y + dy * stepY;
                    if (x < minX || x > maxX || y < minY || y > maxY) continue;
                    ring.Add(new Point(x, y));
                }
            }

            if (ring.Count == 0) continue;

            ring.Sort(delegate(Point a, Point b)
            {
                long da = (long)(a.X - origin.X) * (a.X - origin.X) + (long)(a.Y - origin.Y) * (a.Y - origin.Y);
                long db = (long)(b.X - origin.X) * (b.X - origin.X) + (long)(b.Y - origin.Y) * (b.Y - origin.Y);
                return da.CompareTo(db);
            });

            for (int i = 0; i < ring.Count; i++)
            {
                if (!Collides(ring[i], occupied, hitW, hitH))
                    return ring[i];
            }
        }

        return fallback;
    }

    static bool Collides(Point candidate, List<Point> occupied, int hitW, int hitH)
    {
        for (int i = 0; i < occupied.Count; i++)
        {
            Point o = occupied[i];
            if (Math.Abs(candidate.X - o.X) < hitW && Math.Abs(candidate.Y - o.Y) < hitH)
                return true;
        }
        return false;
    }

    static Point DetermineGridPhase(List<Point> occupied, Point initialPos, Size spacing)
    {
        if (occupied.Count == 0)
            return new Point(PositiveMod(initialPos.X, spacing.Width), PositiveMod(initialPos.Y, spacing.Height));

        var counts = new Dictionary<long, int>();
        long bestKey = 0;
        int bestCount = -1;
        for (int i = 0; i < occupied.Count; i++)
        {
            int px = PositiveMod(occupied[i].X, spacing.Width);
            int py = PositiveMod(occupied[i].Y, spacing.Height);
            long key = ((long)px << 32) | (uint)py;
            int c;
            counts.TryGetValue(key, out c);
            c++;
            counts[key] = c;
            if (c > bestCount)
            {
                bestCount = c;
                bestKey = key;
            }
        }
        return new Point((int)(bestKey >> 32), (int)(uint)bestKey);
    }

    static int PositiveMod(int value, int modulus)
    {
        int m = value % modulus;
        return m < 0 ? m + modulus : m;
    }

    static int AlignUpToPhase(int minValue, int phase, int step)
    {
        return minValue + PositiveMod(phase - PositiveMod(minValue, step), step);
    }

    static int AlignDownToPhase(int maxValue, int phase, int step)
    {
        return maxValue - PositiveMod(PositiveMod(maxValue, step) - phase, step);
    }

    static int ClampToGrid(int desired, int phase, int step, int minAligned, int maxAligned)
    {
        int snapped = phase + (int)Math.Round((desired - phase) / (double)step) * step;
        if (snapped < minAligned) return minAligned;
        if (snapped > maxAligned) return maxAligned;
        return snapped;
    }
}
