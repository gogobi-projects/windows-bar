using System;
using System.Collections.Generic;
using System.Collections.Specialized;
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

    static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    static FORMATETC MakeFormat(string formatName)
    {
        return MakeFormat(formatName, TYMED.TYMED_HGLOBAL, DVASPECT.DVASPECT_CONTENT, -1);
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

        ComIDataObject com = (ComIDataObject)data;
        FORMATETC hdropFmt = new FORMATETC();
        hdropFmt.cfFormat = 15; // CF_HDROP
        hdropFmt.dwAspect = DVASPECT.DVASPECT_CONTENT;
        hdropFmt.lindex = -1;
        hdropFmt.tymed = TYMED.TYMED_HGLOBAL;
        Assert(com.QueryGetData(ref hdropFmt) == S_OK, "COM QueryGetData(CF_HDROP)");

        IEnumFORMATETC enumFmt = com.EnumFormatEtc(DATADIR.DATADIR_GET);
        FORMATETC[] arr = new FORMATETC[1];
        int[] fetched = new int[1];
        List<short> cfList = new List<short>();
        while (enumFmt.Next(1, arr, fetched) == S_OK && fetched[0] == 1)
            cfList.Add(arr[0].cfFormat);
        Assert(cfList.Contains(15), "COM EnumFormatEtc contains CF_HDROP");

        STGMEDIUM med;
        com.GetData(ref hdropFmt, out med);
        try
        {
            Assert(med.tymed == TYMED.TYMED_HGLOBAL && med.unionmember != IntPtr.Zero, "COM GetData CF_HDROP medium");
            uint count = DragQueryFile(med.unionmember, 0xFFFFFFFFu, null, 0);
            Assert(count == 1u, "DragQueryFile count == 1");
            StringBuilder sb = new StringBuilder(512);
            uint len = DragQueryFile(med.unionmember, 0u, sb, sb.Capacity);
            Assert(len > 0 && sb.ToString() == samplePath, "DragQueryFile returns path");
        }
        finally
        {
            ReleaseStgMedium(ref med);
        }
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
        TestConstructorValidation();
        TestNormalFileDropReads();
        TestComSimulatedSuccess();
        TestCancelAndNonConfirmation();
        TestMalformedAndOwnershipFailures();
        Console.WriteLine("PASS ConfirmedDropData COM receipt, validation, ownership and FileDrop tests");
    }
}
