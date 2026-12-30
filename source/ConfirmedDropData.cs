using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Text;
using System.Windows.Forms;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

/// <summary>
/// OLE DataObject carrying a FileDrop path (and plain text for eligible .txt files)
/// that confirms copy completion only when Windows Shell sends an explicit completed
/// COPY receipt via COM SetData.
/// </summary>
internal sealed class ConfirmedDropData : DataObject, ComIDataObject
{
    internal const int MaxTextBytes = 1024 * 1024;
    internal const int MaxNoteBytes = 32 * 1024 * 1024;

    const uint DropEffectCopy = 1u;

    const int S_OK = 0;
    const int S_FALSE = 1;
    const int E_INVALIDARG = unchecked((int)0x80070057);
    const int DV_E_FORMATETC = unchecked((int)0x80040064);
    const int DV_E_STGMEDIUM = unchecked((int)0x80040066);
    const int DV_E_LINDEX = unchecked((int)0x80040068);
    const int DV_E_TYMED = unchecked((int)0x80040069);
    const int DV_E_DVASPECT = unchecked((int)0x8004006B);

    const ushort CfText = 1;
    const ushort CfUnicodeText = 13;
    const ushort CfHdrop = 15;

    static readonly ushort FileNameWFormat =
        unchecked((ushort)DataFormats.GetFormat("FileNameW").Id);
    static readonly ushort FileNameFormat =
        unchecked((ushort)DataFormats.GetFormat("FileName").Id);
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

    static public DataObject CreateTextOnly(string path)
    {
        if (path == null || path.Trim().Length == 0)
            return null;

        string ext = Path.GetExtension(path);
        string text = null;
        if (string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
            text = TryReadPlainText(path);
        else if (string.Equals(ext, ".fbnote", StringComparison.OrdinalIgnoreCase))
            text = TryReadNoteText(path);

        if (text == null)
            return null;

        return new PlainTextDropData(text);
    }

    static DataObject CreateInnerDataObject(string path)
    {
        if (path == null)
            throw new ArgumentNullException("path");
        if (path.Trim().Length == 0)
            throw new ArgumentException("Drop path must not be empty.", "path");

        DataObject inner = new DataObject();
        inner.SetData(DataFormats.FileDrop, true, new[] { path });

        string text = TryReadPlainText(path);
        if (text != null)
        {
            inner.SetData(DataFormats.UnicodeText, false, text);
            inner.SetData(DataFormats.Text, false, text);
        }

        return inner;
    }

    static byte[] TryReadBoundedBytes(string path, int maxBytes, out int length)
    {
        length = 0;
        if (path == null || path.Trim().Length == 0)
            return null;

        try
        {
            FileInfo info = new FileInfo(path);
            if (!info.Exists)
                return null;

            FileAttributes attrs = info.Attributes;
            if ((attrs & (FileAttributes.Directory | FileAttributes.Offline)) != 0)
                return null;

            long fileLength = info.Length;
            if (fileLength > maxBytes)
                return null;

            using (FileStream fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan))
            {
                int initialCap = fileLength > 0 && fileLength <= maxBytes
                    ? (int)fileLength + 1
                    : 4096;
                byte[] buffer = new byte[Math.Min(maxBytes + 1, initialCap)];
                int totalRead = 0;

                while (true)
                {
                    int space = buffer.Length - totalRead;
                    if (space == 0)
                    {
                        if (buffer.Length > maxBytes)
                            return null;
                        int nextSize = Math.Min(maxBytes + 1, buffer.Length * 2);
                        byte[] grown = new byte[nextSize];
                        Buffer.BlockCopy(buffer, 0, grown, 0, totalRead);
                        buffer = grown;
                        space = buffer.Length - totalRead;
                    }

                    int read = fs.Read(buffer, totalRead, space);
                    if (read <= 0)
                        break;

                    totalRead += read;
                    if (totalRead > maxBytes)
                        return null;
                }

                length = totalRead;
                return buffer;
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (SecurityException)
        {
            return null;
        }
    }

    static string TryReadPlainText(string path)
    {
        if (path == null || !string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
            return null;

        int length;
        byte[] bytes = TryReadBoundedBytes(path, MaxTextBytes, out length);
        if (bytes == null)
            return null;

        return DecodePlainText(bytes, length);
    }

    static string TryReadNoteText(string path)
    {
        if (path == null || !string.Equals(Path.GetExtension(path), ".fbnote", StringComparison.OrdinalIgnoreCase))
            return null;

        int length;
        byte[] bytes = TryReadBoundedBytes(path, MaxNoteBytes, out length);
        if (bytes == null)
            return null;

        if (length == 0)
            return string.Empty;

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, 0, length);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    static string DecodePlainText(byte[] bytes, int length)
    {
        if (length == 0)
            return string.Empty;

        Encoding encoding = null;
        int offset = 0;

        if (length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            encoding = new UTF32Encoding(true, false, true);
            offset = 4;
        }
        else if (length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            encoding = new UTF32Encoding(false, false, true);
            offset = 4;
        }
        else if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = new UTF8Encoding(false, true);
            offset = 3;
        }
        else if (length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encoding = new UnicodeEncoding(true, false, true);
            offset = 2;
        }
        else if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = new UnicodeEncoding(false, false, true);
            offset = 2;
        }
        else
        {
            if (ContainsDisallowedControlByte(bytes, length))
                return null;
            encoding = new UTF8Encoding(false, true);
        }

        string decoded;
        try
        {
            decoded = encoding.GetString(bytes, offset, length - offset);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (ContainsDisallowedControlChar(decoded))
            return null;

        return decoded;
    }

    static bool ContainsDisallowedControlByte(byte[] bytes, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte b = bytes[i];
            if ((b < 0x20 && b != 0x09 && b != 0x0A && b != 0x0D) || b == 0x7F)
                return true;
        }
        return false;
    }

    static bool ContainsDisallowedControlChar(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((c < ' ' && c != '\t' && c != '\n' && c != '\r') || c == '\x007F')
                return true;
        }
        return false;
    }

