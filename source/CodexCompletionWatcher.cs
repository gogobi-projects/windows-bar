using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class CodexCompletionWatcher : IDisposable
{
    const string ProviderSourceName = "Codex";
    const int MaxPreviewLength = 140;
    const int PreviewCaptureChars = 512;
    const int ReadChunkSize = 16384;
    const int MaxBytesPerFileTurn = 262144;
    const int WatcherBufferSize = 65536;
    const int BootstrapPollMs = 250;
    const int PartialLinePollMs = 100;
    const int ActiveHandlePollMs = 200;
    const int MaxActiveWatchFiles = 32;
    const int ActiveWatchIdleMinutes = 15;
    const int RecentBaselineMinutes = 30;
    const int RetryWaitMs = 100;
    const int MaxRetryCount = 5;
    const int DisposeJoinMs = 2000;
    const int CaptureCapacity = 32;

    static readonly byte[] KeyType = Encoding.ASCII.GetBytes("type");
    static readonly byte[] KeyPayload = Encoding.ASCII.GetBytes("payload");
    static readonly byte[] KeyStatus = Encoding.ASCII.GetBytes("status");
    static readonly byte[] KeyOutcome = Encoding.ASCII.GetBytes("outcome");
    static readonly byte[] KeyError = Encoding.ASCII.GetBytes("error");
    static readonly byte[] KeyCanceled = Encoding.ASCII.GetBytes("canceled");
    static readonly byte[] KeyCancelled = Encoding.ASCII.GetBytes("cancelled");
    static readonly byte[] KeyAborted = Encoding.ASCII.GetBytes("aborted");
    static readonly byte[] KeyFailed = Encoding.ASCII.GetBytes("failed");
    static readonly byte[] KeyReason = Encoding.ASCII.GetBytes("reason");
    static readonly byte[] KeyLastAgentMessage = Encoding.ASCII.GetBytes("last_agent_message");

    static readonly byte[] ValEventMsg = Encoding.ASCII.GetBytes("event_msg");
    static readonly byte[] ValTaskComplete = Encoding.ASCII.GetBytes("task_complete");

    static readonly Regex MarkdownImageRegex = new Regex(@"!\[([^\[\]]*)\]\([^()\r\n]*\)");
    static readonly Regex MarkdownLinkRegex = new Regex(@"\[([^\[\]]+)\]\([^()\r\n]*\)");
    static readonly Regex MarkdownItalicRegex = new Regex(@"(?<![A-Za-z0-9])\*([^\s*](?:[^*]*[^\s*])?)\*(?![A-Za-z0-9])");
    static readonly Regex PemBlockRegex = new Regex(@"-----BEGIN\s+[A-Z0-9 ]+-----.*", RegexOptions.IgnoreCase);
    static readonly Regex UrlCredsRegex = new Regex(@"://[^/\s:@]+:[^/\s@]+@");
    static readonly Regex UrlQuerySecretRegex = new Regex(
        @"([?&](?:token|access_token|refresh_token|id_token|api_key|apikey|secret|password|passwd|pwd|sig|signature|auth|key)=)[^&\s]+",
        RegexOptions.IgnoreCase);
    static readonly Regex AuthHeaderRegex = new Regex(
        @"\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.IgnoreCase);
    static readonly Regex KnownSecretTokenRegex = new Regex(
        @"\b(?:sk-(?:proj|ant|live|test|svcacct|admin)-[A-Za-z0-9_-]{6,}|sk-[A-Za-z0-9_-]{12,}|(?:pk|rk)_(?:live|test)_[A-Za-z0-9_]{8,}|(?:gh[pousr]|github_pat)_[A-Za-z0-9_]{10,}|xox[abprs]-[A-Za-z0-9-]{10,}|A(?:KIA|SIA)[0-9A-Z]{12,}|AIza[0-9A-Za-z_-]{16,}|ya29\.[0-9A-Za-z_-]{12,}|glpat-[0-9A-Za-z_-]{10,}|(?:npm|hf)_[A-Za-z0-9]{10,}|pypi-[A-Za-z0-9_-]{10,}|whsec_[A-Za-z0-9_-]{10,}|SG\.[0-9A-Za-z_-]{10,}(?:\.[0-9A-Za-z_-]+)?|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?)");
    static readonly Regex KeyValueSecretRegex = new Regex(
        @"\b((?:[A-Za-z0-9_]*(?:api_?key|secret(?:_?key)?|access_?token|refresh_?token|auth_?token|client_?secret|private_?key|webhook_?secret|connection_?string|password|passwd|pwd)|token|secret)\s*[:=]\s*)(?:""([^""\r\n]*)""|'([^'\r\n]*)'|([^\s,;\]\)}]+))",
        RegexOptions.IgnoreCase);
    static readonly Regex OpaqueTokenRegex = new Regex(@"(?<![A-Za-z0-9+/=_-])[A-Za-z0-9+/=_-]{32,}(?![A-Za-z0-9+/=_-])");

    static readonly byte[][] FailureStatusValues = new byte[][]
    {
        Encoding.ASCII.GetBytes("failed"),
        Encoding.ASCII.GetBytes("failure"),
        Encoding.ASCII.GetBytes("error"),
        Encoding.ASCII.GetBytes("errored"),
        Encoding.ASCII.GetBytes("canceled"),
        Encoding.ASCII.GetBytes("cancelled"),
        Encoding.ASCII.GetBytes("aborted"),
        Encoding.ASCII.GetBytes("interrupted"),
        Encoding.ASCII.GetBytes("timeout"),
        Encoding.ASCII.GetBytes("timed_out"),
        Encoding.ASCII.GetBytes("rejected")
    };

    enum KeyKind
    {
        None = 0,
        Type,
        Payload,
        Status,
        Outcome,
        Error,
        CanceledFlag,
        Reason,
        LastAgentMessage
    }

    enum StringRole
    {
        Skip = 0,
        Key,
        Value,
        Preview
    }

    enum JsonState
    {
        LineStart = 0,
        ExpectKeyOrEnd,
        AfterKey,
        ExpectValue,
        ExpectValueOrEnd,
        AfterValue,
        InString,
        InPrimitive,
        AfterRoot,
        IgnoreLine
    }

    sealed class FileState
    {
        public long Offset;
        public int BomStage;
        public int RetryCount;
        public long LastGrowthUtcTicks;
        public LineEnvelopeScanner Partial;

        public FileState(long initialOffset, bool atStartOfFile, long nowUtcTicks)
        {
            Offset = initialOffset;
            BomStage = atStartOfFile ? 0 : 3;
            LastGrowthUtcTicks = nowUtcTicks;
        }
    }

    struct BaselineEntry
    {
        public readonly string Path;
        public readonly long Length;
        public readonly bool IsRecent;

        public BaselineEntry(string path, long length, bool isRecent)
        {
            Path = path;
            Length = length;
            IsRecent = isRecent;
        }
    }

    // Streaming structural JSON envelope scanner: keeps O(1) metadata state per incomplete line
    // and skips prompt, tool output, and response text bytes without copying or storing them.
    sealed class LineEnvelopeScanner
    {
        const byte ContainerObject = 1;
        const byte ContainerArray = 2;

        JsonState state;
        JsonState afterStringState;
        StringRole stringRole;
        KeyKind currentKey;
        bool inPayload;
        bool expectKeyAfterComma;
        bool malformed;

        bool escapeNext;
        int unicodeRemaining;
        int unicodeAccum;

        readonly byte[] capture = new byte[CaptureCapacity];
        int captureLen;
        bool captureActive;
        bool captureOverflow;

        readonly bool capturePreview;
        readonly char[] previewChars;
        int previewLen;
        int utf8CodePoint;
        int utf8Remaining;

        byte[] containers = new byte[32];
        int depth;

        public bool RootIsEventMsg;
        public bool PayloadIsTaskComplete;
        public bool HasFailureOrCancel;

        public bool IsAtLineStart
        {
            get { return state == JsonState.LineStart && depth == 0 && !malformed; }
        }

        public LineEnvelopeScanner(bool capturePreview)
        {
            this.capturePreview = capturePreview;
            if (capturePreview)
            {
                previewChars = new char[PreviewCaptureChars];
            }
            Reset();
        }

        public LineEnvelopeScanner Clone()
        {
            LineEnvelopeScanner copy = new LineEnvelopeScanner(capturePreview);
            copy.state = state;
            copy.afterStringState = afterStringState;
            copy.stringRole = stringRole;
            copy.currentKey = currentKey;
            copy.inPayload = inPayload;
            copy.expectKeyAfterComma = expectKeyAfterComma;
            copy.malformed = malformed;
            copy.escapeNext = escapeNext;
            copy.unicodeRemaining = unicodeRemaining;
            copy.unicodeAccum = unicodeAccum;
            Buffer.BlockCopy(capture, 0, copy.capture, 0, captureLen);
            copy.captureLen = captureLen;
            copy.captureActive = captureActive;
            copy.captureOverflow = captureOverflow;
            if (capturePreview && previewLen > 0)
            {
                Array.Copy(previewChars, 0, copy.previewChars, 0, previewLen);
                copy.previewLen = previewLen;
            }
            copy.utf8CodePoint = utf8CodePoint;
            copy.utf8Remaining = utf8Remaining;
            if (copy.containers.Length < containers.Length)
            {
                copy.containers = new byte[containers.Length];
            }
            Buffer.BlockCopy(containers, 0, copy.containers, 0, depth);
            copy.depth = depth;
            copy.RootIsEventMsg = RootIsEventMsg;
            copy.PayloadIsTaskComplete = PayloadIsTaskComplete;
            copy.HasFailureOrCancel = HasFailureOrCancel;
            return copy;
        }

        public void Reset()
        {
            state = JsonState.LineStart;
            afterStringState = JsonState.LineStart;
            stringRole = StringRole.Skip;
            currentKey = KeyKind.None;
            inPayload = false;
            expectKeyAfterComma = false;
            malformed = false;
            escapeNext = false;
            unicodeRemaining = 0;
            unicodeAccum = 0;
            captureLen = 0;
            captureActive = false;
            captureOverflow = false;
            if (previewChars != null && previewLen > 0)
            {
                Array.Clear(previewChars, 0, previewLen);
            }
            previewLen = 0;
            utf8CodePoint = 0;
            utf8Remaining = 0;
            depth = 0;
            RootIsEventMsg = false;
            PayloadIsTaskComplete = false;
            HasFailureOrCancel = false;
        }

        public string BuildCleanPreview()
        {
            if (!capturePreview || previewLen <= 0)
            {
                return string.Empty;
            }
            return CleanPreview(previewChars, previewLen);
        }

        public bool FeedByte(byte b)
        {
            if (b == (byte)'\n')
            {
                if (state == JsonState.InPrimitive)
                {
                    FinalizePrimitive();
                    state = JsonState.AfterValue;
                }
                return !malformed && depth == 0 && state == JsonState.AfterRoot;
            }

            if (state == JsonState.IgnoreLine)
            {
                return false;
            }

            if (state == JsonState.InString)
            {
                ConsumeStringByte(b);
                return false;
            }

            if (state == JsonState.InPrimitive)
            {
                if (IsWhitespace(b) || b == (byte)',' || b == (byte)'}' || b == (byte)']')
                {
                    FinalizePrimitive();
                    state = JsonState.AfterValue;
                }
                else
                {
                    CaptureByte(b);
                    return false;
                }
            }

            if (IsWhitespace(b))
            {
                return false;
            }

            switch (state)
            {
                case JsonState.LineStart:
                    if (b == (byte)'{')
                    {
                        PushContainer(ContainerObject);
                        expectKeyAfterComma = false;
                        state = JsonState.ExpectKeyOrEnd;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.ExpectKeyOrEnd:
                    if (b == (byte)'"')
                    {
                        BeginString(StringRole.Key, depth == 1 || (depth == 2 && inPayload), JsonState.AfterKey);
                    }
                    else if (b == (byte)'}' && !expectKeyAfterComma)
                    {
                        PopObject();
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterKey:
                    if (b == (byte)':')
                    {
                        state = JsonState.ExpectValue;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.ExpectValue:
                case JsonState.ExpectValueOrEnd:
                    if (state == JsonState.ExpectValueOrEnd && b == (byte)']')
                    {
                        PopArray();
                        break;
                    }
                    if (b == (byte)'"')
                    {
                        if (capturePreview && depth == 2 && inPayload && currentKey == KeyKind.LastAgentMessage)
                        {
                            BeginPreviewString(JsonState.AfterValue);
                        }
                        else
                        {
                            bool shouldCapture = IsTrackedScalarKeyAtCurrentDepth();
                            BeginString(shouldCapture ? StringRole.Value : StringRole.Skip, shouldCapture, JsonState.AfterValue);
                        }
                    }
                    else if (b == (byte)'{')
                    {
                        if (depth == 1 && currentKey == KeyKind.Payload)
                        {
                            inPayload = true;
                        }
                        else if (IsTrackedFailureContainerKey())
                        {
                            HasFailureOrCancel = true;
                        }
                        PushContainer(ContainerObject);
                        expectKeyAfterComma = false;
                        state = JsonState.ExpectKeyOrEnd;
                    }
                    else if (b == (byte)'[')
                    {
                        if (IsTrackedFailureContainerKey())
                        {
                            HasFailureOrCancel = true;
                        }
                        PushContainer(ContainerArray);
                        state = JsonState.ExpectValueOrEnd;
                    }
                    else if (IsPrimitiveStart(b))
                    {
                        captureLen = 0;
                        captureOverflow = false;
                        captureActive = IsTrackedScalarKeyAtCurrentDepth();
                        CaptureByte(b);
                        state = JsonState.InPrimitive;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterValue:
                    if (b == (byte)',')
                    {
                        byte top = PeekContainer();
                        if (top == ContainerObject)
                        {
                            expectKeyAfterComma = true;
                            state = JsonState.ExpectKeyOrEnd;
                        }
                        else if (top == ContainerArray)
                        {
                            state = JsonState.ExpectValue;
                        }
                        else
                        {
                            malformed = true;
                            state = JsonState.IgnoreLine;
                        }
                    }
                    else if (b == (byte)'}' && PeekContainer() == ContainerObject)
                    {
                        PopObject();
                    }
                    else if (b == (byte)']' && PeekContainer() == ContainerArray)
                    {
                        PopArray();
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterRoot:
                    malformed = true;
                    state = JsonState.IgnoreLine;
                    break;
            }

            return false;
        }

        bool IsTrackedScalarKeyAtCurrentDepth()
        {
            if (depth == 1)
            {
                return currentKey != KeyKind.None && currentKey != KeyKind.Payload;
            }
            if (depth == 2 && inPayload)
            {
                return currentKey != KeyKind.None &&
                       currentKey != KeyKind.Payload &&
                       currentKey != KeyKind.LastAgentMessage;
            }
            return false;
        }

        bool IsTrackedFailureContainerKey()
        {
            return (depth == 1 || (depth == 2 && inPayload)) && currentKey == KeyKind.Error;
        }

        void BeginString(StringRole role, bool captureBytes, JsonState nextState)
        {
            stringRole = role;
            afterStringState = nextState;
            captureActive = captureBytes;
            captureLen = 0;
            captureOverflow = false;
            escapeNext = false;
            unicodeRemaining = 0;
            unicodeAccum = 0;
            state = JsonState.InString;
        }

        void BeginPreviewString(JsonState nextState)
        {
            stringRole = StringRole.Preview;
            afterStringState = nextState;
            captureActive = false;
            captureLen = 0;
            captureOverflow = false;
            if (previewChars != null && previewLen > 0)
            {
                Array.Clear(previewChars, 0, previewLen);
            }
            previewLen = 0;
            utf8CodePoint = 0;
            utf8Remaining = 0;
            escapeNext = false;
            unicodeRemaining = 0;
            unicodeAccum = 0;
            state = JsonState.InString;
        }

        void ConsumeStringByte(byte b)
        {
            if (unicodeRemaining > 0)
            {
                int hex = HexValue(b);
                if (hex < 0)
                {
                    malformed = true;
                    state = JsonState.IgnoreLine;
                    return;
                }
                unicodeAccum = (unicodeAccum << 4) | hex;
                unicodeRemaining--;
                if (unicodeRemaining == 0)
                {
                    if (stringRole == StringRole.Preview)
                    {
                        utf8Remaining = 0;
                        if (unicodeAccum >= 0xD800 && unicodeAccum <= 0xDBFF && previewLen + 1 >= PreviewCaptureChars)
                        {
                            return;
                        }
                        AppendPreviewChar((char)unicodeAccum);
                    }
                    else if (unicodeAccum >= 0x20 && unicodeAccum <= 0x7E)
                    {
                        CaptureByte((byte)unicodeAccum);
                    }
                    else
                    {
                        captureOverflow = true;
                    }
                }
                return;
            }

            if (escapeNext)
            {
                escapeNext = false;
                if (b == (byte)'u')
                {
                    unicodeRemaining = 4;
                    unicodeAccum = 0;
                }
                else if (stringRole == StringRole.Preview)
                {
                    utf8Remaining = 0;
                    if (b == (byte)'"' || b == (byte)'\\' || b == (byte)'/')
                    {
                        AppendPreviewChar((char)b);
                    }
                    else if (b == (byte)'n')
                    {
                        AppendPreviewChar('\n');
                    }
                    else if (b == (byte)'r')
                    {
                        AppendPreviewChar('\r');
                    }
                    else if (b == (byte)'t')
                    {
                        AppendPreviewChar('\t');
                    }
                    else if (b == (byte)'b' || b == (byte)'f')
                    {
                        AppendPreviewChar(' ');
                    }
                }
                else if (b == (byte)'"' || b == (byte)'\\' || b == (byte)'/')
                {
                    CaptureByte(b);
                }
                else
                {
                    captureOverflow = true;
                }
                return;
            }

            if (b == (byte)'\\')
            {
                escapeNext = true;
                return;
            }

            if (b == (byte)'"')
            {
                utf8Remaining = 0;
                FinalizeString();
                state = afterStringState;
                return;
            }

            if (b < 0x20)
            {
                malformed = true;
                state = JsonState.IgnoreLine;
                return;
            }

            if (stringRole == StringRole.Preview)
            {
                if (previewLen < PreviewCaptureChars)
                {
                    if (b < 0x80)
                    {
                        utf8Remaining = 0;
                        AppendPreviewChar((char)b);
                    }
                    else
                    {
                        ConsumePreviewUtf8Byte(b);
                    }
                }
                return;
            }

            CaptureByte(b);
        }

        void AppendPreviewChar(char c)
        {
            if (previewChars != null && previewLen < PreviewCaptureChars)
            {
                previewChars[previewLen++] = c;
            }
        }

        void ConsumePreviewUtf8Byte(byte b)
        {
            if (b >= 0x80 && b <= 0xBF)
            {
                if (utf8Remaining > 0)
                {
                    utf8CodePoint = (utf8CodePoint << 6) | (b & 0x3F);
                    utf8Remaining--;
                    if (utf8Remaining == 0)
                    {
                        if (utf8CodePoint <= 0xFFFF)
                        {
                            AppendPreviewChar((char)utf8CodePoint);
                        }
                        else if (utf8CodePoint <= 0x10FFFF && previewLen + 1 < PreviewCaptureChars)
                        {
                            int cp = utf8CodePoint - 0x10000;
                            AppendPreviewChar((char)(0xD800 + (cp >> 10)));
                            AppendPreviewChar((char)(0xDC00 + (cp & 0x3FF)));
                        }
                    }
                }
                return;
            }

            if (b >= 0xC2 && b <= 0xDF)
            {
                utf8Remaining = 1;
                utf8CodePoint = b & 0x1F;
            }
            else if (b >= 0xE0 && b <= 0xEF)
            {
                utf8Remaining = 2;
                utf8CodePoint = b & 0x0F;
            }
            else if (b >= 0xF0 && b <= 0xF4)
            {
                utf8Remaining = 3;
                utf8CodePoint = b & 0x07;
            }
            else
            {
                utf8Remaining = 0;
            }
        }

        void CaptureByte(byte b)
        {
            if (!captureActive || captureOverflow)
            {
                return;
            }
            if (captureLen < CaptureCapacity)
            {
                capture[captureLen++] = b;
            }
            else
            {
                captureOverflow = true;
            }
        }

        void FinalizeString()
        {
            if (stringRole == StringRole.Key)
            {
                currentKey = IdentifyKey();
                return;
            }

            if (stringRole != StringRole.Value)
            {
                return;
            }

            if (depth == 1)
            {
                if (currentKey == KeyKind.Type)
                {
                    RootIsEventMsg = !captureOverflow && EqualsAscii(capture, captureLen, ValEventMsg);
                }
                else if (currentKey == KeyKind.Status || currentKey == KeyKind.Outcome)
                {
                    if (!captureOverflow && IsFailureStatus(capture, captureLen))
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.Error)
                {
                    if (captureOverflow || captureLen > 0)
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.CanceledFlag)
                {
                    if (!captureOverflow && EqualsAsciiIgnoreCase(capture, captureLen, "true"))
                    {
                        HasFailureOrCancel = true;
                    }
                }
            }
            else if (depth == 2 && inPayload)
            {
                if (currentKey == KeyKind.Type)
                {
                    PayloadIsTaskComplete = !captureOverflow && EqualsAscii(capture, captureLen, ValTaskComplete);
                }
                else if (currentKey == KeyKind.Status || currentKey == KeyKind.Outcome || currentKey == KeyKind.Reason)
                {
                    if (!captureOverflow && IsFailureStatus(capture, captureLen))
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.Error)
                {
                    if (captureOverflow || captureLen > 0)
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.CanceledFlag)
                {
                    if (!captureOverflow && EqualsAsciiIgnoreCase(capture, captureLen, "true"))
                    {
                        HasFailureOrCancel = true;
                    }
                }
            }
        }

        void FinalizePrimitive()
        {
            if (!captureActive || captureOverflow)
            {
                return;
            }

            if (currentKey == KeyKind.Error)
            {
                if (!EqualsAscii(capture, captureLen, "null") && !EqualsAscii(capture, captureLen, "false"))
                {
                    HasFailureOrCancel = true;
                }
            }
            else if (currentKey == KeyKind.CanceledFlag)
            {
                if (EqualsAscii(capture, captureLen, "true"))
                {
                    HasFailureOrCancel = true;
                }
            }
        }

        KeyKind IdentifyKey()
        {
            if (captureOverflow)
            {
                return KeyKind.None;
            }
            if (EqualsAscii(capture, captureLen, KeyType)) return KeyKind.Type;
            if (depth == 1 && EqualsAscii(capture, captureLen, KeyPayload)) return KeyKind.Payload;
            if (EqualsAscii(capture, captureLen, KeyStatus)) return KeyKind.Status;
            if (EqualsAscii(capture, captureLen, KeyOutcome)) return KeyKind.Outcome;
            if (EqualsAscii(capture, captureLen, KeyError)) return KeyKind.Error;
            if (EqualsAscii(capture, captureLen, KeyCanceled) ||
                EqualsAscii(capture, captureLen, KeyCancelled) ||
                EqualsAscii(capture, captureLen, KeyAborted) ||
                EqualsAscii(capture, captureLen, KeyFailed))
            {
                return KeyKind.CanceledFlag;
            }
            if (depth == 2 && inPayload)
            {
                if (EqualsAscii(capture, captureLen, KeyReason)) return KeyKind.Reason;
                if (EqualsAscii(capture, captureLen, KeyLastAgentMessage)) return KeyKind.LastAgentMessage;
            }
            return KeyKind.None;
        }

        void PushContainer(byte kind)
        {
            if (depth == containers.Length)
            {
                byte[] grown = new byte[containers.Length * 2];
                Buffer.BlockCopy(containers, 0, grown, 0, containers.Length);
                containers = grown;
            }
            containers[depth++] = kind;
        }

        byte PeekContainer()
        {
            return depth > 0 ? containers[depth - 1] : (byte)0;
        }

        void PopObject()
        {
            if (depth == 2 && inPayload)
            {
                inPayload = false;
            }
            depth--;
            currentKey = KeyKind.None;
            state = depth == 0 ? JsonState.AfterRoot : JsonState.AfterValue;
        }

        void PopArray()
        {
            depth--;
            currentKey = KeyKind.None;
            state = JsonState.AfterValue;
        }

        static bool IsWhitespace(byte b)
        {
            return b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r';
        }

        static bool IsPrimitiveStart(byte b)
        {
            return b == (byte)'t' || b == (byte)'f' || b == (byte)'n' || b == (byte)'-' || (b >= (byte)'0' && b <= (byte)'9');
        }

        static int HexValue(byte b)
        {
            if (b >= (byte)'0' && b <= (byte)'9') return b - (byte)'0';
            if (b >= (byte)'a' && b <= (byte)'f') return 10 + (b - (byte)'a');
            if (b >= (byte)'A' && b <= (byte)'F') return 10 + (b - (byte)'A');
            return -1;
        }

        static bool EqualsAscii(byte[] buf, int len, byte[] expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                if (buf[i] != expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool EqualsAscii(byte[] buf, int len, string expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                if (buf[i] != (byte)expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool EqualsAsciiIgnoreCase(byte[] buf, int len, string expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                byte a = buf[i];
                if (a >= (byte)'A' && a <= (byte)'Z')
                {
                    a = (byte)(a + 32);
                }
                if (a != (byte)expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool IsFailureStatus(byte[] buf, int len)
        {
            for (int i = 0; i < FailureStatusValues.Length; i++)
            {
                byte[] target = FailureStatusValues[i];
                if (len != target.Length)
                {
                    continue;
                }
                bool match = true;
                for (int j = 0; j < len; j++)
                {
                    byte a = buf[j];
                    if (a >= (byte)'A' && a <= (byte)'Z')
                    {
                        a = (byte)(a + 32);
                    }
                    if (a != target[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    return true;
                }
            }
            return false;
        }
    }

    readonly Action completed;
    readonly Action<string, string> completedWithPreview;
    readonly string codexHome;
    readonly string sessionsDir;
    readonly string sessionsPrefix;

    readonly object sync = new object();
    readonly Dictionary<string, FileState> files = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> pendingQueue = new Queue<string>();
    readonly HashSet<string> pendingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> createdDuringBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> activePartialFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> activeWatchFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    readonly Queue<string> retryQueue = new Queue<string>();
    readonly HashSet<string> retrySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
    readonly Thread workerThread;

    FileSystemWatcher sessionsWatcher;
    FileSystemWatcher homeWatcher;
    Timer bootstrapTimer;
    Timer retryTimer;
    bool baselineComplete;
    volatile bool rescanRequested;
    volatile bool rescanFromZero;
    volatile bool disposed;

    public CodexCompletionWatcher(Action completed)
        : this(completed, null)
    {
    }

    public CodexCompletionWatcher(Action<string, string> completed)
        : this(completed, null)
    {
    }

    internal CodexCompletionWatcher(Action completed, string codexHomeOverride)
        : this(ValidateCallback(completed), null, codexHomeOverride)
    {
    }

    internal CodexCompletionWatcher(Action<string, string> completed, string codexHomeOverride)
        : this(null, ValidatePreviewCallback(completed), codexHomeOverride)
    {
    }

    CodexCompletionWatcher(Action completed, Action<string, string> completedWithPreview, string codexHomeOverride)
    {
        this.completed = completed;
        this.completedWithPreview = completedWithPreview;
        codexHome = ResolveCodexHome(codexHomeOverride);
        sessionsDir = Path.GetFullPath(Path.Combine(codexHome, "sessions"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        sessionsPrefix = sessionsDir + Path.DirectorySeparatorChar;

        InitializeWatchersAndBaseline();

        workerThread = new Thread(WorkerLoop);
        workerThread.IsBackground = true;
        workerThread.Name = "CodexCompletionWatcher";
        workerThread.Start();
    }

    static Action ValidateCallback(Action completed)
    {
        if (completed == null)
        {
            throw new ArgumentNullException("completed");
        }
        return completed;
    }

    static Action<string, string> ValidatePreviewCallback(Action<string, string> completed)
    {
        if (completed == null)
        {
            throw new ArgumentNullException("completed");
        }
        return completed;
    }

    static string ResolveCodexHome(string codexHomeOverride)
    {
        string candidate = codexHomeOverride;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Environment.GetEnvironmentVariable("CODEX_HOME");
        }
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            string cleaned = candidate.Trim().Trim('"');
            if (!string.IsNullOrEmpty(cleaned))
            {
                return Path.GetFullPath(cleaned);
            }
        }
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Path.Combine(userProfile, ".codex"));
    }

    void InitializeWatchersAndBaseline()
    {
        if (Directory.Exists(sessionsDir))
        {
            TryStartSessionsWatcher();
            RecordInitialBaseline();
            return;
        }

        lock (sync)
        {
            baselineComplete = true;
        }

        TryStartHomeWatcher();
        bootstrapTimer = new Timer(OnBootstrapTick, null, BootstrapPollMs, BootstrapPollMs);
    }

    void TryStartSessionsWatcher()
    {
        if (disposed || sessionsWatcher != null || !Directory.Exists(sessionsDir))
        {
            return;
        }

        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(sessionsDir, "*");
            watcher.IncludeSubdirectories = true;
            watcher.InternalBufferSize = WatcherBufferSize;
            watcher.NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
            watcher.Created += OnSessionFsEvent;
            watcher.Changed += OnSessionFsEvent;
            watcher.Renamed += OnSessionRenamed;
            watcher.Error += OnSessionWatcherError;
            watcher.EnableRaisingEvents = true;

            lock (sync)
            {
                if (disposed || sessionsWatcher != null)
                {
                    watcher.Dispose();
                    return;
                }
                sessionsWatcher = watcher;
            }
        }
        catch
        {
            if (watcher != null)
            {
                try { watcher.Dispose(); } catch { }
            }
        }
    }

    void TryStartHomeWatcher()
    {
        if (disposed || homeWatcher != null || !Directory.Exists(codexHome))
        {
            return;
        }

        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(codexHome, "sessions");
            watcher.IncludeSubdirectories = false;
            watcher.NotifyFilter = NotifyFilters.DirectoryName;
            watcher.Created += OnHomeSessionsCreated;
            watcher.Renamed += OnHomeSessionsCreated;
            watcher.EnableRaisingEvents = true;

            lock (sync)
            {
                if (disposed || homeWatcher != null || sessionsWatcher != null)
                {
                    watcher.Dispose();
                    return;
                }
                homeWatcher = watcher;
            }
        }
        catch
        {
            if (watcher != null)
            {
                try { watcher.Dispose(); } catch { }
            }
        }
    }

    void OnHomeSessionsCreated(object sender, FileSystemEventArgs e)
    {
        TryAttachAfterSessionsCreated();
    }

    void OnBootstrapTick(object state)
    {
        TryAttachAfterSessionsCreated();
    }

    void TryAttachAfterSessionsCreated()
    {
        if (disposed)
        {
            return;
        }

        if (!Directory.Exists(sessionsDir))
        {
            if (homeWatcher == null && Directory.Exists(codexHome))
            {
                TryStartHomeWatcher();
            }
            return;
        }

        TryStartSessionsWatcher();

        FileSystemWatcher oldHomeWatcher = null;
        Timer oldTimer = null;
        lock (sync)
        {
            if (sessionsWatcher == null)
            {
                return;
            }
            oldHomeWatcher = homeWatcher;
            homeWatcher = null;
            oldTimer = bootstrapTimer;
            bootstrapTimer = null;
        }

        if (oldHomeWatcher != null)
        {
            try { oldHomeWatcher.Dispose(); } catch { }
        }
        if (oldTimer != null)
        {
            try { oldTimer.Dispose(); } catch { }
        }

        rescanFromZero = true;
        rescanRequested = true;
        SafeWake();
    }

    void RecordInitialBaseline()
    {
        List<BaselineEntry> snapshot = new List<BaselineEntry>();
        EnumerateRolloutMetadata(snapshot);
        long nowTicks = DateTime.UtcNow.Ticks;

        lock (sync)
        {
            for (int i = 0; i < snapshot.Count; i++)
            {
                BaselineEntry entry = snapshot[i];
                if (!createdDuringBaseline.Contains(entry.Path) && !files.ContainsKey(entry.Path))
                {
                    files[entry.Path] = new FileState(entry.Length, entry.Length == 0, nowTicks);
                    if (entry.IsRecent)
                    {
                        TrackActiveWatchFileLocked(entry.Path);
                    }
                }
            }
            baselineComplete = true;
            createdDuringBaseline.Clear();
        }
    }

    void EnumerateRolloutMetadata(List<BaselineEntry> results)
    {
        DateTime recentCutoff = DateTime.UtcNow.AddMinutes(-RecentBaselineMinutes);
        foreach (string path in EnumerateRolloutPaths())
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    continue;
                }
                bool isRecent = fi.LastWriteTimeUtc >= recentCutoff;
                long length = isRecent ? QueryLiveFileLength(path, fi.Length) : fi.Length;
                results.Add(new BaselineEntry(path, length, isRecent));
            }
            catch
            {
            }
        }
    }

    static long QueryLiveFileLength(string path, long fallbackLength)
    {
        try
        {
            using (FileStream fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.None))
            {
                return fs.Length;
            }
        }
        catch
        {
            return fallbackLength;
        }
    }

    IEnumerable<string> EnumerateRolloutPaths()
    {
        IEnumerable<string> yearDirs;
        try
        {
            if (!Directory.Exists(sessionsDir))
            {
                yield break;
            }
            yearDirs = Directory.EnumerateDirectories(sessionsDir);
        }
        catch
        {
            yield break;
        }

        foreach (string yearDir in yearDirs)
        {
            if (!IsDigits(Path.GetFileName(yearDir), 4)) continue;

            IEnumerable<string> monthDirs;
            try { monthDirs = Directory.EnumerateDirectories(yearDir); }
            catch { continue; }

            foreach (string monthDir in monthDirs)
            {
                if (!IsDigits(Path.GetFileName(monthDir), 2)) continue;

                IEnumerable<string> dayDirs;
                try { dayDirs = Directory.EnumerateDirectories(monthDir); }
                catch { continue; }

                foreach (string dayDir in dayDirs)
                {
                    if (!IsDigits(Path.GetFileName(dayDir), 2)) continue;

                    IEnumerable<string> rolloutFiles;
                    try { rolloutFiles = Directory.EnumerateFiles(dayDir, "rollout-*.jsonl"); }
                    catch { continue; }

                    foreach (string file in rolloutFiles)
                    {
                        if (IsRolloutFileName(Path.GetFileName(file)))
                        {
                            yield return file;
                        }
                    }
                }
            }
        }
    }

    void OnSessionFsEvent(object sender, FileSystemEventArgs e)
    {
        if (disposed || e == null || string.IsNullOrEmpty(e.FullPath))
        {
            return;
        }

        string fullPath = e.FullPath;
        if (IsMatchingRolloutPath(fullPath))
        {
            EnqueuePath(fullPath, e.ChangeType == WatcherChangeTypes.Created);
            return;
        }

        if (e.ChangeType == WatcherChangeTypes.Created && IsDayDirectoryPath(fullPath))
        {
            EnqueueDayDirectory(fullPath);
        }
    }

    void OnSessionRenamed(object sender, RenamedEventArgs e)
    {
        if (disposed || e == null || string.IsNullOrEmpty(e.FullPath))
        {
            return;
        }

        if (IsMatchingRolloutPath(e.FullPath))
        {
            EnqueuePath(e.FullPath, true);
        }
        else if (IsDayDirectoryPath(e.FullPath))
        {
            EnqueueDayDirectory(e.FullPath);
        }
    }

    void OnSessionWatcherError(object sender, ErrorEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (!Directory.Exists(sessionsDir))
        {
            FileSystemWatcher stale = null;
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }
                stale = sessionsWatcher;
                sessionsWatcher = null;
                if (bootstrapTimer == null)
                {
                    bootstrapTimer = new Timer(OnBootstrapTick, null, BootstrapPollMs, BootstrapPollMs);
                }
            }
            if (stale != null)
            {
                try { stale.Dispose(); } catch { }
            }
            TryStartHomeWatcher();
            return;
        }

        rescanFromZero = true;
        rescanRequested = true;
        SafeWake();
    }

    void EnqueueDayDirectory(string dayDir)
    {
        try
        {
            if (!Directory.Exists(dayDir))
            {
                return;
            }
            foreach (string file in Directory.EnumerateFiles(dayDir, "rollout-*.jsonl"))
            {
                if (IsMatchingRolloutPath(file))
                {
                    EnqueuePath(file, true);
                }
            }
        }
        catch
        {
        }
    }

    void EnqueuePath(string fullPath, bool isCreateOrRename)
    {
        if (disposed)
        {
            return;
        }

        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            if (!baselineComplete && isCreateOrRename)
            {
                createdDuringBaseline.Add(fullPath);
            }
            TrackActiveWatchFileLocked(fullPath);
            if (pendingSet.Add(fullPath))
            {
                pendingQueue.Enqueue(fullPath);
            }
        }
        SafeWake();
    }

    void TrackActiveWatchFileLocked(string path)
    {
        if (activeWatchFiles.Contains(path))
        {
            return;
        }
        if (activeWatchFiles.Count >= MaxActiveWatchFiles)
        {
            string oldestPath = null;
            long oldestTicks = long.MaxValue;
            foreach (string existing in activeWatchFiles)
            {
                if (activePartialFiles.Contains(existing))
                {
                    continue;
                }
                FileState st;
                long ticks = files.TryGetValue(existing, out st) ? st.LastGrowthUtcTicks : 0;
                if (ticks < oldestTicks)
                {
                    oldestTicks = ticks;
                    oldestPath = existing;
                }
            }
            if (oldestPath != null)
            {
                activeWatchFiles.Remove(oldestPath);
            }
        }
        if (activeWatchFiles.Count < MaxActiveWatchFiles)
        {
            activeWatchFiles.Add(path);
        }
    }

    void SafeWake()
    {
        if (disposed)
        {
            return;
        }
        try
        {
            wakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    void WorkerLoop()
    {
        byte[] buffer = new byte[ReadChunkSize];
        LineEnvelopeScanner sharedScanner = new LineEnvelopeScanner(completedWithPreview != null);

        while (!disposed)
        {
            if (rescanRequested)
            {
                rescanRequested = false;
                bool startNewAtZero = rescanFromZero;
                rescanFromZero = false;
                PerformRescan(startNewAtZero);
            }

            string nextPath = DequeueNextPath();
            if (nextPath != null)
            {
                ProcessFile(nextPath, buffer, sharedScanner);
                continue;
            }

            int waitMs = GetIdleWaitMs();
            try
            {
                wakeEvent.WaitOne(waitMs);
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (!disposed)
            {
                EnqueueActiveFiles();
            }
        }

        if (Thread.CurrentThread == workerThread)
        {
            try { wakeEvent.Dispose(); } catch { }
        }
    }

    int GetIdleWaitMs()
    {
        lock (sync)
        {
            if (activePartialFiles.Count > 0)
            {
                return PartialLinePollMs;
            }
            return activeWatchFiles.Count > 0 ? ActiveHandlePollMs : Timeout.Infinite;
        }
    }

    void EnqueueActiveFiles()
    {
        long idleCutoffTicks = DateTime.UtcNow.AddMinutes(-ActiveWatchIdleMinutes).Ticks;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            if (activeWatchFiles.Count > 0)
            {
                List<string> stale = null;
                foreach (string path in activeWatchFiles)
                {
                    if (!activePartialFiles.Contains(path))
                    {
                        FileState st;
                        if (files.TryGetValue(path, out st) && st.LastGrowthUtcTicks < idleCutoffTicks)
                        {
                            if (stale == null)
                            {
                                stale = new List<string>();
                            }
                            stale.Add(path);
                            continue;
                        }
                    }
                    if (pendingSet.Add(path))
                    {
                        pendingQueue.Enqueue(path);
                    }
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        activeWatchFiles.Remove(stale[i]);
                    }
                }
            }

            foreach (string path in activePartialFiles)
            {
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                }
            }
        }
    }

    string DequeueNextPath()
    {
        lock (sync)
        {
            if (pendingQueue.Count == 0)
            {
                return null;
            }
            string path = pendingQueue.Dequeue();
            pendingSet.Remove(path);
            return path;
        }
    }

    void PerformRescan(bool startNewAtZero)
    {
        if (!Directory.Exists(sessionsDir))
        {
            return;
        }

        if (sessionsWatcher == null)
        {
            TryStartSessionsWatcher();
        }

        foreach (string path in EnumerateRolloutPaths())
        {
            if (disposed)
            {
                return;
            }

            lock (sync)
            {
                if (!files.ContainsKey(path) && !startNewAtZero)
                {
                    try
                    {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Exists)
                        {
                            long nowTicks = DateTime.UtcNow.Ticks;
                            long len = QueryLiveFileLength(path, fi.Length);
                            files[path] = new FileState(len, len == 0, nowTicks);
                            continue;
                        }
                    }
                    catch
                    {
                        continue;
                    }
                }
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                }
            }
        }
    }

    void ProcessFile(string path, byte[] buffer, LineEnvelopeScanner sharedScanner)
    {
        if (disposed)
        {
            return;
        }

        FileState state;
        long nowUtcTicks = DateTime.UtcNow.Ticks;
        lock (sync)
        {
            if (!files.TryGetValue(path, out state))
            {
                state = new FileState(0, true, nowUtcTicks);
                files[path] = state;
            }
            TrackActiveWatchFileLocked(path);
        }

        int completions = 0;
        List<string> completionPreviews = null;
        bool hasMoreBytes = false;
        bool transientRetry = false;

        try
        {
            using (FileStream fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                ReadChunkSize,
                FileOptions.SequentialScan))
            {
                long length = fs.Length;
                if (length < state.Offset)
                {
                    state.Offset = 0;
                    state.BomStage = 0;
                    state.Partial = null;
                }

                if (state.Offset < length)
                {
                    fs.Seek(state.Offset, SeekOrigin.Begin);
                    LineEnvelopeScanner scanner = state.Partial;
                    if (scanner == null)
                    {
                        sharedScanner.Reset();
                        scanner = sharedScanner;
                    }

                    int bytesThisTurn = 0;
                    while (!disposed && bytesThisTurn < MaxBytesPerFileTurn)
                    {
                        int toRead = Math.Min(buffer.Length, MaxBytesPerFileTurn - bytesThisTurn);
                        int read = fs.Read(buffer, 0, toRead);
                        if (read <= 0)
                        {
                            break;
                        }

                        bytesThisTurn += read;
                        state.Offset += read;

                        for (int i = 0; i < read; i++)
                        {
                            byte b = buffer[i];
                            if (state.BomStage < 3 && ConsumeBomByte(state, b))
                            {
                                continue;
                            }

                            if (scanner.FeedByte(b))
                            {
                                if (scanner.RootIsEventMsg &&
                                    scanner.PayloadIsTaskComplete &&
                                    !scanner.HasFailureOrCancel)
                                {
                                    if (completedWithPreview != null)
                                    {
                                        if (completionPreviews == null)
                                        {
                                            completionPreviews = new List<string>();
                                        }
                                        completionPreviews.Add(scanner.BuildCleanPreview());
                                    }
                                    else
                                    {
                                        completions++;
                                    }
                                }
                                scanner.Reset();
                                state.Partial = null;
                            }
                            else if (b == (byte)'\n')
                            {
                                scanner.Reset();
                                state.Partial = null;
                            }
                        }
                    }

                    if (!scanner.IsAtLineStart)
                    {
                        if (state.Partial == null)
                        {
                            state.Partial = scanner.Clone();
                        }
                    }
                    else
                    {
                        state.Partial = null;
                    }

                    long latestLength = fs.Length;
                    hasMoreBytes = state.Offset < latestLength;
                    if (bytesThisTurn > 0)
                    {
                        state.LastGrowthUtcTicks = DateTime.UtcNow.Ticks;
                    }
                    state.RetryCount = 0;
                }
            }
        }
        catch (FileNotFoundException)
        {
            RemoveMissingFile(path);
            return;
        }
        catch (DirectoryNotFoundException)
        {
            RemoveMissingFile(path);
            return;
        }
        catch (IOException)
        {
            transientRetry = true;
        }
        catch (UnauthorizedAccessException)
        {
            transientRetry = true;
        }

        if (disposed)
        {
            return;
        }

        lock (sync)
        {
            if (state.Partial != null && !hasMoreBytes)
            {
                activePartialFiles.Add(path);
            }
            else
            {
                activePartialFiles.Remove(path);
            }

            if (hasMoreBytes && pendingSet.Add(path))
            {
                pendingQueue.Enqueue(path);
            }
            else if (transientRetry && state.RetryCount < MaxRetryCount)
            {
                state.RetryCount++;
                ScheduleRetry(path);
            }
        }

        if (hasMoreBytes)
        {
            SafeWake();
        }

        int count = completionPreviews != null ? completionPreviews.Count : completions;
        for (int i = 0; i < count; i++)
        {
            if (disposed)
            {
                return;
            }
            try
            {
                if (completedWithPreview != null)
                {
                    completedWithPreview(ProviderSourceName, completionPreviews[i]);
                }
                else
                {
                    completed();
                }
            }
            catch
            {
            }
        }
    }

    static string CleanPreview(char[] chars, int length)
    {
        string stripped = StripAnsiAndControls(chars, length);
        if (stripped.Length == 0)
        {
            return string.Empty;
        }

        string cleaned = CleanMarkdownLines(stripped);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        string safe = RedactSecrets(cleaned);
        if (safe.Length == 0)
        {
            return string.Empty;
        }

        return TruncatePreview(safe);
    }

    static string StripAnsiAndControls(char[] chars, int length)
    {
        StringBuilder sb = new StringBuilder(length);
        int i = 0;
        while (i < length)
        {
            char c = chars[i];
            if (c == '\x1B')
            {
                i++;
                if (i < length && chars[i] == '[')
                {
                    i++;
                    while (i < length && (chars[i] < '@' || chars[i] > '~'))
                    {
                        i++;
                    }
                    if (i < length)
                    {
                        i++;
                    }
                }
                else if (i < length && chars[i] == ']')
                {
                    i++;
                    while (i < length)
                    {
                        if (chars[i] == '\x07')
                        {
                            i++;
                            break;
                        }
                        if (chars[i] == '\x1B' && i + 1 < length && chars[i + 1] == '\\')
                        {
                            i += 2;
                            break;
                        }
                        i++;
                    }
                }
                else if (i < length && chars[i] >= '@' && chars[i] <= '_')
                {
                    i++;
                }
                continue;
            }

            if (c == '\n')
            {
                sb.Append('\n');
            }
            else if (c == '\r' || c == '\t')
            {
                sb.Append(' ');
            }
            else if (IsInvisibleOrControlChar(c))
            {
                // Skip zero-width, bidi override, replacement, and control chars.
            }
            else
            {
                sb.Append(c);
            }
            i++;
        }
        return sb.ToString();
    }

    static bool IsInvisibleOrControlChar(char c)
    {
        if (char.IsControl(c) || c == '\uFFFD' || c == '\uFEFF')
        {
            return true;
        }
        return (c >= '\u200B' && c <= '\u200F') ||
               (c >= '\u202A' && c <= '\u202E') ||
               (c >= '\u2066' && c <= '\u2069');
    }

    static string CleanMarkdownLines(string input)
    {
        string[] lines = input.Split('\n');
        StringBuilder sb = new StringBuilder(input.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || IsFenceDelimiterLine(line))
            {
                continue;
            }

            line = StripMarkdownLinePrefix(line);
            if (line.Length == 0)
            {
                continue;
            }

            line = MarkdownImageRegex.Replace(line, "$1");
            line = MarkdownLinkRegex.Replace(line, "$1");
            line = line.Replace("`", string.Empty)
                       .Replace("**", string.Empty)
                       .Replace("~~", string.Empty);
            line = MarkdownItalicRegex.Replace(line, "$1");
            line = CollapseWhitespace(line);
            if (line.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }
            sb.Append(line);
        }
        return sb.ToString();
    }

    static bool IsFenceDelimiterLine(string line)
    {
        if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
        {
            for (int i = 3; i < line.Length; i++)
            {
                if (char.IsWhiteSpace(line[i]) || line[i] == '`' || line[i] == '~')
                {
                    return false;
                }
            }
            return true;
        }
        return false;
    }

    static string StripMarkdownLinePrefix(string line)
    {
        int index = 0;
        while (index < line.Length)
        {
            while (index < line.Length && char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (index < line.Length && line[index] == '>')
            {
                index++;
                continue;
            }

            if (index < line.Length && line[index] == '#')
            {
                int hashEnd = index;
                while (hashEnd < line.Length && line[hashEnd] == '#')
                {
                    hashEnd++;
                }
                if (hashEnd < line.Length && char.IsWhiteSpace(line[hashEnd]))
                {
                    index = hashEnd + 1;
                    continue;
                }
            }

            if (index + 1 < line.Length &&
                (line[index] == '-' || line[index] == '*' || line[index] == '+') &&
                char.IsWhiteSpace(line[index + 1]))
            {
                index += 2;
                if (index + 4 <= line.Length &&
                    line[index] == '[' &&
                    (line[index + 1] == ' ' || line[index + 1] == 'x' || line[index + 1] == 'X') &&
                    line[index + 2] == ']' &&
                    char.IsWhiteSpace(line[index + 3]))
                {
                    index += 4;
                }
                continue;
            }

            int digitEnd = index;
            while (digitEnd < line.Length && line[digitEnd] >= '0' && line[digitEnd] <= '9')
            {
                digitEnd++;
            }
            if (digitEnd > index &&
                digitEnd + 1 < line.Length &&
                (line[digitEnd] == '.' || line[digitEnd] == ')') &&
                char.IsWhiteSpace(line[digitEnd + 1]))
            {
                index = digitEnd + 2;
                continue;
            }

            break;
        }

        return index > 0 ? line.Substring(index).Trim() : line;
    }

    static string RedactSecrets(string text)
    {
        string result = PemBlockRegex.Replace(text, "[redacted]");
        result = UrlCredsRegex.Replace(result, "://[redacted]@");
        result = UrlQuerySecretRegex.Replace(result, "$1[redacted]");
        result = AuthHeaderRegex.Replace(result, "[redacted]");
        result = KnownSecretTokenRegex.Replace(result, "[redacted]");
        result = KeyValueSecretRegex.Replace(result, EvaluateKeyValueSecret);
        result = OpaqueTokenRegex.Replace(result, EvaluateOpaqueToken);
        result = CollapseWhitespace(result);
        return HasNonRedactedContent(result) ? result : string.Empty;
    }

    static string EvaluateKeyValueSecret(Match match)
    {
        string val = match.Groups[2].Success ? match.Groups[2].Value
            : (match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value);

        if (string.IsNullOrWhiteSpace(val))
        {
            return match.Value;
        }

        string trimmed = val.Trim();
        if (string.Equals(trimmed, "[redacted]", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "<redacted>", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "empty", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "unset", StringComparison.OrdinalIgnoreCase) ||
            trimmed == "***" ||
            trimmed == "...")
        {
            return match.Value;
        }

        return match.Groups[1].Value + "[redacted]";
    }

    static string EvaluateOpaqueToken(Match match)
    {
        string token = match.Value;
        bool hasUpper = false;
        bool hasLower = false;
        bool hasDigit = false;
        bool hasBase64Punct = false;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c >= 'A' && c <= 'Z') hasUpper = true;
            else if (c >= 'a' && c <= 'z') hasLower = true;
            else if (c >= '0' && c <= '9') hasDigit = true;
            else if (c == '+' || c == '/' || c == '=') hasBase64Punct = true;
        }

        bool looksLikeSecret = (hasUpper && hasLower && hasDigit) ||
                               (hasBase64Punct && hasDigit && (hasUpper || hasLower));
        return looksLikeSecret ? "[redacted]" : token;
    }

    static bool HasNonRedactedContent(string text)
    {
        string withoutMarker = text.Replace("[redacted]", string.Empty);
        for (int i = 0; i < withoutMarker.Length; i++)
        {
            if (char.IsLetterOrDigit(withoutMarker[i]))
            {
                return true;
            }
        }
        return false;
    }

    static string CollapseWhitespace(string text)
    {
        StringBuilder sb = new StringBuilder(text.Length);
        bool inSpace = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                inSpace = false;
            }
        }
        if (sb.Length > 0 && sb[sb.Length - 1] == ' ')
        {
            sb.Length--;
        }
        return sb.ToString();
    }

    static string TruncatePreview(string text)
    {
        if (text.Length <= MaxPreviewLength)
        {
            return text;
        }

        int limit = MaxPreviewLength - 3;
        if (limit > 0 && char.IsHighSurrogate(text[limit - 1]))
        {
            limit--;
        }

        int cut = limit;
        int lastSpace = text.LastIndexOf(' ', limit);
        if (lastSpace >= 96)
        {
            cut = lastSpace;
        }

        string prefix = text.Substring(0, cut).TrimEnd(' ', ',', ';', ':', '-', '\u2014');
        if (prefix.Length == 0)
        {
            prefix = text.Substring(0, limit).TrimEnd();
        }
        return prefix + "...";
    }

    static bool ConsumeBomByte(FileState state, byte b)
    {
        if (state.BomStage == 0)
        {
            if (b == 0xEF)
            {
                state.BomStage = 1;
                return true;
            }
            state.BomStage = 3;
            return false;
        }
        if (state.BomStage == 1)
        {
            if (b == 0xBB)
            {
                state.BomStage = 2;
                return true;
            }
            state.BomStage = 3;
            return false;
        }
        if (state.BomStage == 2)
        {
            state.BomStage = 3;
            return b == 0xBF;
        }
        return false;
    }

    void RemoveMissingFile(string path)
    {
        lock (sync)
        {
            files.Remove(path);
            activePartialFiles.Remove(path);
            activeWatchFiles.Remove(path);
        }
    }

    void ScheduleRetry(string path)
    {
        if (disposed)
        {
            return;
        }
        if (retrySet.Add(path))
        {
            retryQueue.Enqueue(path);
        }
        if (retryTimer == null)
        {
            retryTimer = new Timer(OnRetryTick, null, RetryWaitMs, Timeout.Infinite);
        }
        else
        {
            try { retryTimer.Change(RetryWaitMs, Timeout.Infinite); } catch { }
        }
    }

    void OnRetryTick(object state)
    {
        if (disposed)
        {
            return;
        }
        bool woke = false;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            while (retryQueue.Count > 0)
            {
                string path = retryQueue.Dequeue();
                retrySet.Remove(path);
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                    woke = true;
                }
            }
        }
        if (woke)
        {
            SafeWake();
        }
    }

    bool IsMatchingRolloutPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch
        {
            return false;
        }

        if (!normalized.StartsWith(sessionsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rel = normalized.Substring(sessionsPrefix.Length);
        string[] parts = rel.Split(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        if (parts.Length != 4)
        {
            return false;
        }

        return IsDigits(parts[0], 4) &&
               IsDigits(parts[1], 2) &&
               IsDigits(parts[2], 2) &&
               IsRolloutFileName(parts[3]);
    }

    bool IsDayDirectoryPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (!normalized.StartsWith(sessionsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rel = normalized.Substring(sessionsPrefix.Length);
        string[] parts = rel.Split(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        if (parts.Length != 3)
        {
            return false;
        }

        return IsDigits(parts[0], 4) &&
               IsDigits(parts[1], 2) &&
               IsDigits(parts[2], 2);
    }

    static bool IsDigits(string value, int expectedLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length != expectedLength)
        {
            return false;
        }
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    static bool IsRolloutFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length < 14)
        {
            return false;
        }
        return fileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        FileSystemWatcher sWatcher;
        FileSystemWatcher hWatcher;
        Timer bTimer;
        Timer rTimer;

        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            sWatcher = sessionsWatcher;
            sessionsWatcher = null;
            hWatcher = homeWatcher;
            homeWatcher = null;
            bTimer = bootstrapTimer;
            bootstrapTimer = null;
            rTimer = retryTimer;
            retryTimer = null;
        }

        if (sWatcher != null)
        {
            try { sWatcher.EnableRaisingEvents = false; } catch { }
            try { sWatcher.Dispose(); } catch { }
        }
        if (hWatcher != null)
        {
            try { hWatcher.EnableRaisingEvents = false; } catch { }
            try { hWatcher.Dispose(); } catch { }
        }
        if (bTimer != null)
        {
            try { bTimer.Dispose(); } catch { }
        }
        if (rTimer != null)
        {
            try { rTimer.Dispose(); } catch { }
        }

        try { wakeEvent.Set(); } catch { }

        if (workerThread != null && Thread.CurrentThread != workerThread)
        {
            try { workerThread.Join(DisposeJoinMs); } catch { }
        }

        if (Thread.CurrentThread != workerThread)
        {
            try { wakeEvent.Dispose(); } catch { }
        }
    }
}
