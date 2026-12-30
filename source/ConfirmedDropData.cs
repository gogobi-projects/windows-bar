using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Forms;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

/// <summary>
/// OLE DataObject carrying a FileDrop path that confirms copy completion only
/// when Windows Shell sends an explicit completed COPY receipt via COM SetData.
/// </summary>
internal sealed class ConfirmedDropData : DataObject, ComIDataObject
{
    const uint DropEffectCopy = 1u;

    const int DV_E_FORMATETC = unchecked((int)0x80040064);
    const int DV_E_STGMEDIUM = unchecked((int)0x80040066);
    const int DV_E_LINDEX = unchecked((int)0x80040068);
    const int DV_E_TYMED = unchecked((int)0x80040069);
    const int DV_E_DVASPECT = unchecked((int)0x8004006B);

    static readonly ushort LogicalPerformedDropEffectFormat =
        unchecked((ushort)DataFormats.GetFormat("Logical Performed DropEffect").Id);
    static readonly ushort PasteSucceededFormat =
        unchecked((ushort)DataFormats.GetFormat("Paste Succeeded").Id);
    static readonly ushort PreferredDropEffectFormat =
        unchecked((ushort)DataFormats.GetFormat("Preferred DropEffect").Id);
    static readonly ushort PerformedDropEffectFormat =
        unchecked((ushort)DataFormats.GetFormat("Performed DropEffect").Id);

    readonly ComIDataObject innerCom;
    bool copyConfirmed;

    [DllImport("kernel32.dll")]
    static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("ole32.dll")]
    static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    public ConfirmedDropData(string path)
        : this(CreateInnerDataObject(path))
    {
    }

    ConfirmedDropData(DataObject inner)
        : base((object)inner)
    {
        this.innerCom = inner;
    }

    static DataObject CreateInnerDataObject(string path)
    {
        if (path == null)
            throw new ArgumentNullException("path");
        if (path.Trim().Length == 0)
            throw new ArgumentException("Drop path must not be empty.", "path");
        return new DataObject(DataFormats.FileDrop, new[] { path });
    }

    public bool CopyConfirmed
    {
        get { return copyConfirmed; }
    }

    void ComIDataObject.GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        innerCom.GetData(ref format, out medium);
    }

    void ComIDataObject.GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
    {
        innerCom.GetDataHere(ref format, ref medium);
    }

    int ComIDataObject.QueryGetData(ref FORMATETC format)
    {
        return innerCom.QueryGetData(ref format);
    }

    int ComIDataObject.GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        return innerCom.GetCanonicalFormatEtc(ref formatIn, out formatOut);
    }

    void ComIDataObject.SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        ushort cf = unchecked((ushort)formatIn.cfFormat);
        bool isReceipt = cf == LogicalPerformedDropEffectFormat || cf == PasteSucceededFormat;
        bool isNonReceiptShellEffect = cf == PreferredDropEffectFormat || cf == PerformedDropEffectFormat;

        if (!isReceipt && !isNonReceiptShellEffect)
            throw new COMException("Unsupported clipboard format.", DV_E_FORMATETC);

        try
        {
            if (formatIn.dwAspect != DVASPECT.DVASPECT_CONTENT)
                throw new COMException("Unsupported aspect.", DV_E_DVASPECT);

            if (formatIn.lindex != -1 && formatIn.lindex != 0)
                throw new COMException("Unsupported lindex.", DV_E_LINDEX);

            if ((formatIn.tymed & TYMED.TYMED_HGLOBAL) == 0 || medium.tymed != TYMED.TYMED_HGLOBAL)
                throw new COMException("Unsupported TYMED; expected TYMED_HGLOBAL.", DV_E_TYMED);

            uint effect = ReadDropEffectDword(medium.unionmember);
            if (isReceipt)
                copyConfirmed = (effect == DropEffectCopy);
        }
        catch
        {
            if (isReceipt)
                copyConfirmed = false;
            throw;
        }

        if (release)
        {
            ReleaseStgMedium(ref medium);
            medium.tymed = TYMED.TYMED_NULL;
            medium.unionmember = IntPtr.Zero;
            medium.pUnkForRelease = null;
        }
    }

    static uint ReadDropEffectDword(IntPtr hGlobal)
    {
        if (hGlobal == IntPtr.Zero)
            throw new COMException("Null HGLOBAL handle.", DV_E_STGMEDIUM);

        ulong size = GlobalSize(hGlobal).ToUInt64();
        if (size < 4UL)
            throw new COMException("HGLOBAL payload too small for DWORD drop effect.", DV_E_STGMEDIUM);

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
            throw new COMException("Unable to lock HGLOBAL.", DV_E_STGMEDIUM);

        try
        {
            return unchecked((uint)Marshal.ReadInt32(ptr));
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    IEnumFORMATETC ComIDataObject.EnumFormatEtc(DATADIR direction)
    {
        return innerCom.EnumFormatEtc(direction);
    }

    int ComIDataObject.DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        return innerCom.DAdvise(ref pFormatetc, advf, adviseSink, out connection);
    }

    void ComIDataObject.DUnadvise(int connection)
    {
        innerCom.DUnadvise(connection);
    }

    int ComIDataObject.EnumDAdvise(out IEnumSTATDATA enumAdvise)
    {
        return innerCom.EnumDAdvise(out enumAdvise);
    }
}