    static int GetManagedFormatRank(string format)
    {
        if (string.Equals(format, DataFormats.FileDrop, StringComparison.Ordinal))
            return 0;
        if (string.Equals(format, "FileNameW", StringComparison.Ordinal))
            return 1;
        if (string.Equals(format, "FileName", StringComparison.Ordinal))
            return 2;
        if (string.Equals(format, DataFormats.UnicodeText, StringComparison.Ordinal))
            return 3;
        if (string.Equals(format, DataFormats.Text, StringComparison.Ordinal))
            return 4;
        return 5;
    }

    static int GetComFormatRank(FORMATETC format)
    {
        ushort cf = unchecked((ushort)format.cfFormat);
        if (cf == CfHdrop)
            return 0;
        if (cf == FileNameWFormat)
            return 1;
        if (cf == FileNameFormat)
            return 2;
        if (cf == CfUnicodeText)
            return 3;
        if (cf == CfText)
            return 4;
        return 5;
    }

    static string[] OrderManagedFormats(string[] formats)
    {
        if (formats == null || formats.Length <= 1)
            return formats;

        string[] ordered = new string[formats.Length];
        Array.Copy(formats, ordered, formats.Length);
        Array.Sort(ordered, delegate(string a, string b)
        {
            int ra = GetManagedFormatRank(a);
            int rb = GetManagedFormatRank(b);
            if (ra != rb)
                return ra.CompareTo(rb);
            return Array.IndexOf(formats, a).CompareTo(Array.IndexOf(formats, b));
        });
        return ordered;
    }

    public override string[] GetFormats()
    {
        return OrderManagedFormats(base.GetFormats());
    }

