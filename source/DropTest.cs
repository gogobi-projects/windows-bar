using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

class DropTest
{
    const uint GMEM_MOVEABLE = 0x0002;
    const uint GMEM_ZEROINIT = 0x0040;
    const uint GHND = GMEM_MOVEABLE | GMEM_ZEROINIT;

    const int S_OK = 0;
    const int DV_E_FORMATETC = unchecked((int)0x80040064);
    const int DV_E_STGMEDIUM = unchecked((int)0x80040066);
    const int DV_E_LINDEX = unchecked((int)0x80040068);
    const int DV_E_TYMED = unchecked((int)0x80040069);
    const int DV_E_DVASPECT = unchecked((int)0x8004006B);

    const short CF_TEXT = 1;
    const short CF_UNICODETEXT = 13;
    const short CF_HDROP = 15;

    const uint DROPEFFECT_NONE = 0u;
    const uint DROPEFFECT_COPY = 1u;
    const uint DROPEFFECT_MOVE = 2u;
    const uint DROPEFFECT_LINK = 4u;
    const uint DROPEFFECT_SCROLL = 0x80000000u;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetDataNativeDelegate(
        IntPtr thisPtr,
        ref FORMATETC pformatetc,
        ref STGMEDIUM pmedium,
        [MarshalAs(UnmanagedType.Bool)] bool fRelease);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("ole32.dll")]
    static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder lpszFile, int cch);

    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    static FORMATETC MakeFormat(string formatName)
    {
        return MakeFormat(formatName, TYMED.TYMED_HGLOBAL, DVASPECT.DVASPECT_CONTENT, -1);
    }

    static FORMATETC MakeFormat(short cfFormat)
    {
        FORMATETC fmt = new FORMATETC();
        fmt.cfFormat = cfFormat;
        fmt.ptd = IntPtr.Zero;
        fmt.dwAspect = DVASPECT.DVASPECT_CONTENT;
        fmt.lindex = -1;
        fmt.tymed = TYMED.TYMED_HGLOBAL;
        return fmt;
    }

    static FORMATETC MakeFormat(string formatName, TYMED tymed, DVASPECT aspect, int lindex)
    {
        FORMATETC fmt = new FORMATETC();
        fmt.cfFormat = unchecked((short)DataFormats.GetFormat(formatName).Id);
        fmt.ptd = IntPtr.Zero;
        fmt.dwAspect = aspect;
        fmt.lindex = lindex;
        fmt.tymed = tymed;
        return fmt;
    }

    static IntPtr AllocMoveableDword(uint value)
    {
        IntPtr h = GlobalAlloc(GHND, (UIntPtr)4);
        Assert(h != IntPtr.Zero, "GlobalAlloc(4) failed");
        IntPtr ptr = GlobalLock(h);
        Assert(ptr != IntPtr.Zero, "GlobalLock failed");
        try
        {
            Marshal.WriteInt32(ptr, unchecked((int)value));
        }
        finally
        {
            GlobalUnlock(h);
        }
        return h;
    }

    static int CallNativeComSetData(ConfirmedDropData data, ref FORMATETC fmt, ref STGMEDIUM med, bool release)
    {
        IntPtr comPtr = Marshal.GetComInterfaceForObject(data, typeof(ComIDataObject));
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
            IntPtr setDataAddr = Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size);
            SetDataNativeDelegate setData = (SetDataNativeDelegate)Marshal.GetDelegateForFunctionPointer(
                setDataAddr, typeof(SetDataNativeDelegate));
            return setData(comPtr, ref fmt, ref med, release);
        }
        finally
        {
            Marshal.Release(comPtr);
        }
    }

    static List<short> ReadNativeFormats(DataObject data)
    {
        IntPtr comPtr = Marshal.GetComInterfaceForObject(data, typeof(ComIDataObject));
        try
        {
            ComIDataObject com = (ComIDataObject)Marshal.GetObjectForIUnknown(comPtr);
            IEnumFORMATETC enumFmt = com.EnumFormatEtc(DATADIR.DATADIR_GET);
            FORMATETC[] arr = new FORMATETC[1];
            int[] fetched = new int[1];
            List<short> cfList = new List<short>();
            while (enumFmt.Next(1, arr, fetched) == S_OK && fetched[0] == 1)
                cfList.Add(arr[0].cfFormat);
            return cfList;
        }
        finally
        {
            Marshal.Release(comPtr);
        }
    }

    static string ReadNativeUnicodeText(ComIDataObject com)
    {
        FORMATETC fmt = MakeFormat(CF_UNICODETEXT);
        Assert(com.QueryGetData(ref fmt) == S_OK, "COM QueryGetData(CF_UNICODETEXT) == S_OK");
        STGMEDIUM med;
        com.GetData(ref fmt, out med);
        try
        {
            Assert(med.tymed == TYMED.TYMED_HGLOBAL && med.unionmember != IntPtr.Zero, "CF_UNICODETEXT medium");
            IntPtr ptr = GlobalLock(med.unionmember);
            Assert(ptr != IntPtr.Zero, "GlobalLock CF_UNICODETEXT");
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(med.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref med);
        }
    }

    static string ReadNativeAnsiText(ComIDataObject com)
    {
        FORMATETC fmt = MakeFormat(CF_TEXT);
        Assert(com.QueryGetData(ref fmt) == S_OK, "COM QueryGetData(CF_TEXT) == S_OK");
        STGMEDIUM med;
        com.GetData(ref fmt, out med);
        try
        {
            Assert(med.tymed == TYMED.TYMED_HGLOBAL && med.unionmember != IntPtr.Zero, "CF_TEXT medium");
            IntPtr ptr = GlobalLock(med.unionmember);
            Assert(ptr != IntPtr.Zero, "GlobalLock CF_TEXT");
            try
            {
                return Marshal.PtrToStringAnsi(ptr);
            }
            finally
            {
                GlobalUnlock(med.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref med);
        }
    }

    static string ReadNativeHdropSinglePath(ComIDataObject com)
    {
        FORMATETC fmt = MakeFormat(CF_HDROP);
        Assert(com.QueryGetData(ref fmt) == S_OK, "COM QueryGetData(CF_HDROP) == S_OK");
        STGMEDIUM med;
        com.GetData(ref fmt, out med);
        try
        {
            Assert(med.tymed == TYMED.TYMED_HGLOBAL && med.unionmember != IntPtr.Zero, "COM GetData CF_HDROP medium");
            uint count = DragQueryFile(med.unionmember, 0xFFFFFFFFu, null, 0);
            Assert(count == 1u, "DragQueryFile count == 1");
            StringBuilder sb = new StringBuilder(512);
            uint len = DragQueryFile(med.unionmember, 0u, sb, sb.Capacity);
            Assert(len > 0, "DragQueryFile returned path");
            return sb.ToString();
        }
        finally
        {
            ReleaseStgMedium(ref med);
        }
    }

    static void AssertFileDropOnly(ConfirmedDropData data, string expectedPath, string label)
    {
        Assert(data.GetDataPresent(DataFormats.FileDrop), label + ": GetDataPresent(FileDrop)");
        string[] paths = data.GetData(DataFormats.FileDrop) as string[];
        Assert(paths != null && paths.Length == 1 && paths[0] == expectedPath, label + ": FileDrop path");
        Assert(!data.ContainsText(), label + ": ContainsText must be false");
        Assert(!data.GetDataPresent(DataFormats.UnicodeText), label + ": GetDataPresent(UnicodeText) must be false");
        Assert(!data.GetDataPresent(DataFormats.Text), label + ": GetDataPresent(Text) must be false");

        string[] managed = data.GetFormats(false);
        Assert(managed.Length > 0 && managed[0] == DataFormats.FileDrop, label + ": managed FileDrop first");

        List<short> cfs = ReadNativeFormats(data);
        Assert(cfs.Count > 0 && cfs[0] == CF_HDROP, label + ": native CF_HDROP first");
        Assert(!cfs.Contains(CF_UNICODETEXT), label + ": native must not expose CF_UNICODETEXT");
        Assert(!cfs.Contains(CF_TEXT), label + ": native must not expose CF_TEXT");

        ComIDataObject com = (ComIDataObject)data;
        Assert(ReadNativeHdropSinglePath(com) == expectedPath, label + ": native CF_HDROP path");
        FORMATETC uFmt = MakeFormat(CF_UNICODETEXT);
        Assert(com.QueryGetData(ref uFmt) != S_OK, label + ": QueryGetData(CF_UNICODETEXT) rejected");
        FORMATETC tFmt = MakeFormat(CF_TEXT);
        Assert(com.QueryGetData(ref tFmt) != S_OK, label + ": QueryGetData(CF_TEXT) rejected");
    }

    static void AssertTxtFileAndTextFormats(ConfirmedDropData data, string expectedPath, string expectedText, string label)
    {
        Assert(data.GetDataPresent(DataFormats.FileDrop), label + ": GetDataPresent(FileDrop)");
        string[] paths = data.GetData(DataFormats.FileDrop) as string[];
        Assert(paths != null && paths.Length == 1 && paths[0] == expectedPath, label + ": FileDrop path");
        Assert(data.ContainsFileDropList(), label + ": ContainsFileDropList");

        Assert(data.ContainsText(), label + ": ContainsText");
        Assert(data.ContainsText(TextDataFormat.UnicodeText), label + ": ContainsText(UnicodeText)");
        Assert(data.ContainsText(TextDataFormat.Text), label + ": ContainsText(Text)");
        Assert(data.GetText() == expectedText, label + ": GetText");
        Assert(data.GetDataPresent(DataFormats.UnicodeText), label + ": GetDataPresent(UnicodeText)");
        Assert(data.GetDataPresent(DataFormats.Text), label + ": GetDataPresent(Text)");
        Assert((data.GetData(DataFormats.UnicodeText) as string) == expectedText, label + ": GetData(UnicodeText)");
        Assert((data.GetData(DataFormats.Text) as string) == expectedText, label + ": GetData(Text)");

        string[] managedFalse = data.GetFormats(false);
        string[] managedTrue = data.GetFormats(true);
        string[] managedDefault = data.GetFormats();
        Assert(managedFalse.Length >= 3 && managedFalse[0] == DataFormats.FileDrop, label + ": GetFormats(false) FileDrop first");
        Assert(managedTrue.Length >= 3 && managedTrue[0] == DataFormats.FileDrop, label + ": GetFormats(true) FileDrop first");
        Assert(managedDefault.Length >= 3 && managedDefault[0] == DataFormats.FileDrop, label + ": GetFormats() FileDrop first");

        List<short> cfs = ReadNativeFormats(data);
        Assert(cfs.Count >= 3 && cfs[0] == CF_HDROP, label + ": native CF_HDROP must be first");
        Assert(cfs.Contains(CF_UNICODETEXT), label + ": native CF_UNICODETEXT present");
        Assert(cfs.Contains(CF_TEXT), label + ": native CF_TEXT present");

        ComIDataObject com = (ComIDataObject)data;
        Assert(ReadNativeHdropSinglePath(com) == expectedPath, label + ": native CF_HDROP path");
        Assert(ReadNativeUnicodeText(com) == expectedText, label + ": native CF_UNICODETEXT value");
        Assert(ReadNativeAnsiText(com) != null, label + ": native CF_TEXT value");
    }

    static void TestConstructorValidation()
    {
        bool threwNull = false;
        try { new ConfirmedDropData(null); }
        catch (ArgumentNullException) { threwNull = true; }
        Assert(threwNull, "null path should throw ArgumentNullException");

        bool threwEmpty = false;
        try { new ConfirmedDropData("   "); }
        catch (ArgumentException) { threwEmpty = true; }
        Assert(threwEmpty, "whitespace path should throw ArgumentException");
    }

    static void TestNormalFileDropReads()
    {
        string samplePath = @"C:\Users\Example\Documents\hello world.txt";
        ConfirmedDropData data = new ConfirmedDropData(samplePath);
        Assert(!data.CopyConfirmed, "initial CopyConfirmed must be false");

        Assert(data.GetDataPresent(DataFormats.FileDrop), "GetDataPresent(FileDrop)");
        string[] paths = data.GetData(DataFormats.FileDrop) as string[];
        Assert(paths != null && paths.Length == 1 && paths[0] == samplePath, "GetData(FileDrop) value");

        Assert(data.ContainsFileDropList(), "ContainsFileDropList");
        StringCollection dropList = data.GetFileDropList();
        Assert(dropList != null && dropList.Count == 1 && dropList[0] == samplePath, "GetFileDropList value");

        // Missing file on disk falls back to FileDrop-only
        AssertFileDropOnly(data, samplePath, "non-existent txt");
    }

    static void TestTxtFormatsAndBoms(string root)
    {
        string multilineUnicode = "First line \u00E9\u00E0\u00FC\r\nSecond line \u4E16\u754C \u041F\u0440\u0438\u0432\u0435\u0442\nThird line\t\uD83D\uDE80";

        // 1. UTF-8 without BOM
        string utf8Path = Path.Combine(root, "utf8-nobom.txt");
        File.WriteAllText(utf8Path, multilineUnicode, new UTF8Encoding(false));
        ConfirmedDropData utf8Data = new ConfirmedDropData(utf8Path);
        AssertTxtFileAndTextFormats(utf8Data, utf8Path, multilineUnicode, "UTF-8 no BOM");

        // COM receipt still works alongside text formats
        FORMATETC receiptFmt = MakeFormat("Logical Performed DropEffect");
        STGMEDIUM receiptMed = new STGMEDIUM();
        receiptMed.tymed = TYMED.TYMED_HGLOBAL;
        receiptMed.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        Assert(CallNativeComSetData(utf8Data, ref receiptFmt, ref receiptMed, true) == S_OK, "txt receipt HR == S_OK");
        Assert(utf8Data.CopyConfirmed, "txt receipt confirms COPY");

        // 2. UTF-8 with BOM
        string utf8BomPath = Path.Combine(root, "utf8-bom.TXT");
        File.WriteAllText(utf8BomPath, multilineUnicode, new UTF8Encoding(true));
        AssertTxtFileAndTextFormats(new ConfirmedDropData(utf8BomPath), utf8BomPath, multilineUnicode, "UTF-8 BOM");

        // 3. UTF-16 LE with BOM
        string utf16LePath = Path.Combine(root, "utf16-le.txt");
        File.WriteAllText(utf16LePath, multilineUnicode, new UnicodeEncoding(false, true));
        AssertTxtFileAndTextFormats(new ConfirmedDropData(utf16LePath), utf16LePath, multilineUnicode, "UTF-16 LE BOM");

        // 4. UTF-16 BE with BOM
        string utf16BePath = Path.Combine(root, "utf16-be.txt");
        File.WriteAllText(utf16BePath, multilineUnicode, new UnicodeEncoding(true, true));
        AssertTxtFileAndTextFormats(new ConfirmedDropData(utf16BePath), utf16BePath, multilineUnicode, "UTF-16 BE BOM");

        // 5. UTF-32 LE with BOM
        string utf32LePath = Path.Combine(root, "utf32-le.txt");
        File.WriteAllText(utf32LePath, multilineUnicode, new UTF32Encoding(false, true));
        AssertTxtFileAndTextFormats(new ConfirmedDropData(utf32LePath), utf32LePath, multilineUnicode, "UTF-32 LE BOM");

        // 6. UTF-32 BE with BOM
        string utf32BePath = Path.Combine(root, "utf32-be.txt");
        File.WriteAllText(utf32BePath, multilineUnicode, new UTF32Encoding(true, true));
        AssertTxtFileAndTextFormats(new ConfirmedDropData(utf32BePath), utf32BePath, multilineUnicode, "UTF-32 BE BOM");

        // 7. Empty 0-byte .txt file
        string emptyPath = Path.Combine(root, "empty.txt");
        File.WriteAllBytes(emptyPath, new byte[0]);
        AssertTxtFileAndTextFormats(new ConfirmedDropData(emptyPath), emptyPath, string.Empty, "empty txt");
    }

    static void TestNonTxtAndFallbackCases(string root)
    {
        // 1. Non-.txt files with plain text content must remain FileDrop-only
        string[] nonTxtNames = new[] { "note.md", "data.csv", "app.log", "photo.png", "double.txt.bak", "noext" };
        for (int i = 0; i < nonTxtNames.Length; i++)
        {
            string p = Path.Combine(root, nonTxtNames[i]);
            File.WriteAllText(p, "plain text inside " + nonTxtNames[i], new UTF8Encoding(false));
            AssertFileDropOnly(new ConfirmedDropData(p), p, "non-txt " + nonTxtNames[i]);
            Assert(ConfirmedDropData.CreateTextOnly(p) == null, "CreateTextOnly rejects non-txt " + nonTxtNames[i]);
        }

        // 2. Directory ending in .txt must remain FileDrop-only
        string dirTxt = Path.Combine(root, "folder.txt");
        Directory.CreateDirectory(dirTxt);
        AssertFileDropOnly(new ConfirmedDropData(dirTxt), dirTxt, "directory .txt");
        Assert(ConfirmedDropData.CreateTextOnly(dirTxt) == null, "CreateTextOnly rejects directory .txt");

        // 3. Binary .txt files (NUL bytes, PNG header bytes, invalid UTF-8, truncated UTF-16 BOM)
        string nulBin = Path.Combine(root, "nul.txt");
        File.WriteAllBytes(nulBin, new byte[] { 0x61, 0x62, 0x00, 0x63 });
        AssertFileDropOnly(new ConfirmedDropData(nulBin), nulBin, "NUL binary .txt");
        Assert(ConfirmedDropData.CreateTextOnly(nulBin) == null, "CreateTextOnly rejects NUL binary .txt");

        string pngBin = Path.Combine(root, "fake-png.txt");
        File.WriteAllBytes(pngBin, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        AssertFileDropOnly(new ConfirmedDropData(pngBin), pngBin, "PNG control-byte .txt");
        Assert(ConfirmedDropData.CreateTextOnly(pngBin) == null, "CreateTextOnly rejects PNG control-byte .txt");

        string badUtf8 = Path.Combine(root, "bad-utf8.txt");
        File.WriteAllBytes(badUtf8, new byte[] { 0xC3, 0x28, 0x80, 0xFF });
        AssertFileDropOnly(new ConfirmedDropData(badUtf8), badUtf8, "invalid UTF-8 .txt");
        Assert(ConfirmedDropData.CreateTextOnly(badUtf8) == null, "CreateTextOnly rejects invalid UTF-8 .txt");

        string badUtf16 = Path.Combine(root, "bad-utf16.txt");
        File.WriteAllBytes(badUtf16, new byte[] { 0xFF, 0xFE, 0x41 });
        AssertFileDropOnly(new ConfirmedDropData(badUtf16), badUtf16, "truncated UTF-16 .txt");
        Assert(ConfirmedDropData.CreateTextOnly(badUtf16) == null, "CreateTextOnly rejects truncated UTF-16 .txt");

        // 4. Unreadable / exclusively locked .txt falls back without throwing or blocking
        string lockedPath = Path.Combine(root, "locked.txt");
        File.WriteAllText(lockedPath, "locked content", new UTF8Encoding(false));
        using (FileStream locker = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertFileDropOnly(new ConfirmedDropData(lockedPath), lockedPath, "exclusively locked .txt");
            Assert(ConfirmedDropData.CreateTextOnly(lockedPath) == null, "CreateTextOnly rejects locked .txt");
        }

        // 5. Oversized .txt falls back rapidly without reading unbounded bytes
        string oversizedPath = Path.Combine(root, "oversized.txt");
        using (FileStream fs = new FileStream(oversizedPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] chunk = new byte[4096];
            for (int i = 0; i < chunk.Length; i++)
                chunk[i] = (byte)'a';
            int remaining = ConfirmedDropData.MaxTextBytes + 1;
            while (remaining > 0)
            {
                int write = Math.Min(chunk.Length, remaining);
                fs.Write(chunk, 0, write);
                remaining -= write;
            }
        }
        Stopwatch sw = Stopwatch.StartNew();
        ConfirmedDropData oversizedData = new ConfirmedDropData(oversizedPath);
        DataObject oversizedTextOnly = ConfirmedDropData.CreateTextOnly(oversizedPath);
        sw.Stop();
        Assert(sw.ElapsedMilliseconds < 500, "oversized check stays fast (" + sw.ElapsedMilliseconds + "ms)");
        AssertFileDropOnly(oversizedData, oversizedPath, "oversized .txt");
        Assert(oversizedTextOnly == null, "CreateTextOnly rejects oversized .txt");
    }

    static void AssertPlainTextOnlyObject(DataObject textOnly, string expectedText, string label)
    {
        Assert(textOnly != null, label + ": DataObject is non-null");

        // Must expose NO FileDrop / CF_HDROP / System.String / OLE objects
        Assert(!textOnly.GetDataPresent(DataFormats.FileDrop), label + ": exposes no FileDrop");
        Assert(!textOnly.ContainsFileDropList(), label + ": ContainsFileDropList is false");
        Assert(!textOnly.GetDataPresent("System.String"), label + ": exposes no System.String");

        string[] managedFalse = textOnly.GetFormats(false);
        string[] managedTrue = textOnly.GetFormats(true);
        string[] managedDefault = textOnly.GetFormats();
        Assert(managedFalse.Length == 2 && managedFalse[0] == DataFormats.UnicodeText && managedFalse[1] == DataFormats.Text,
            label + ": GetFormats(false) must be strictly [UnicodeText, Text]");
        Assert(managedTrue.Length == 2 && managedTrue[0] == DataFormats.UnicodeText && managedTrue[1] == DataFormats.Text,
            label + ": GetFormats(true) must be strictly [UnicodeText, Text]");
        Assert(managedDefault.Length == 2 && managedDefault[0] == DataFormats.UnicodeText && managedDefault[1] == DataFormats.Text,
            label + ": GetFormats() must be strictly [UnicodeText, Text]");

        // Managed UnicodeText & Text
        Assert(textOnly.ContainsText(), label + ": ContainsText");
        Assert(textOnly.GetText() == expectedText, label + ": GetText");
        Assert(textOnly.GetDataPresent(DataFormats.UnicodeText), label + ": GetDataPresent(UnicodeText)");
        Assert(textOnly.GetDataPresent(DataFormats.Text), label + ": GetDataPresent(Text)");
        Assert((textOnly.GetData(DataFormats.UnicodeText) as string) == expectedText, label + ": GetData(UnicodeText)");
        Assert((textOnly.GetData(DataFormats.Text) as string) == expectedText, label + ": GetData(Text)");

        // Native COM formats: strictly CF_UNICODETEXT then CF_TEXT
        List<short> cfs = ReadNativeFormats(textOnly);
        Assert(cfs.Count == 2 && cfs[0] == CF_UNICODETEXT && cfs[1] == CF_TEXT,
            label + ": native formats must be strictly [CF_UNICODETEXT, CF_TEXT]");

        ComIDataObject com = (ComIDataObject)textOnly;
        FORMATETC hdropFmt = MakeFormat(CF_HDROP);
        Assert(com.QueryGetData(ref hdropFmt) != S_OK, label + ": QueryGetData(CF_HDROP) rejected");
        Assert(ReadNativeUnicodeText(com) == expectedText, label + ": native CF_UNICODETEXT");
        Assert(ReadNativeAnsiText(com) != null, label + ": native CF_TEXT");
    }

    static void TestCreateTextOnly(string root)
    {
        Assert(ConfirmedDropData.CreateTextOnly(null) == null, "CreateTextOnly(null) -> null");
        Assert(ConfirmedDropData.CreateTextOnly("   ") == null, "CreateTextOnly(whitespace) -> null");
        Assert(ConfirmedDropData.CreateTextOnly(Path.Combine(root, "missing.txt")) == null, "CreateTextOnly(missing) -> null");

        string sample = "Line 1 \u00E9\r\nLine 2 \u65E5\u672C\u8A9E \uD83D\uDE80";
        string path = Path.Combine(root, "text-only.txt");
        File.WriteAllText(path, sample, new UTF8Encoding(true));

        DataObject textOnly = ConfirmedDropData.CreateTextOnly(path);
        AssertPlainTextOnlyObject(textOnly, sample, "CreateTextOnly(.txt)");
    }

    static void TestFbnoteTextOnly(string root)
    {
        Assert(ConfirmedDropData.CreateTextOnly(Path.Combine(root, "missing.fbnote")) == null, "CreateTextOnly(missing.fbnote) -> null");

        string sample = "Note line 1 \u00E9\u00E0\u00FC\r\nNote line 2 \u4E16\u754C \uD83D\uDE80";
        string notePath = Path.Combine(root, "snippet.fbnote");
        File.WriteAllText(notePath, sample, new UTF8Encoding(false));
        AssertPlainTextOnlyObject(ConfirmedDropData.CreateTextOnly(notePath), sample, "CreateTextOnly(.fbnote)");

        string upperNotePath = Path.Combine(root, "upper.FBNOTE");
        File.WriteAllText(upperNotePath, sample, new UTF8Encoding(false));
        AssertPlainTextOnlyObject(ConfirmedDropData.CreateTextOnly(upperNotePath), sample, "CreateTextOnly(.FBNOTE)");

        string emptyNotePath = Path.Combine(root, "empty.fbnote");
        File.WriteAllBytes(emptyNotePath, new byte[0]);
        AssertPlainTextOnlyObject(ConfirmedDropData.CreateTextOnly(emptyNotePath), string.Empty, "empty .fbnote");

        // Notes support pasted sizes beyond the 1 MiB .txt limit
        int largeBytesTarget = ConfirmedDropData.MaxTextBytes + 256 * 1024;
        StringBuilder sb = new StringBuilder(largeBytesTarget + 64);
        string block = "Note-chunk-\u00E9-\u65E5\u672C\u8A9E\r\n";
        while (Encoding.UTF8.GetByteCount(sb.ToString()) <= largeBytesTarget)
            sb.Append(block);
        string largeText = sb.ToString();
        string largeNotePath = Path.Combine(root, "large.fbnote");
        File.WriteAllText(largeNotePath, largeText, new UTF8Encoding(false));
        Assert(new FileInfo(largeNotePath).Length > ConfirmedDropData.MaxTextBytes, "large .fbnote exceeds 1 MiB");
        AssertPlainTextOnlyObject(ConfirmedDropData.CreateTextOnly(largeNotePath), largeText, "large >1MiB .fbnote");

        // Invalid UTF-8, directory, locked, and oversized >MaxNoteBytes .fbnote return null
        string badUtf8Note = Path.Combine(root, "bad-utf8.fbnote");
        File.WriteAllBytes(badUtf8Note, new byte[] { 0xC3, 0x28, 0x80, 0xFF });
        Assert(ConfirmedDropData.CreateTextOnly(badUtf8Note) == null, "CreateTextOnly rejects invalid UTF-8 .fbnote");

        string dirNote = Path.Combine(root, "folder.fbnote");
        Directory.CreateDirectory(dirNote);
        Assert(ConfirmedDropData.CreateTextOnly(dirNote) == null, "CreateTextOnly rejects directory .fbnote");

        string lockedNote = Path.Combine(root, "locked.fbnote");
        File.WriteAllText(lockedNote, "locked note", new UTF8Encoding(false));
        using (FileStream locker = new FileStream(lockedNote, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert(ConfirmedDropData.CreateTextOnly(lockedNote) == null, "CreateTextOnly rejects locked .fbnote");
        }

        string oversizedNote = Path.Combine(root, "oversized.fbnote");
        using (FileStream fs = new FileStream(oversizedNote, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] chunk = new byte[65536];
            for (int i = 0; i < chunk.Length; i++)
                chunk[i] = (byte)'n';
            int remaining = ConfirmedDropData.MaxNoteBytes + 1;
            while (remaining > 0)
            {
                int write = Math.Min(chunk.Length, remaining);
                fs.Write(chunk, 0, write);
                remaining -= write;
            }
        }
        Stopwatch sw = Stopwatch.StartNew();
        DataObject oversizedNoteObj = ConfirmedDropData.CreateTextOnly(oversizedNote);
        sw.Stop();
        Assert(sw.ElapsedMilliseconds < 500, "oversized .fbnote check stays fast (" + sw.ElapsedMilliseconds + "ms)");
        Assert(oversizedNoteObj == null, "CreateTextOnly rejects >MaxNoteBytes .fbnote");
    }

    static void TestComSimulatedSuccess()
    {
        // 1. Native COM vtable Logical Performed DropEffect = COPY (moveable HGLOBAL, fRelease=true)
        ConfirmedDropData d1 = new ConfirmedDropData(@"C:\test\a.txt");
        FORMATETC fmt1 = MakeFormat("Logical Performed DropEffect");
        STGMEDIUM med1 = new STGMEDIUM();
        med1.tymed = TYMED.TYMED_HGLOBAL;
        med1.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        int hr1 = CallNativeComSetData(d1, ref fmt1, ref med1, true);
        Assert(hr1 == S_OK, "Logical Performed DropEffect COPY HR == S_OK");
        Assert(d1.CopyConfirmed, "Logical Performed DropEffect COPY confirms");

        // 2. Native COM vtable Paste Succeeded = COPY (fixed HGLOBAL, fRelease=false -> caller retains & frees)
        ConfirmedDropData d2 = new ConfirmedDropData(@"C:\test\b.txt");
        FORMATETC fmt2 = MakeFormat("Paste Succeeded");
        IntPtr fixedHandle = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(fixedHandle, unchecked((int)DROPEFFECT_COPY));
        STGMEDIUM med2 = new STGMEDIUM();
        med2.tymed = TYMED.TYMED_HGLOBAL;
        med2.unionmember = fixedHandle;
        try
        {
            int hr2 = CallNativeComSetData(d2, ref fmt2, ref med2, false);
            Assert(hr2 == S_OK, "Paste Succeeded COPY HR == S_OK");
            Assert(d2.CopyConfirmed, "Paste Succeeded COPY confirms");
            Assert(med2.tymed == TYMED.TYMED_HGLOBAL && Marshal.ReadInt32(fixedHandle) == 1,
                "fRelease=false preserves caller ownership");
        }
        finally
        {
            Marshal.FreeHGlobal(fixedHandle);
        }

        // 3. Managed ComTypes.IDataObject interface with fRelease=true clears STGMEDIUM
        ConfirmedDropData d3 = new ConfirmedDropData(@"C:\test\c.txt");
        FORMATETC fmt3 = MakeFormat("Paste Succeeded");
        STGMEDIUM med3 = new STGMEDIUM();
        med3.tymed = TYMED.TYMED_HGLOBAL;
        med3.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        ((ComIDataObject)d3).SetData(ref fmt3, ref med3, true);
        Assert(d3.CopyConfirmed, "Managed ComTypes SetData Paste Succeeded confirms");
        Assert(med3.tymed == TYMED.TYMED_NULL && med3.unionmember == IntPtr.Zero,
            "fRelease=true releases STGMEDIUM");
    }

    static void TestCancelAndNonConfirmation()
    {
        // No receipt at all
        ConfirmedDropData noReceipt = new ConfirmedDropData(@"C:\test\noreceipt.txt");
        Assert(!noReceipt.CopyConfirmed, "no receipt stays unconfirmed");

        // Preferred DropEffect = COPY must NOT confirm
        ConfirmedDropData pref = new ConfirmedDropData(@"C:\test\pref.txt");
        FORMATETC prefFmt = MakeFormat("Preferred DropEffect");
        STGMEDIUM prefMed = new STGMEDIUM();
        prefMed.tymed = TYMED.TYMED_HGLOBAL;
        prefMed.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        Assert(CallNativeComSetData(pref, ref prefFmt, ref prefMed, true) == S_OK, "Preferred DropEffect HR == S_OK");
        Assert(!pref.CopyConfirmed, "Preferred DropEffect COPY must NOT confirm");

        // Performed DropEffect = COPY alone must NOT confirm
        ConfirmedDropData perf = new ConfirmedDropData(@"C:\test\perf.txt");
        FORMATETC perfFmt = MakeFormat("Performed DropEffect");
        STGMEDIUM perfMed = new STGMEDIUM();
        perfMed.tymed = TYMED.TYMED_HGLOBAL;
        perfMed.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        Assert(CallNativeComSetData(perf, ref perfFmt, ref perfMed, true) == S_OK, "Performed DropEffect HR == S_OK");
        Assert(!perf.CopyConfirmed, "Performed DropEffect COPY alone must NOT confirm");

        // Non-COPY logical/paste effects must NOT confirm
        uint[] nonCopyEffects = new[]
        {
            DROPEFFECT_NONE,
            DROPEFFECT_MOVE,
            DROPEFFECT_LINK,
            DROPEFFECT_COPY | DROPEFFECT_MOVE,
            DROPEFFECT_COPY | DROPEFFECT_SCROLL,
            0x12345678u
        };
        string[] receiptFormats = new[] { "Logical Performed DropEffect", "Paste Succeeded" };
        for (int f = 0; f < receiptFormats.Length; f++)
        {
            for (int e = 0; e < nonCopyEffects.Length; e++)
            {
                ConfirmedDropData d = new ConfirmedDropData(@"C:\test\noncopy.txt");
                FORMATETC fmt = MakeFormat(receiptFormats[f]);
                STGMEDIUM med = new STGMEDIUM();
                med.tymed = TYMED.TYMED_HGLOBAL;
                med.unionmember = AllocMoveableDword(nonCopyEffects[e]);
                Assert(CallNativeComSetData(d, ref fmt, ref med, true) == S_OK, "non-copy receipt HR == S_OK");
                Assert(!d.CopyConfirmed, receiptFormats[f] + " effect " + nonCopyEffects[e] + " must NOT confirm");
            }
        }

        // Subsequent cancel receipt clears prior confirmation conservatively;
        // subsequent Preferred DropEffect does not clobber valid receipt.
        ConfirmedDropData seq = new ConfirmedDropData(@"C:\test\seq.txt");
        FORMATETC logicalFmt = MakeFormat("Logical Performed DropEffect");
        STGMEDIUM okMed = new STGMEDIUM();
        okMed.tymed = TYMED.TYMED_HGLOBAL;
        okMed.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        Assert(CallNativeComSetData(seq, ref logicalFmt, ref okMed, true) == S_OK, "initial COPY");
        Assert(seq.CopyConfirmed, "initial COPY confirmed");

        STGMEDIUM prefNoneMed = new STGMEDIUM();
        prefNoneMed.tymed = TYMED.TYMED_HGLOBAL;
        prefNoneMed.unionmember = AllocMoveableDword(DROPEFFECT_NONE);
        Assert(CallNativeComSetData(seq, ref prefFmt, ref prefNoneMed, true) == S_OK, "Preferred DropEffect NONE");
        Assert(seq.CopyConfirmed, "Preferred DropEffect does not clear confirmed receipt");

        STGMEDIUM cancelMed = new STGMEDIUM();
        cancelMed.tymed = TYMED.TYMED_HGLOBAL;
        cancelMed.unionmember = AllocMoveableDword(DROPEFFECT_NONE);
        Assert(CallNativeComSetData(seq, ref logicalFmt, ref cancelMed, true) == S_OK, "cancel Logical Performed DropEffect");
        Assert(!seq.CopyConfirmed, "subsequent NONE receipt clears confirmation");
    }

    static void TestMalformedAndOwnershipFailures()
    {
        // 1. Wrong TYMED in FORMATETC (caller keeps ownership even with fRelease=true)
        ConfirmedDropData d1 = new ConfirmedDropData(@"C:\test\bad1.txt");
        FORMATETC badTymedFmt = MakeFormat("Logical Performed DropEffect", TYMED.TYMED_ISTREAM, DVASPECT.DVASPECT_CONTENT, -1);
        IntPtr h1 = AllocMoveableDword(DROPEFFECT_COPY);
        STGMEDIUM m1 = new STGMEDIUM();
        m1.tymed = TYMED.TYMED_HGLOBAL;
        m1.unionmember = h1;
        try
        {
            Assert(CallNativeComSetData(d1, ref badTymedFmt, ref m1, true) == DV_E_TYMED, "bad FORMATETC tymed -> DV_E_TYMED");
            Assert(!d1.CopyConfirmed, "bad FORMATETC tymed unconfirmed");
        }
        finally
        {
            GlobalFree(h1);
        }

        // 2. Wrong TYMED in STGMEDIUM
        ConfirmedDropData d2 = new ConfirmedDropData(@"C:\test\bad2.txt");
        FORMATETC goodFmt = MakeFormat("Logical Performed DropEffect");
        STGMEDIUM badMedTymed = new STGMEDIUM();
        badMedTymed.tymed = TYMED.TYMED_NULL;
        badMedTymed.unionmember = IntPtr.Zero;
        Assert(CallNativeComSetData(d2, ref goodFmt, ref badMedTymed, false) == DV_E_TYMED, "bad STGMEDIUM tymed -> DV_E_TYMED");
        Assert(!d2.CopyConfirmed, "bad STGMEDIUM tymed unconfirmed");

        // 3. Wrong aspect
        ConfirmedDropData d3 = new ConfirmedDropData(@"C:\test\bad3.txt");
        FORMATETC badAspectFmt = MakeFormat("Paste Succeeded", TYMED.TYMED_HGLOBAL, DVASPECT.DVASPECT_THUMBNAIL, -1);
        IntPtr h3 = AllocMoveableDword(DROPEFFECT_COPY);
        STGMEDIUM m3 = new STGMEDIUM();
        m3.tymed = TYMED.TYMED_HGLOBAL;
        m3.unionmember = h3;
        try
        {
            Assert(CallNativeComSetData(d3, ref badAspectFmt, ref m3, true) == DV_E_DVASPECT, "bad aspect -> DV_E_DVASPECT");
            Assert(!d3.CopyConfirmed, "bad aspect unconfirmed");
        }
        finally
        {
            GlobalFree(h3);
        }

        // 4. Wrong lindex
        ConfirmedDropData d4 = new ConfirmedDropData(@"C:\test\bad4.txt");
        FORMATETC badLindexFmt = MakeFormat("Paste Succeeded", TYMED.TYMED_HGLOBAL, DVASPECT.DVASPECT_CONTENT, 1);
        IntPtr h4 = AllocMoveableDword(DROPEFFECT_COPY);
        STGMEDIUM m4 = new STGMEDIUM();
        m4.tymed = TYMED.TYMED_HGLOBAL;
        m4.unionmember = h4;
        try
        {
            Assert(CallNativeComSetData(d4, ref badLindexFmt, ref m4, true) == DV_E_LINDEX, "bad lindex -> DV_E_LINDEX");
            Assert(!d4.CopyConfirmed, "bad lindex unconfirmed");
        }
        finally
        {
            GlobalFree(h4);
        }

        // 5. Null HGLOBAL
        ConfirmedDropData d5 = new ConfirmedDropData(@"C:\test\bad5.txt");
        STGMEDIUM nullMed = new STGMEDIUM();
        nullMed.tymed = TYMED.TYMED_HGLOBAL;
        nullMed.unionmember = IntPtr.Zero;
        Assert(CallNativeComSetData(d5, ref goodFmt, ref nullMed, true) == DV_E_STGMEDIUM, "null HGLOBAL -> DV_E_STGMEDIUM");
        Assert(!d5.CopyConfirmed, "null HGLOBAL unconfirmed");

        // 6. Undersized HGLOBAL (2 bytes) - must reject before reading 4-byte DWORD and caller retains ownership
        ConfirmedDropData d6 = new ConfirmedDropData(@"C:\test\bad6.txt");
        IntPtr tiny = Marshal.AllocHGlobal(2);
        STGMEDIUM tinyMed = new STGMEDIUM();
        tinyMed.tymed = TYMED.TYMED_HGLOBAL;
        tinyMed.unionmember = tiny;
        try
        {
            Assert(CallNativeComSetData(d6, ref goodFmt, ref tinyMed, true) == DV_E_STGMEDIUM, "2-byte HGLOBAL -> DV_E_STGMEDIUM");
            Assert(!d6.CopyConfirmed, "2-byte HGLOBAL unconfirmed");
        }
        finally
        {
            Marshal.FreeHGlobal(tiny);
        }

        // 7. Zero-size discarded GlobalAlloc(GHND, 0)
        ConfirmedDropData d7 = new ConfirmedDropData(@"C:\test\bad7.txt");
        IntPtr zeroAlloc = GlobalAlloc(GHND, UIntPtr.Zero);
        STGMEDIUM zeroMed = new STGMEDIUM();
        zeroMed.tymed = TYMED.TYMED_HGLOBAL;
        zeroMed.unionmember = zeroAlloc;
        try
        {
            Assert(CallNativeComSetData(d7, ref goodFmt, ref zeroMed, true) == DV_E_STGMEDIUM, "0-byte HGLOBAL -> DV_E_STGMEDIUM");
            Assert(!d7.CopyConfirmed, "0-byte HGLOBAL unconfirmed");
        }
        finally
        {
            if (zeroAlloc != IntPtr.Zero)
                GlobalFree(zeroAlloc);
        }

        // 8. Unknown format -> DV_E_FORMATETC and caller keeps ownership
        ConfirmedDropData d8 = new ConfirmedDropData(@"C:\test\bad8.txt");
        FORMATETC unknownFmt = MakeFormat("Unknown Custom Drop Format");
        IntPtr h8 = AllocMoveableDword(DROPEFFECT_COPY);
        STGMEDIUM m8 = new STGMEDIUM();
        m8.tymed = TYMED.TYMED_HGLOBAL;
        m8.unionmember = h8;
        try
        {
            Assert(CallNativeComSetData(d8, ref unknownFmt, ref m8, true) == DV_E_FORMATETC, "unknown format -> DV_E_FORMATETC");
            Assert(!d8.CopyConfirmed, "unknown format unconfirmed");
        }
        finally
        {
            GlobalFree(h8);
        }

        // 9. Prior confirmation cleared conservatively if subsequent receipt is malformed
        ConfirmedDropData d9 = new ConfirmedDropData(@"C:\test\bad9.txt");
        STGMEDIUM validMed = new STGMEDIUM();
        validMed.tymed = TYMED.TYMED_HGLOBAL;
        validMed.unionmember = AllocMoveableDword(DROPEFFECT_COPY);
        Assert(CallNativeComSetData(d9, ref goodFmt, ref validMed, true) == S_OK && d9.CopyConfirmed, "prior receipt confirmed");

        IntPtr tinyAfter = Marshal.AllocHGlobal(2);
        STGMEDIUM tinyAfterMed = new STGMEDIUM();
        tinyAfterMed.tymed = TYMED.TYMED_HGLOBAL;
        tinyAfterMed.unionmember = tinyAfter;
        try
        {
            Assert(CallNativeComSetData(d9, ref goodFmt, ref tinyAfterMed, true) == DV_E_STGMEDIUM, "malformed after valid -> DV_E_STGMEDIUM");
            Assert(!d9.CopyConfirmed, "malformed receipt clears prior confirmation conservatively");
        }
        finally
        {
            Marshal.FreeHGlobal(tinyAfter);
        }
    }

    [STAThread]
    static void Main()
    {
        uint clipSeqBefore = GetClipboardSequenceNumber();
        string tempRoot = Path.Combine(Path.GetTempPath(), "drop-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestConstructorValidation();
            TestNormalFileDropReads();
            TestTxtFormatsAndBoms(tempRoot);
            TestNonTxtAndFallbackCases(tempRoot);
            TestCreateTextOnly(tempRoot);
            TestFbnoteTextOnly(tempRoot);
            TestComSimulatedSuccess();
            TestCancelAndNonConfirmation();
            TestMalformedAndOwnershipFailures();
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); }
            catch { }
        }
        uint clipSeqAfter = GetClipboardSequenceNumber();
        Assert(clipSeqBefore == clipSeqAfter, "drag data operations must not modify user clipboard");
        Console.WriteLine("PASS ConfirmedDropData COM receipt, validation, ownership, FileDrop and txt plain-text tests");
    }
}
