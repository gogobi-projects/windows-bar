using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using WfIDataObject = System.Windows.Forms.IDataObject;

class TextDrop
{
    const uint MK_LBUTTON = 1u;
    const uint MK_CONTROL = 8u;
    const uint DROPEFFECT_NONE = 0u;
    const uint DROPEFFECT_COPY = 1u;
    const short CF_HDROP = 15;
    const int S_OK = 0;

    static readonly Guid IID_IDropTarget = new Guid("00000122-0000-0000-C000-000000000046");

    [StructLayout(LayoutKind.Sequential)]
    struct POINTL
    {
        public int x;
        public int y;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DragEnterDel(IntPtr thisPtr, IntPtr pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DragOverDel(IntPtr thisPtr, uint grfKeyState, POINTL pt, ref uint pdwEffect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DragLeaveDel(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DropDel(IntPtr thisPtr, IntPtr pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetProp(IntPtr hwnd, string lpString);

    [DllImport("user32.dll")]
    static extern bool ClientToScreen(IntPtr hWnd, ref Point lpPoint);

    sealed class DropTargetHost : IDisposable
    {
        public readonly Form Form;
        public readonly RichTextBox Editor;
        public readonly Panel UploadTarget;
        public string[] LastUploadedPaths;

        public DropTargetHost()
        {
            Form = new Form();
            Form.Size = new Size(420, 260);
            Form.StartPosition = FormStartPosition.Manual;
            Form.Location = new Point(-32000, -32000);
            Form.ShowInTaskbar = false;
            Form.FormBorderStyle = FormBorderStyle.FixedToolWindow;

            Editor = new RichTextBox();
            Editor.EnableAutoDragDrop = true;
            Editor.Location = new Point(8, 8);
            Editor.Size = new Size(190, 200);

            UploadTarget = new Panel();
            UploadTarget.AllowDrop = true;
            UploadTarget.Location = new Point(206, 8);
            UploadTarget.Size = new Size(190, 200);
            UploadTarget.DragEnter += OnUploadDragEnter;
            UploadTarget.DragDrop += OnUploadDragDrop;

            Form.Controls.Add(Editor);
            Form.Controls.Add(UploadTarget);
            Form.Show();
            Application.DoEvents();
        }

        void OnUploadDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        void OnUploadDragDrop(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                LastUploadedPaths = e.Data.GetData(DataFormats.FileDrop) as string[];
                e.Effect = DragDropEffects.Copy;
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        public void Reset()
        {
            Editor.Clear();
            LastUploadedPaths = null;
            Application.DoEvents();
        }

        public void Dispose()
        {
            Form.Dispose();
        }
    }

    static string NormalizeNewlines(string value)
    {
        if (value == null) return string.Empty;
        return value.Replace("\r\n", "\n").Replace("\r", "\n");
    }

    static uint InvokeNativeDrop(Control target, ComIDataObject comData, uint keyState, uint allowedEffect)
    {
        IntPtr rawDropTarget = GetProp(target.Handle, "OleDropTargetInterface");
        if (rawDropTarget == IntPtr.Zero)
            throw new InvalidOperationException("Target HWND lacks OleDropTargetInterface property.");

        IntPtr dtPtr;
        Guid iid = IID_IDropTarget;
        int qiHr = Marshal.QueryInterface(rawDropTarget, ref iid, out dtPtr);
        if (qiHr != S_OK)
            throw new COMException("QueryInterface(IDropTarget) failed.", qiHr);

        IntPtr dataPtr = Marshal.GetComInterfaceForObject(comData, typeof(ComIDataObject));
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(dtPtr);
            DragEnterDel dragEnter = (DragEnterDel)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size), typeof(DragEnterDel));
            DragOverDel dragOver = (DragOverDel)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size), typeof(DragOverDel));
            DragLeaveDel dragLeave = (DragLeaveDel)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtbl, 5 * IntPtr.Size), typeof(DragLeaveDel));
            DropDel drop = (DropDel)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtbl, 6 * IntPtr.Size), typeof(DropDel));

            Point screenPt = new Point(target.Width / 2, target.Height / 2);
            ClientToScreen(target.Handle, ref screenPt);
            POINTL pt = new POINTL { x = screenPt.X, y = screenPt.Y };

            uint enterEffect = allowedEffect;
            int hrEnter = dragEnter(dtPtr, dataPtr, keyState, pt, ref enterEffect);
            if (hrEnter != S_OK || enterEffect == DROPEFFECT_NONE)
            {
                dragLeave(dtPtr);
                return DROPEFFECT_NONE;
            }

            uint overEffect = allowedEffect;
            int hrOver = dragOver(dtPtr, keyState, pt, ref overEffect);
            if (hrOver != S_OK || overEffect == DROPEFFECT_NONE)
            {
                dragLeave(dtPtr);
                return DROPEFFECT_NONE;
            }

            uint dropEffect = allowedEffect;
            int hrDrop = drop(dtPtr, dataPtr, keyState, pt, ref dropEffect);
            Application.DoEvents();
            return hrDrop == S_OK ? dropEffect : DROPEFFECT_NONE;
        }
        finally
        {
            Marshal.Release(dataPtr);
            Marshal.Release(dtPtr);
        }
    }

    static bool HasComCfHdrop(ComIDataObject comData)
    {
        FORMATETC fmt = new FORMATETC();
        fmt.cfFormat = CF_HDROP;
        fmt.dwAspect = DVASPECT.DVASPECT_CONTENT;
        fmt.lindex = -1;
        fmt.tymed = TYMED.TYMED_HGLOBAL;
        if (comData.QueryGetData(ref fmt) == S_OK)
            return true;

        IEnumFORMATETC enumerator = comData.EnumFormatEtc(DATADIR.DATADIR_GET);
        if (enumerator == null) return false;
        FORMATETC[] items = new FORMATETC[1];
        int[] fetched = new int[1];
        while (enumerator.Next(1, items, fetched) == S_OK && fetched[0] == 1)
        {
            if (items[0].cfFormat == CF_HDROP)
                return true;
        }
        return false;
    }

    static bool HasManagedFileDrop(WfIDataObject wfData)
    {
        if (wfData.GetDataPresent(DataFormats.FileDrop) || wfData.GetDataPresent(DataFormats.FileDrop, false))
            return true;
        string[] formats = wfData.GetFormats();
        if (formats == null) return false;
        for (int i = 0; i < formats.Length; i++)
        {
            if (string.Equals(formats[i], DataFormats.FileDrop, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool CheckEditorTextDrop(DropTargetHost host, ComIDataObject comData, string normalizedExpected, string prefix, List<string> failures)
    {
        host.Reset();
        // RichEdit outputs DROPEFFECT_MOVE unless MK_CONTROL is held; MK_LBUTTON | MK_CONTROL tests copy consumption.
        uint eff = InvokeNativeDrop(host.Editor, comData, MK_LBUTTON | MK_CONTROL, DROPEFFECT_COPY);
        string actual = NormalizeNewlines(host.Editor.Text);
        bool hasOleObj = host.Editor.Rtf != null && host.Editor.Rtf.IndexOf(@"\object", StringComparison.Ordinal) >= 0;
        bool textMatch = string.Equals(actual, normalizedExpected, StringComparison.Ordinal);

        Console.WriteLine("{0}_rtb_effect={1}", prefix, eff);
        Console.WriteLine("{0}_rtb_has_ole_object={1}", prefix, hasOleObj.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_rtb_text_match={1}", prefix, textMatch.ToString().ToLowerInvariant());

        if (eff == DROPEFFECT_NONE)
        {
            failures.Add(prefix + " RichTextBox rejected drop (effect=0)");
            return false;
        }
        if (hasOleObj)
        {
            failures.Add(prefix + " RichTextBox embedded an OLE object instead of text");
            return false;
        }
        if (!textMatch)
        {
            failures.Add(prefix + " RichTextBox text mismatch (len=" + actual.Length + " expected=" + normalizedExpected.Length + ")");
            return false;
        }
        return true;
    }

    static bool CheckUploadDrop(DropTargetHost host, ComIDataObject comData, string expectedPath, bool expectAccept, string prefix, List<string> failures)
    {
        host.Reset();
        uint eff = InvokeNativeDrop(host.UploadTarget, comData, MK_LBUTTON, DROPEFFECT_COPY);
        string[] paths = host.LastUploadedPaths;
        bool pathMatch = paths != null && paths.Length == 1 && string.Equals(paths[0], expectedPath, StringComparison.OrdinalIgnoreCase);

        Console.WriteLine("{0}_upload_effect={1}", prefix, eff);
        Console.WriteLine("{0}_upload_count={1}", prefix, paths == null ? 0 : paths.Length);
        Console.WriteLine("{0}_upload_path_match={1}", prefix, pathMatch.ToString().ToLowerInvariant());

        if (expectAccept)
        {
            if (eff != DROPEFFECT_COPY || !pathMatch)
            {
                failures.Add(prefix + " file-only upload target did not receive expected FileDrop path");
                return false;
            }
            return true;
        }

        if (eff != DROPEFFECT_NONE || paths != null)
        {
            failures.Add(prefix + " file-only upload target unexpectedly accepted text-only drop");
            return false;
        }
        return true;
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: TextDrop.exe <absolute path to FileBank.exe>");
            return 2;
        }

        string exePath = Path.GetFullPath(args[0]);
        SetProcessDPIAware();
        Application.EnableVisualStyles();

        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_textdrop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string txtPath = Path.Combine(tempRoot, "sample unicode.txt");
        string expectedRaw = "Line 1: caf\u00E9 na\u00EFve \u2014 \u010D\u0107\u017E\u0161\u0111\r\nLine 2: \u65E5\u672C\u8A9E\u30C6\u30B9\u30C8 \u03B1\u03B2\u03B3\r\nLine 3: end";
        string normalizedExpected = NormalizeNewlines(expectedRaw);
        File.WriteAllText(txtPath, expectedRaw, new UTF8Encoding(false));

        List<string> failures = new List<string>();
        try
        {
            Assembly asm = Assembly.LoadFrom(exePath);
            Type dropDataType = asm.GetType("ConfirmedDropData");
            if (dropDataType == null)
            {
                Console.Error.WriteLine("ConfirmedDropData type not found in " + exePath);
                return 1;
            }

            BindingFlags ctorFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object dropObj = Activator.CreateInstance(dropDataType, ctorFlags, null, new object[] { txtPath }, null);
            ComIDataObject comData = (ComIDataObject)dropObj;
            WfIDataObject wfData = (WfIDataObject)dropObj;

            string[] formats = wfData.GetFormats();
            Console.WriteLine("formats={0}", formats == null ? string.Empty : string.Join(",", formats));
            Console.WriteLine("has_filedrop={0}", HasManagedFileDrop(wfData).ToString().ToLowerInvariant());
            Console.WriteLine("has_com_cf_hdrop={0}", HasComCfHdrop(comData).ToString().ToLowerInvariant());

            using (DropTargetHost host = new DropTargetHost())
            {
                CheckEditorTextDrop(host, comData, normalizedExpected, "default", failures);
                CheckUploadDrop(host, comData, txtPath, true, "default", failures);

                MethodInfo createTextOnly = dropDataType.GetMethod(
                    "CreateTextOnly",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(string) },
                    null);

                if (createTextOnly == null)
                {
                    Console.WriteLine("create_text_only=unavailable");
                }
                else
                {
                    Console.WriteLine("create_text_only=available");
                    object textOnlyObj = createTextOnly.Invoke(null, new object[] { txtPath });
                    if (textOnlyObj == null)
                    {
                        failures.Add("CreateTextOnly returned null");
                    }
                    else
                    {
                        ComIDataObject textOnlyCom = (ComIDataObject)textOnlyObj;
                        WfIDataObject textOnlyWf = (WfIDataObject)textOnlyObj;
                        string[] textOnlyFormats = textOnlyWf.GetFormats();
                        bool textOnlyFileDrop = HasManagedFileDrop(textOnlyWf);
                        bool textOnlyHdrop = HasComCfHdrop(textOnlyCom);

                        Console.WriteLine("textonly_formats={0}", textOnlyFormats == null ? string.Empty : string.Join(",", textOnlyFormats));
                        Console.WriteLine("textonly_has_filedrop={0}", textOnlyFileDrop.ToString().ToLowerInvariant());
                        Console.WriteLine("textonly_has_com_cf_hdrop={0}", textOnlyHdrop.ToString().ToLowerInvariant());

                        if (textOnlyFileDrop || textOnlyHdrop)
                            failures.Add("CreateTextOnly must not contain FileDrop or CF_HDROP");

                        CheckEditorTextDrop(host, textOnlyCom, normalizedExpected, "textonly", failures);
                        CheckUploadDrop(host, textOnlyCom, txtPath, false, "textonly", failures);
                    }
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
            catch
            {
            }
        }

        if (failures.Count > 0)
        {
            Console.WriteLine("status=FAIL");
            for (int i = 0; i < failures.Count; i++)
                Console.Error.WriteLine("FAIL: " + failures[i]);
            return 1;
        }

        Console.WriteLine("status=PASS");
        return 0;
    }
}