    public override string[] GetFormats(bool autoConvert)
    {
        return OrderManagedFormats(base.GetFormats(autoConvert));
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

    static IEnumFORMATETC OrderComEnumFormatEtc(IEnumFORMATETC innerEnum)
    {
        if (innerEnum == null)
            return null;

        List<FORMATETC> items = new List<FORMATETC>();
        FORMATETC[] buf = new FORMATETC[1];
        int[] fetched = new int[1];
        while (innerEnum.Next(1, buf, fetched) == S_OK && fetched[0] == 1)
            items.Add(buf[0]);

        if (items.Count <= 1)
            return new OrderedEnumFormatEtc(items.ToArray(), 0);

        FORMATETC[] original = items.ToArray();
        FORMATETC[] sorted = new FORMATETC[original.Length];
        Array.Copy(original, sorted, original.Length);
        int[] indices = new int[original.Length];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = i;

        Array.Sort(indices, delegate(int ia, int ib)
        {
            int ra = GetComFormatRank(original[ia]);
            int rb = GetComFormatRank(original[ib]);
            if (ra != rb)
                return ra.CompareTo(rb);
            return ia.CompareTo(ib);
        });

        for (int i = 0; i < indices.Length; i++)
            sorted[i] = original[indices[i]];

        return new OrderedEnumFormatEtc(sorted, 0);
    }

    IEnumFORMATETC ComIDataObject.EnumFormatEtc(DATADIR direction)
    {
        IEnumFORMATETC innerEnum = innerCom.EnumFormatEtc(direction);
        if (direction != DATADIR.DATADIR_GET || innerEnum == null)
            return innerEnum;

        return OrderComEnumFormatEtc(innerEnum);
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

    sealed class PlainTextDropData : DataObject, ComIDataObject
    {
        readonly ComIDataObject innerCom;

        public PlainTextDropData(string text)
            : this(CreatePlainTextInner(text))
        {
        }

        PlainTextDropData(DataObject inner)
            : base((object)inner)
        {
            this.innerCom = inner;
        }

        static DataObject CreatePlainTextInner(string text)
        {
            DataObject inner = new DataObject();
            inner.SetData(DataFormats.UnicodeText, false, text);
            inner.SetData(DataFormats.Text, false, text);
            return inner;
        }

        public override string[] GetFormats()
        {
            return OrderManagedFormats(base.GetFormats());
        }

        public override string[] GetFormats(bool autoConvert)
        {
            return OrderManagedFormats(base.GetFormats(autoConvert));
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
            innerCom.SetData(ref formatIn, ref medium, release);
        }

        IEnumFORMATETC ComIDataObject.EnumFormatEtc(DATADIR direction)
        {
            IEnumFORMATETC innerEnum = innerCom.EnumFormatEtc(direction);
            if (direction != DATADIR.DATADIR_GET || innerEnum == null)
                return innerEnum;

            return OrderComEnumFormatEtc(innerEnum);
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

    sealed class OrderedEnumFormatEtc : IEnumFORMATETC
    {
        readonly FORMATETC[] items;
        int index;

        public OrderedEnumFormatEtc(FORMATETC[] items, int index)
        {
            this.items = items;
            this.index = index;
        }

        public int Next(int celt, FORMATETC[] rgelt, int[] pceltFetched)
        {
            if (celt < 0 || (celt > 0 && rgelt == null))
                return E_INVALIDARG;

            int available = items.Length - index;
            int count = Math.Min(celt, available);
            for (int i = 0; i < count; i++)
                rgelt[i] = items[index + i];
            index += count;

            if (pceltFetched != null && pceltFetched.Length > 0)
                pceltFetched[0] = count;

            return count == celt ? S_OK : S_FALSE;
        }

        public int Skip(int celt)
        {
            if (celt < 0)
                return E_INVALIDARG;

            int available = items.Length - index;
            if (celt <= available)
            {
                index += celt;
                return S_OK;
            }

            index = items.Length;
            return S_FALSE;
        }

        public int Reset()
        {
            index = 0;
            return S_OK;
        }

        public void Clone(out IEnumFORMATETC newEnum)
        {
            newEnum = new OrderedEnumFormatEtc(items, index);
        }
    }
}
