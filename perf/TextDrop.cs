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
    const short CF_TEXT = 1;
    const short CF_UNICODETEXT = 13;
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

    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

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
            Editor.MaxLength = int.MaxValue;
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

    sealed class ExportSelectionResult
    {
        public DataObject DragData;
        public object ConfirmedData;
        public bool TextOnly;
        public bool Blocked;
    }

    static string NormalizeNewlines(string value)
    {
        if (value == null) return string.Empty;
        return value.Replace("\r\n", "\n").Replace("\r", "\n");
    }

    static ExportSelectionResult InvokeCreateExportDragData(MethodInfo createMethod, FileSystemInfo item, Keys modifiers)
    {
        object[] args = new object[] { item, modifiers, null, false, false };
        DataObject dragData = createMethod.Invoke(null, args) as DataObject;
        return new ExportSelectionResult
        {
            DragData = dragData,
            ConfirmedData = args[2],
            TextOnly = (bool)args[3],
            Blocked = (bool)args[4]
        };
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

    static List<short> ReadComFormatIds(ComIDataObject comData)
    {
        List<short> ids = new List<short>();
        IEnumFORMATETC enumerator = comData.EnumFormatEtc(DATADIR.DATADIR_GET);
        if (enumerator == null) return ids;
        FORMATETC[] items = new FORMATETC[1];
        int[] fetched = new int[1];
        while (enumerator.Next(1, items, fetched) == S_OK && fetched[0] == 1)
            ids.Add(items[0].cfFormat);
        return ids;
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

        return ReadComFormatIds(comData).Contains(CF_HDROP);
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

    static void AssertStrictPlainTextFormats(DataObject dragData, string prefix, List<string> failures)
    {
        WfIDataObject wfData = dragData;
        ComIDataObject comData = dragData;

        string[] managedFalse = wfData.GetFormats(false);
        string[] managedTrue = wfData.GetFormats(true);
        List<short> comIds = ReadComFormatIds(comData);
        bool hasFileDrop = HasManagedFileDrop(wfData) || HasComCfHdrop(comData);
        bool hasSystemString = wfData.GetDataPresent("System.String") || wfData.GetDataPresent("System.String", false);

        Console.WriteLine("{0}_formats={1}", prefix, managedTrue == null ? string.Empty : string.Join(",", managedTrue));
        Console.WriteLine("{0}_com_formats={1}", prefix, string.Join(",", comIds));
        Console.WriteLine("{0}_has_filedrop={1}", prefix, hasFileDrop.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_has_system_string={1}", prefix, hasSystemString.ToString().ToLowerInvariant());

        if (hasFileDrop)
            failures.Add(prefix + " must not expose FileDrop or CF_HDROP");
        if (hasSystemString)
            failures.Add(prefix + " must not expose System.String serialized object");
        if (managedFalse == null || managedFalse.Length != 2 ||
            managedFalse[0] != DataFormats.UnicodeText || managedFalse[1] != DataFormats.Text)
            failures.Add(prefix + " GetFormats(false) must be strictly [UnicodeText, Text]");
        if (managedTrue == null || managedTrue.Length != 2 ||
            managedTrue[0] != DataFormats.UnicodeText || managedTrue[1] != DataFormats.Text)
            failures.Add(prefix + " GetFormats(true) must be strictly [UnicodeText, Text]");
        if (comIds.Count != 2 || comIds[0] != CF_UNICODETEXT || comIds[1] != CF_TEXT)
            failures.Add(prefix + " COM formats must be strictly [CF_UNICODETEXT(13), CF_TEXT(1)]");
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

    static void VerifyTextOnlyCase(
        DropTargetHost host,
        MethodInfo createExportDragData,
        FileInfo file,
        Keys modifiers,
        string normalizedExpected,
        string prefix,
        List<string> failures)
    {
        ExportSelectionResult sel = InvokeCreateExportDragData(createExportDragData, file, modifiers);
        Console.WriteLine("{0}_text_only={1}", prefix, sel.TextOnly.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_blocked={1}", prefix, sel.Blocked.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_has_confirmed={1}", prefix, (sel.ConfirmedData != null).ToString().ToLowerInvariant());

        if (sel.DragData == null || !sel.TextOnly || sel.Blocked || sel.ConfirmedData != null)
        {
            failures.Add(prefix + " CreateExportDragData did not select text-only export");
            return;
        }

        AssertStrictPlainTextFormats(sel.DragData, prefix, failures);
        CheckEditorTextDrop(host, sel.DragData, normalizedExpected, prefix, failures);
        CheckUploadDrop(host, sel.DragData, file.FullName, false, prefix, failures);
    }

    static void VerifyFileCase(
        DropTargetHost host,
        MethodInfo createExportDragData,
        FileInfo file,
        Keys modifiers,
        string prefix,
        List<string> failures)
    {
        ExportSelectionResult sel = InvokeCreateExportDragData(createExportDragData, file, modifiers);
        Console.WriteLine("{0}_text_only={1}", prefix, sel.TextOnly.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_blocked={1}", prefix, sel.Blocked.ToString().ToLowerInvariant());
        Console.WriteLine("{0}_has_confirmed={1}", prefix, (sel.ConfirmedData != null).ToString().ToLowerInvariant());

        if (sel.DragData == null || sel.TextOnly || sel.Blocked || sel.ConfirmedData == null)
        {
            failures.Add(prefix + " CreateExportDragData did not select file export");
            return;
        }

        bool hasFileDrop = HasManagedFileDrop(sel.DragData) && HasComCfHdrop(sel.DragData);
        Console.WriteLine("{0}_has_filedrop={1}", prefix, hasFileDrop.ToString().ToLowerInvariant());
        if (!hasFileDrop)
            failures.Add(prefix + " file export missing FileDrop or CF_HDROP");

        CheckUploadDrop(host, sel.DragData, file.FullName, true, prefix, failures);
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
        uint clipSeqBefore = GetClipboardSequenceNumber();

        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_textdrop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string txtPath = Path.Combine(tempRoot, "sample unicode.txt");
        string notePath = Path.Combine(tempRoot, "sample note.fbnote");
        string largeNotePath = Path.Combine(tempRoot, "large note.fbnote");
        string oversizedTxtPath = Path.Combine(tempRoot, "oversized.txt");
        string badNotePath = Path.Combine(tempRoot, "corrupt.fbnote");

        string expectedRaw = "Line 1: caf\u00E9 na\u00EFve \u2014 \u010D\u0107\u017E\u0161\u0111\r\nLine 2: \u65E5\u672C\u8A9E\u30C6\u30B9\u30C8 \u03B1\u03B2\u03B3\r\nLine 3: end";
        string normalizedExpected = NormalizeNewlines(expectedRaw);
        File.WriteAllText(txtPath, expectedRaw, new UTF8Encoding(false));
        File.WriteAllText(notePath, expectedRaw, new UTF8Encoding(false));

        int largeTargetBytes = (1024 * 1024) + (128 * 1024);
        StringBuilder largeSb = new StringBuilder(largeTargetBytes + 64);
        string largeChunk = "Note line \u00E9 \u65E5\u672C\u8A9E\r\n";
        while (Encoding.UTF8.GetByteCount(largeSb.ToString()) <= largeTargetBytes)
            largeSb.Append(largeChunk);
        largeSb.Append("Line end");
        string largeNoteRaw = largeSb.ToString();
        string normalizedLargeNote = NormalizeNewlines(largeNoteRaw);
        File.WriteAllText(largeNotePath, largeNoteRaw, new UTF8Encoding(false));

        File.WriteAllText(oversizedTxtPath, new string('A', (1024 * 1024) + 64), new UTF8Encoding(false));
        File.WriteAllBytes(badNotePath, new byte[] { 0xC3, 0x28, 0x80, 0xFF });

        List<string> failures = new List<string>();
        try
        {
            Assembly asm = Assembly.LoadFrom(exePath);
            Type shelfType = asm.GetType("Shelf");
            if (shelfType == null)
            {
                Console.Error.WriteLine("Shelf type not found in " + exePath);
                return 1;
            }

            MethodInfo createExportDragData = shelfType.GetMethod(
                "CreateExportDragData",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (createExportDragData == null)
            {
                Console.Error.WriteLine("Shelf.CreateExportDragData method not found in " + exePath);
                return 1;
            }

            using (DropTargetHost host = new DropTargetHost())
            {
                VerifyTextOnlyCase(host, createExportDragData, new FileInfo(txtPath), Keys.None, normalizedExpected, "default_txt", failures);
                VerifyTextOnlyCase(host, createExportDragData, new FileInfo(notePath), Keys.None, normalizedExpected, "default_note", failures);
                VerifyTextOnlyCase(host, createExportDragData, new FileInfo(largeNotePath), Keys.None, normalizedLargeNote, "large_note", failures);
                VerifyTextOnlyCase(host, createExportDragData, new FileInfo(txtPath), Keys.Control, normalizedExpected, "ctrl_txt", failures);
                VerifyTextOnlyCase(host, createExportDragData, new FileInfo(notePath), Keys.Shift, normalizedExpected, "shift_note", failures);
                VerifyFileCase(host, createExportDragData, new FileInfo(txtPath), Keys.Shift, "shift_txt", failures);
                VerifyFileCase(host, createExportDragData, new FileInfo(oversizedTxtPath), Keys.None, "default_oversized_txt", failures);

                ExportSelectionResult ctrlOversized = InvokeCreateExportDragData(createExportDragData, new FileInfo(oversizedTxtPath), Keys.Control);
                Console.WriteLine("ctrl_oversized_txt_blocked={0}", (ctrlOversized.DragData == null && ctrlOversized.Blocked).ToString().ToLowerInvariant());
                if (ctrlOversized.DragData != null || !ctrlOversized.Blocked || ctrlOversized.ConfirmedData != null)
                    failures.Add("ctrl_oversized_txt must block without FileDrop fallback");

                ExportSelectionResult badNoteDefault = InvokeCreateExportDragData(createExportDragData, new FileInfo(badNotePath), Keys.None);
                ExportSelectionResult badNoteShift = InvokeCreateExportDragData(createExportDragData, new FileInfo(badNotePath), Keys.Shift);
                Console.WriteLine("bad_note_blocked={0}", (badNoteDefault.DragData == null && badNoteDefault.Blocked && badNoteShift.DragData == null && badNoteShift.Blocked).ToString().ToLowerInvariant());
                if (badNoteDefault.DragData != null || !badNoteDefault.Blocked || badNoteDefault.ConfirmedData != null ||
                    badNoteShift.DragData != null || !badNoteShift.Blocked || badNoteShift.ConfirmedData != null)
                    failures.Add("bad_note must block and never export .fbnote as file");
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

        uint clipSeqAfter = GetClipboardSequenceNumber();
        Console.WriteLine("clipboard_unchanged={0}", (clipSeqBefore == clipSeqAfter).ToString().ToLowerInvariant());
        if (clipSeqBefore != clipSeqAfter)
            failures.Add("drag data operations modified user clipboard");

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
