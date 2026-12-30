using System;
using System.Collections;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

internal sealed class AppleMusic : IDisposable
{
    const int WinRtTimeoutMs = 5000;
    const ulong MaxThumbnailBytes = 32UL * 1024UL * 1024UL;
    const uint ThumbnailChunkBytes = 65536U;
    static readonly long MinValidUtcTicks = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    [Flags]
    enum RefreshKind
    {
        None = 0,
        Session = 1,
        Playback = 2,
        Timeline = 4,
        Media = 8,
        All = Session | Playback | Timeline | Media
    }

    sealed class Snapshot
    {
        public bool Available;
        public bool Playing;
        public bool CanPrevious;
        public bool CanNext;
        public bool CanToggle;
        public bool CanSeek;
        public bool CanPlay;
        public bool CanPause;
        public bool CanPlayPauseToggle;
        public string Title;
        public string Artist;
        public double BasePositionSeconds;
        public double DurationSeconds;
        public long TimelineStartTicks;
        public double PlaybackRate;
        public DateTimeOffset TimelineUpdatedUtc;
    }

    sealed class EventSub
    {
        public MethodInfo RemoveMethod;
        public object Sender;
        public object Token;

        public void Unsubscribe()
        {
            if (RemoveMethod == null || Sender == null || Token == null) return;
            try
            {
                RemoveMethod.Invoke(Sender, new object[] { Token });
            }
            catch
            {
            }
            RemoveMethod = null;
            Sender = null;
            Token = null;
        }
    }

    sealed class OpState : IDisposable
    {
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public Type OpType;
        public object Result;

        public void Dispose()
        {
            Done.Dispose();
        }
    }

    sealed class WinRtBridge
    {
        public readonly bool Supported;
        public readonly Type MgrType;
        public readonly Type SessionType;
        public readonly Type MediaPropsType;
        public readonly Type PlaybackInfoType;
        public readonly Type ControlsType;
        public readonly Type TimelineType;
        public readonly Type ThumbRefType;
        public readonly Type RasType;
        public readonly Type DataReaderType;

        public readonly MethodInfo RequestManagerAsync;
        public readonly MethodInfo GetCurrentSession;
        public readonly MethodInfo GetSessions;
        public readonly PropertyInfo SessionAumid;
        public readonly MethodInfo GetPlaybackInfo;
        public readonly MethodInfo GetTimelineProperties;
        public readonly MethodInfo TryGetMediaPropertiesAsync;
        public readonly MethodInfo TrySkipPreviousAsync;
        public readonly MethodInfo TrySkipNextAsync;
        public readonly MethodInfo TryTogglePlayPauseAsync;
        public readonly MethodInfo TryPlayAsync;
        public readonly MethodInfo TryPauseAsync;
        public readonly MethodInfo TryChangePlaybackPositionAsync;

        public readonly PropertyInfo PlaybackStatusProp;
        public readonly PropertyInfo PlaybackRateProp;
        public readonly PropertyInfo PlaybackControlsProp;
        public readonly int PlayingStatusValue;

        public readonly PropertyInfo IsPreviousEnabledProp;
        public readonly PropertyInfo IsNextEnabledProp;
        public readonly PropertyInfo IsPlayPauseToggleEnabledProp;
        public readonly PropertyInfo IsPlayEnabledProp;
        public readonly PropertyInfo IsPauseEnabledProp;
        public readonly PropertyInfo IsPlaybackPositionEnabledProp;

        public readonly PropertyInfo StartTimeProp;
        public readonly PropertyInfo EndTimeProp;
        public readonly PropertyInfo PositionProp;
        public readonly PropertyInfo LastUpdatedTimeProp;

        public readonly PropertyInfo TitleProp;
        public readonly PropertyInfo ArtistProp;
        public readonly PropertyInfo ThumbnailProp;
        public readonly MethodInfo OpenReadAsync;
        public readonly PropertyInfo StreamSizeProp;
        public readonly MethodInfo DataReaderLoadAsync;
        public readonly MethodInfo DataReaderReadBytes;

        static readonly MethodInfo OnOpCompletedGeneric = typeof(WinRtBridge).GetMethod(
            "OnOpCompleted",
            BindingFlags.NonPublic | BindingFlags.Static);

        static readonly MethodInfo OnEventGeneric = typeof(WinRtBridge).GetMethod(
            "OnEvent",
            BindingFlags.NonPublic | BindingFlags.Static);

        public WinRtBridge()
        {
            try
            {
                MgrType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType=WindowsRuntime", false);
                SessionType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSession, Windows.Media.Control, ContentType=WindowsRuntime", false);
                MediaPropsType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType=WindowsRuntime", false);
                PlaybackInfoType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackInfo, Windows.Media.Control, ContentType=WindowsRuntime", false);
                ControlsType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackControls, Windows.Media.Control, ContentType=WindowsRuntime", false);
                TimelineType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionTimelineProperties, Windows.Media.Control, ContentType=WindowsRuntime", false);
                Type statusEnumType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus, Windows.Media.Control, ContentType=WindowsRuntime", false);
                ThumbRefType = Type.GetType("Windows.Storage.Streams.IRandomAccessStreamReference, Windows.Storage.Streams, ContentType=WindowsRuntime", false);
                RasType = Type.GetType("Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime", false);
                DataReaderType = Type.GetType("Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType=WindowsRuntime", false);

                if (MgrType == null || SessionType == null || MediaPropsType == null ||
                    PlaybackInfoType == null || ControlsType == null || TimelineType == null ||
                    statusEnumType == null || ThumbRefType == null || RasType == null || DataReaderType == null)
                {
                    return;
                }

                RequestManagerAsync = MgrType.GetMethod("RequestAsync", Type.EmptyTypes);
                GetCurrentSession = MgrType.GetMethod("GetCurrentSession", Type.EmptyTypes);
                GetSessions = MgrType.GetMethod("GetSessions", Type.EmptyTypes);
                SessionAumid = SessionType.GetProperty("SourceAppUserModelId");
                GetPlaybackInfo = SessionType.GetMethod("GetPlaybackInfo", Type.EmptyTypes);
                GetTimelineProperties = SessionType.GetMethod("GetTimelineProperties", Type.EmptyTypes);
                TryGetMediaPropertiesAsync = SessionType.GetMethod("TryGetMediaPropertiesAsync", Type.EmptyTypes);
                TrySkipPreviousAsync = SessionType.GetMethod("TrySkipPreviousAsync", Type.EmptyTypes);
                TrySkipNextAsync = SessionType.GetMethod("TrySkipNextAsync", Type.EmptyTypes);
                TryTogglePlayPauseAsync = SessionType.GetMethod("TryTogglePlayPauseAsync", Type.EmptyTypes);
                TryPlayAsync = SessionType.GetMethod("TryPlayAsync", Type.EmptyTypes);
                TryPauseAsync = SessionType.GetMethod("TryPauseAsync", Type.EmptyTypes);
                TryChangePlaybackPositionAsync = SessionType.GetMethod("TryChangePlaybackPositionAsync", new Type[] { typeof(long) });

                PlaybackStatusProp = PlaybackInfoType.GetProperty("PlaybackStatus");
                PlaybackRateProp = PlaybackInfoType.GetProperty("PlaybackRate");
                PlaybackControlsProp = PlaybackInfoType.GetProperty("Controls");
                PlayingStatusValue = Convert.ToInt32(Enum.Parse(statusEnumType, "Playing"));

                IsPreviousEnabledProp = ControlsType.GetProperty("IsPreviousEnabled");
                IsNextEnabledProp = ControlsType.GetProperty("IsNextEnabled");
                IsPlayPauseToggleEnabledProp = ControlsType.GetProperty("IsPlayPauseToggleEnabled");
                IsPlayEnabledProp = ControlsType.GetProperty("IsPlayEnabled");
                IsPauseEnabledProp = ControlsType.GetProperty("IsPauseEnabled");
                IsPlaybackPositionEnabledProp = ControlsType.GetProperty("IsPlaybackPositionEnabled");

                StartTimeProp = TimelineType.GetProperty("StartTime");
                EndTimeProp = TimelineType.GetProperty("EndTime");
                PositionProp = TimelineType.GetProperty("Position");
                LastUpdatedTimeProp = TimelineType.GetProperty("LastUpdatedTime");

                TitleProp = MediaPropsType.GetProperty("Title");
                ArtistProp = MediaPropsType.GetProperty("Artist");
                ThumbnailProp = MediaPropsType.GetProperty("Thumbnail");
                OpenReadAsync = ThumbRefType.GetMethod("OpenReadAsync", Type.EmptyTypes);
                StreamSizeProp = RasType.GetProperty("Size");
                DataReaderLoadAsync = DataReaderType.GetMethod("LoadAsync", new Type[] { typeof(uint) });
                DataReaderReadBytes = DataReaderType.GetMethod("ReadBytes", new Type[] { typeof(byte[]) });

                Supported = RequestManagerAsync != null &&
                    GetSessions != null &&
                    SessionAumid != null &&
                    GetPlaybackInfo != null &&
                    GetTimelineProperties != null &&
                    TryGetMediaPropertiesAsync != null &&
                    OpenReadAsync != null &&
                    StreamSizeProp != null &&
                    DataReaderLoadAsync != null &&
                    DataReaderReadBytes != null;
            }
            catch
            {
                Supported = false;
            }
        }

        public object AwaitOp(Type opInterfaceType, object op)
        {
            if (opInterfaceType == null || op == null) return null;
            PropertyInfo completedProp = opInterfaceType.GetProperty("Completed");
            if (completedProp == null) return null;
            Type handlerType = completedProp.PropertyType;
            ParameterInfo[] parameters = handlerType.GetMethod("Invoke").GetParameters();
            MethodInfo method = OnOpCompletedGeneric.MakeGenericMethod(
                parameters[0].ParameterType,
                parameters[1].ParameterType);

            using (var state = new OpState { OpType = opInterfaceType })
            {
                Delegate handler = Delegate.CreateDelegate(handlerType, state, method);
                completedProp.SetValue(op, handler, null);
                if (!state.Done.Wait(WinRtTimeoutMs)) return null;
                return state.Result;
            }
        }

        public EventSub Subscribe(Type senderType, object sender, string eventName, Action<object, object> callback)
        {
            if (senderType == null || sender == null) return null;
            try
            {
                EventInfo ev = senderType.GetEvent(eventName);
                if (ev == null) return null;
                Type handlerType = ev.EventHandlerType;
                ParameterInfo[] parameters = handlerType.GetMethod("Invoke").GetParameters();
                MethodInfo method = OnEventGeneric.MakeGenericMethod(
                    parameters[0].ParameterType,
                    parameters[1].ParameterType);
                Delegate handler = Delegate.CreateDelegate(handlerType, callback, method);
                object token = ev.GetAddMethod().Invoke(sender, new object[] { handler });
                return new EventSub
                {
                    RemoveMethod = ev.GetRemoveMethod(),
                    Sender = sender,
                    Token = token
                };
            }
            catch
            {
                return null;
            }
        }

        static void OnOpCompleted<TOp, TStatus>(OpState state, TOp op, TStatus status)
        {
            try
            {
                if (Convert.ToInt32(status) == 1)
                {
                    MethodInfo getResults = state.OpType.GetMethod("GetResults");
                    if (getResults != null)
                        state.Result = getResults.Invoke(op, null);
                }
            }
            catch
            {
            }
            finally
            {
                try
                {
                    state.Done.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        static void OnEvent<TSender, TArgs>(Action<object, object> callback, TSender sender, TArgs args)
        {
            callback(sender, args);
        }
    }

    readonly Control owner;
    readonly Action changed;
    readonly object sync = new object();
    readonly object stateLock = new object();
    readonly WinRtBridge rt = new WinRtBridge();

    bool disposed;
    bool workerRunning;
    bool uiDispatchPending;
    bool handleHooked;
    RefreshKind pendingRefresh = RefreshKind.None;

    object manager;
    EventSub sessionsChangedSub;
    EventSub currentSessionChangedSub;

    object boundSession;
    EventSub mediaChangedSub;
    EventSub playbackChangedSub;
    EventSub timelineChangedSub;

    Snapshot workerSnapshot = EmptySnapshot();
    string workerArtworkHash;

    Snapshot pendingSnapshot;
    bool hasPendingArtwork;
    Bitmap pendingArtwork;

    bool hasPublishedInitial;
    Snapshot lastPublishedSnapshot = EmptySnapshot();

    // UI-thread / stateLock-protected backing fields for Position interpolation
    double basePositionSeconds;
    long timelineStartTicks;
    double playbackRate = 1.0;
    DateTimeOffset timelineUpdatedUtc = DateTimeOffset.MinValue;
    bool canPlay;
    bool canPause;
    bool canPlayPauseToggle;
    object activeSession;

    public bool Available { get; private set; }
    public bool Playing { get; private set; }
    public bool CanPrevious { get; private set; }
    public bool CanNext { get; private set; }
    public bool CanToggle { get; private set; }
    public bool CanSeek { get; private set; }
    public string Title { get; private set; }
    public string Artist { get; private set; }
    public double Duration { get; private set; }
    public Bitmap Artwork { get; private set; }

    public double Position
    {
        get
        {
            lock (stateLock)
            {
                double pos = basePositionSeconds;
                if (Playing &&
                    playbackRate > 0.0 &&
                    timelineUpdatedUtc.UtcTicks >= MinValidUtcTicks)
                {
                    double elapsed = (DateTimeOffset.UtcNow - timelineUpdatedUtc).TotalSeconds;
                    if (elapsed > 0.0)
                        pos += elapsed * playbackRate;
                }
                if (pos < 0.0) pos = 0.0;
                if (Duration > 0.0 && pos > Duration) pos = Duration;
                return pos;
            }
        }
    }

    public AppleMusic(Control owner, Action changed)
    {
        this.owner = owner;
        this.changed = changed;
        Title = string.Empty;
        Artist = string.Empty;

        if (!rt.Supported) return;

        if (this.owner != null && !this.owner.IsHandleCreated)
        {
            this.owner.HandleCreated += OnOwnerHandleCreated;
            handleHooked = true;
        }

        QueueRefresh(RefreshKind.All);
    }

    public void Previous()
    {
        DispatchCommand(delegate(object session, Snapshot snap)
        {
            if (snap.CanPrevious && rt.TrySkipPreviousAsync != null)
                InvokeAsyncNoWait(rt.TrySkipPreviousAsync, session, null);
        });
    }

    public void Next()
    {
        DispatchCommand(delegate(object session, Snapshot snap)
        {
            if (snap.CanNext && rt.TrySkipNextAsync != null)
                InvokeAsyncNoWait(rt.TrySkipNextAsync, session, null);
        });
    }

    public void Toggle()
    {
        DispatchCommand(delegate(object session, Snapshot snap)
        {
            if (!snap.CanToggle) return;
            if (snap.CanPlayPauseToggle && rt.TryTogglePlayPauseAsync != null)
            {
                InvokeAsyncNoWait(rt.TryTogglePlayPauseAsync, session, null);
            }
            else if (snap.Playing && snap.CanPause && rt.TryPauseAsync != null)
            {
                InvokeAsyncNoWait(rt.TryPauseAsync, session, null);
            }
            else if (!snap.Playing && snap.CanPlay && rt.TryPlayAsync != null)
            {
                InvokeAsyncNoWait(rt.TryPlayAsync, session, null);
            }
            else if (rt.TryTogglePlayPauseAsync != null)
            {
                InvokeAsyncNoWait(rt.TryTogglePlayPauseAsync, session, null);
            }
        });
    }

    public void Seek(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return;
        DispatchCommand(delegate(object session, Snapshot snap)
        {
            if (!snap.CanSeek || snap.DurationSeconds <= 0.0 || rt.TryChangePlaybackPositionAsync == null) return;
            double clamped = seconds;
            if (clamped < 0.0) clamped = 0.0;
            if (clamped > snap.DurationSeconds) clamped = snap.DurationSeconds;
            long targetTicks = snap.TimelineStartTicks + (long)Math.Round(clamped * TimeSpan.TicksPerSecond);
            InvokeAsyncNoWait(rt.TryChangePlaybackPositionAsync, session, new object[] { targetTicks });
        });
    }

    public void Dispose()
    {
        Bitmap pendingArt = null;
        Bitmap currentArt = null;
        EventSub mgrSessions = null;
        EventSub mgrCurrent = null;
        EventSub sessMedia = null;
        EventSub sessPlayback = null;
        EventSub sessTimeline = null;

        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            pendingRefresh = RefreshKind.None;

            if (handleHooked && owner != null)
            {
                try { owner.HandleCreated -= OnOwnerHandleCreated; }
                catch { }
                handleHooked = false;
            }

            pendingArt = pendingArtwork;
            pendingArtwork = null;
            hasPendingArtwork = false;
            pendingSnapshot = null;

            mgrSessions = sessionsChangedSub;
            sessionsChangedSub = null;
            mgrCurrent = currentSessionChangedSub;
            currentSessionChangedSub = null;

            sessMedia = mediaChangedSub;
            mediaChangedSub = null;
            sessPlayback = playbackChangedSub;
            playbackChangedSub = null;
            sessTimeline = timelineChangedSub;
            timelineChangedSub = null;

            boundSession = null;
            manager = null;
        }

        lock (stateLock)
        {
            currentArt = Artwork;
            Artwork = null;
            activeSession = null;
            Available = false;
            Playing = false;
            CanPrevious = false;
            CanNext = false;
            CanToggle = false;
            CanSeek = false;
            canPlay = false;
            canPause = false;
            canPlayPauseToggle = false;
            Title = string.Empty;
            Artist = string.Empty;
            Duration = 0.0;
            basePositionSeconds = 0.0;
            timelineStartTicks = 0L;
            playbackRate = 1.0;
            timelineUpdatedUtc = DateTimeOffset.MinValue;
        }

        if (pendingArt != null) pendingArt.Dispose();
        if (currentArt != null && !object.ReferenceEquals(currentArt, pendingArt)) currentArt.Dispose();

        if (sessMedia != null) sessMedia.Unsubscribe();
        if (sessPlayback != null) sessPlayback.Unsubscribe();
        if (sessTimeline != null) sessTimeline.Unsubscribe();
        if (mgrSessions != null) mgrSessions.Unsubscribe();
        if (mgrCurrent != null) mgrCurrent.Unsubscribe();
    }

    static Snapshot EmptySnapshot()
    {
        return new Snapshot
        {
            Title = string.Empty,
            Artist = string.Empty,
            PlaybackRate = 1.0,
            TimelineUpdatedUtc = DateTimeOffset.MinValue
        };
    }

    static Snapshot CloneSnapshot(Snapshot source)
    {
        return new Snapshot
        {
            Available = source.Available,
            Playing = source.Playing,
            CanPrevious = source.CanPrevious,
            CanNext = source.CanNext,
            CanToggle = source.CanToggle,
            CanSeek = source.CanSeek,
            CanPlay = source.CanPlay,
            CanPause = source.CanPause,
            CanPlayPauseToggle = source.CanPlayPauseToggle,
            Title = source.Title ?? string.Empty,
            Artist = source.Artist ?? string.Empty,
            BasePositionSeconds = source.BasePositionSeconds,
            DurationSeconds = source.DurationSeconds,
            TimelineStartTicks = source.TimelineStartTicks,
            PlaybackRate = source.PlaybackRate,
            TimelineUpdatedUtc = source.TimelineUpdatedUtc
        };
    }

    static bool SnapshotsEqual(Snapshot a, Snapshot b)
    {
        if (a == null || b == null) return false;
        return a.Available == b.Available &&
            a.Playing == b.Playing &&
            a.CanPrevious == b.CanPrevious &&
            a.CanNext == b.CanNext &&
            a.CanToggle == b.CanToggle &&
            a.CanSeek == b.CanSeek &&
            a.CanPlay == b.CanPlay &&
            a.CanPause == b.CanPause &&
            a.CanPlayPauseToggle == b.CanPlayPauseToggle &&
            string.Equals(a.Title, b.Title, StringComparison.Ordinal) &&
            string.Equals(a.Artist, b.Artist, StringComparison.Ordinal) &&
            a.BasePositionSeconds == b.BasePositionSeconds &&
            a.DurationSeconds == b.DurationSeconds &&
            a.TimelineStartTicks == b.TimelineStartTicks &&
            a.PlaybackRate == b.PlaybackRate &&
            a.TimelineUpdatedUtc == b.TimelineUpdatedUtc;
    }

    void OnOwnerHandleCreated(object sender, EventArgs e)
    {
        lock (sync)
        {
            if (handleHooked && owner != null)
            {
                try { owner.HandleCreated -= OnOwnerHandleCreated; }
                catch { }
                handleHooked = false;
            }
            if (disposed || pendingSnapshot == null) return;
        }
        ScheduleUiFlush();
    }

    void DispatchCommand(Action<object, Snapshot> command)
    {
        object session;
        Snapshot snap;
        lock (sync)
        {
            if (disposed) return;
        }
        lock (stateLock)
        {
            if (!Available || activeSession == null) return;
            session = activeSession;
            snap = new Snapshot
            {
                Available = Available,
                Playing = Playing,
                CanPrevious = CanPrevious,
                CanNext = CanNext,
                CanToggle = CanToggle,
                CanSeek = CanSeek,
                CanPlay = canPlay,
                CanPause = canPause,
                CanPlayPauseToggle = canPlayPauseToggle,
                DurationSeconds = Duration,
                TimelineStartTicks = timelineStartTicks
            };
        }

        ThreadPool.QueueUserWorkItem(delegate
        {
            lock (sync)
            {
                if (disposed) return;
            }
            try
            {
                command(session, snap);
            }
            catch
            {
            }
        });
    }

    static void InvokeAsyncNoWait(MethodInfo method, object target, object[] args)
    {
        try
        {
            method.Invoke(target, args);
        }
        catch
        {
        }
    }

    void QueueRefresh(RefreshKind kind)
    {
        if (kind == RefreshKind.None || !rt.Supported) return;
        bool startWorker = false;
        lock (sync)
        {
            if (disposed) return;
            pendingRefresh |= kind;
            if (!workerRunning)
            {
                workerRunning = true;
                startWorker = true;
            }
        }
        if (startWorker)
            ThreadPool.QueueUserWorkItem(RunWorker);
    }

    void RunWorker(object unused)
    {
        try
        {
            if (!EnsureManager()) return;

            while (true)
            {
                RefreshKind kind;
                lock (sync)
                {
                    if (disposed) return;
                    kind = pendingRefresh;
                    pendingRefresh = RefreshKind.None;
                    if (kind == RefreshKind.None)
                    {
                        workerRunning = false;
                        return;
                    }
                }

                ProcessRefresh(kind);
            }
        }
        catch
        {
        }
        finally
        {
            lock (sync)
            {
                workerRunning = false;
                if (!disposed && pendingRefresh != RefreshKind.None)
                {
                    workerRunning = true;
                    ThreadPool.QueueUserWorkItem(RunWorker);
                }
            }
        }
    }

    bool EnsureManager()
    {
        lock (sync)
        {
            if (disposed) return false;
            if (manager != null) return true;
        }

        object mgr = null;
        try
        {
            object op = rt.RequestManagerAsync.Invoke(null, null);
            mgr = rt.AwaitOp(rt.RequestManagerAsync.ReturnType, op);
        }
        catch
        {
            mgr = null;
        }

        if (mgr == null) return false;

        EventSub sSub = rt.Subscribe(rt.MgrType, mgr, "SessionsChanged", delegate(object s, object a)
        {
            QueueRefresh(RefreshKind.Session);
        });
        EventSub cSub = rt.Subscribe(rt.MgrType, mgr, "CurrentSessionChanged", delegate(object s, object a)
        {
            QueueRefresh(RefreshKind.Session);
        });

        bool keepSubs = false;
        lock (sync)
        {
            if (!disposed && manager == null)
            {
                manager = mgr;
                sessionsChangedSub = sSub;
                currentSessionChangedSub = cSub;
                keepSubs = true;
            }
        }

        if (!keepSubs)
        {
            if (sSub != null) sSub.Unsubscribe();
            if (cSub != null) cSub.Unsubscribe();
            return false;
        }
        return true;
    }

    static bool IsAppleMusicAumid(string aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return false;
        return aumid.StartsWith("AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(aumid, "AppleMusic.exe", StringComparison.OrdinalIgnoreCase);
    }

    object FindAppleMusicSession(object mgr)
    {
        try
        {
            if (rt.GetCurrentSession != null)
            {
                object current = rt.GetCurrentSession.Invoke(mgr, null);
                if (current != null)
                {
                    string aumid = rt.SessionAumid.GetValue(current, null) as string;
                    if (IsAppleMusicAumid(aumid)) return current;
                }
            }

            object sessions = rt.GetSessions.Invoke(mgr, null);
            if (sessions != null)
            {
                foreach (object session in (IEnumerable)sessions)
                {
                    if (session == null) continue;
                    string aumid = rt.SessionAumid.GetValue(session, null) as string;
                    if (IsAppleMusicAumid(aumid)) return session;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    void ProcessRefresh(RefreshKind kind)
    {
        object mgr;
        object oldSession;
        lock (sync)
        {
            if (disposed) return;
            mgr = manager;
            oldSession = boundSession;
        }
        if (mgr == null) return;

        object session = oldSession;
        if ((kind & RefreshKind.Session) != 0)
        {
            session = FindAppleMusicSession(mgr);
            if (!object.Equals(oldSession, session))
            {
                DetachBoundSession();
                if (session != null)
                {
                    AttachBoundSession(session);
                    kind |= RefreshKind.Playback | RefreshKind.Timeline | RefreshKind.Media;
                }
                workerSnapshot = EmptySnapshot();
                workerArtworkHash = null;
            }
        }

        if (session == null)
        {
            bool artworkCleared = workerArtworkHash != null;
            workerSnapshot = EmptySnapshot();
            workerArtworkHash = null;
            PublishSnapshot(workerSnapshot, artworkCleared, null, null);
            return;
        }

        workerSnapshot.Available = true;

        if ((kind & RefreshKind.Playback) != 0)
            ReadPlaybackInfo(session, workerSnapshot);

        if ((kind & RefreshKind.Timeline) != 0)
            ReadTimelineProperties(session, workerSnapshot);

        workerSnapshot.CanSeek = workerSnapshot.CanSeek && workerSnapshot.DurationSeconds > 0.0;

        bool artworkUpdated = false;
        Bitmap newArtwork = null;
        if ((kind & RefreshKind.Media) != 0)
            artworkUpdated = ReadMediaProperties(session, workerSnapshot, out newArtwork);

        PublishSnapshot(workerSnapshot, artworkUpdated, newArtwork, session);
    }

    void AttachBoundSession(object session)
    {
        EventSub mSub = rt.Subscribe(rt.SessionType, session, "MediaPropertiesChanged", delegate(object s, object a)
        {
            QueueRefresh(RefreshKind.Media);
        });
        EventSub pSub = rt.Subscribe(rt.SessionType, session, "PlaybackInfoChanged", delegate(object s, object a)
        {
            QueueRefresh(RefreshKind.Playback);
        });
        EventSub tSub = rt.Subscribe(rt.SessionType, session, "TimelinePropertiesChanged", delegate(object s, object a)
        {
            QueueRefresh(RefreshKind.Timeline);
        });

        bool attached = false;
        lock (sync)
        {
            if (!disposed)
            {
                boundSession = session;
                mediaChangedSub = mSub;
                playbackChangedSub = pSub;
                timelineChangedSub = tSub;
                attached = true;
            }
        }

        if (!attached)
        {
            if (mSub != null) mSub.Unsubscribe();
            if (pSub != null) pSub.Unsubscribe();
            if (tSub != null) tSub.Unsubscribe();
        }
    }

    void DetachBoundSession()
    {
        EventSub mSub;
        EventSub pSub;
        EventSub tSub;
        lock (sync)
        {
            mSub = mediaChangedSub;
            mediaChangedSub = null;
            pSub = playbackChangedSub;
            playbackChangedSub = null;
            tSub = timelineChangedSub;
            timelineChangedSub = null;
            boundSession = null;
        }
        if (mSub != null) mSub.Unsubscribe();
        if (pSub != null) pSub.Unsubscribe();
        if (tSub != null) tSub.Unsubscribe();
    }

    void ReadPlaybackInfo(object session, Snapshot target)
    {
        try
        {
            object info = rt.GetPlaybackInfo.Invoke(session, null);
            if (info == null) return;

            object statusObj = rt.PlaybackStatusProp.GetValue(info, null);
            target.Playing = statusObj != null && Convert.ToInt32(statusObj) == rt.PlayingStatusValue;

            object rateObj = rt.PlaybackRateProp != null ? rt.PlaybackRateProp.GetValue(info, null) : null;
            double rate = rateObj != null ? Convert.ToDouble(rateObj) : 1.0;
            target.PlaybackRate = rate > 0.0 ? rate : 1.0;

            object controls = rt.PlaybackControlsProp.GetValue(info, null);
            if (controls != null)
            {
                target.CanPrevious = (bool)rt.IsPreviousEnabledProp.GetValue(controls, null);
                target.CanNext = (bool)rt.IsNextEnabledProp.GetValue(controls, null);
                target.CanPlayPauseToggle = (bool)rt.IsPlayPauseToggleEnabledProp.GetValue(controls, null);
                target.CanPlay = (bool)rt.IsPlayEnabledProp.GetValue(controls, null);
                target.CanPause = (bool)rt.IsPauseEnabledProp.GetValue(controls, null);
                target.CanToggle = target.CanPlayPauseToggle || target.CanPlay || target.CanPause;
                target.CanSeek = (bool)rt.IsPlaybackPositionEnabledProp.GetValue(controls, null);
            }
            else
            {
                target.CanPrevious = false;
                target.CanNext = false;
                target.CanPlayPauseToggle = false;
                target.CanPlay = false;
                target.CanPause = false;
                target.CanToggle = false;
                target.CanSeek = false;
            }
        }
        catch
        {
        }
    }

    void ReadTimelineProperties(object session, Snapshot target)
    {
        try
        {
            object timeline = rt.GetTimelineProperties.Invoke(session, null);
            if (timeline == null) return;

            TimeSpan start = (TimeSpan)rt.StartTimeProp.GetValue(timeline, null);
            TimeSpan end = (TimeSpan)rt.EndTimeProp.GetValue(timeline, null);
            TimeSpan position = (TimeSpan)rt.PositionProp.GetValue(timeline, null);
            DateTimeOffset updated = (DateTimeOffset)rt.LastUpdatedTimeProp.GetValue(timeline, null);

            double duration = (end - start).TotalSeconds;
            if (duration < 0.0) duration = 0.0;

            double basePos = (position - start).TotalSeconds;
            if (basePos < 0.0) basePos = 0.0;
            if (duration > 0.0 && basePos > duration) basePos = duration;

            target.TimelineStartTicks = start.Ticks;
            target.DurationSeconds = duration;
            target.BasePositionSeconds = basePos;
            target.TimelineUpdatedUtc = updated.ToUniversalTime();
        }
        catch
        {
        }
    }

    bool ReadMediaProperties(object session, Snapshot target, out Bitmap newArtwork)
    {
        newArtwork = null;
        try
        {
            object op = rt.TryGetMediaPropertiesAsync.Invoke(session, null);
            object props = rt.AwaitOp(rt.TryGetMediaPropertiesAsync.ReturnType, op);
            if (props == null) return false;

            string title = rt.TitleProp.GetValue(props, null) as string;
            string artist = rt.ArtistProp.GetValue(props, null) as string;
            target.Title = title ?? string.Empty;
            target.Artist = artist ?? string.Empty;

            object thumbRef = rt.ThumbnailProp.GetValue(props, null);
            if (thumbRef == null)
            {
                if (workerArtworkHash != null)
                {
                    workerArtworkHash = null;
                    return true;
                }
                return false;
            }

            byte[] bytes = ReadThumbnailBytes(thumbRef);
            if (bytes == null || bytes.Length == 0)
            {
                if (workerArtworkHash != null)
                {
                    workerArtworkHash = null;
                    return true;
                }
                return false;
            }

            string hash = ComputeSha256(bytes);
            if (string.Equals(hash, workerArtworkHash, StringComparison.Ordinal))
                return false;

            Bitmap decoded = DecodeBitmap(bytes);
            if (decoded == null)
            {
                if (workerArtworkHash != null)
                {
                    workerArtworkHash = null;
                    return true;
                }
                return false;
            }

            workerArtworkHash = hash;
            newArtwork = decoded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    byte[] ReadThumbnailBytes(object thumbRef)
    {
        object stream = null;
        object reader = null;
        try
        {
            object openOp = rt.OpenReadAsync.Invoke(thumbRef, null);
            stream = rt.AwaitOp(rt.OpenReadAsync.ReturnType, openOp);
            if (stream == null) return null;

            ulong size = (ulong)rt.StreamSizeProp.GetValue(stream, null);
            if (size == 0UL || size > MaxThumbnailBytes) return null;

            int totalSize = (int)size;
            byte[] buffer = new byte[totalSize];
            reader = Activator.CreateInstance(rt.DataReaderType, new object[] { stream });

            int offset = 0;
            while (offset < totalSize)
            {
                uint toRead = (uint)Math.Min((long)(totalSize - offset), (long)ThumbnailChunkBytes);
                object loadOp = rt.DataReaderLoadAsync.Invoke(reader, new object[] { toRead });
                object loadedObj = rt.AwaitOp(rt.DataReaderLoadAsync.ReturnType, loadOp);
                if (loadedObj == null) return null;

                uint loaded = Convert.ToUInt32(loadedObj);
                if (loaded == 0U) break;

                byte[] chunk = new byte[loaded];
                rt.DataReaderReadBytes.Invoke(reader, new object[] { chunk });
                Buffer.BlockCopy(chunk, 0, buffer, offset, (int)loaded);
                offset += (int)loaded;
            }

            if (offset == 0) return null;
            if (offset == totalSize) return buffer;

            byte[] trimmed = new byte[offset];
            Buffer.BlockCopy(buffer, 0, trimmed, 0, offset);
            return trimmed;
        }
        catch
        {
            return null;
        }
        finally
        {
            IDisposable readerDisp = reader as IDisposable;
            if (readerDisp != null)
            {
                try { readerDisp.Dispose(); }
                catch { }
            }
            IDisposable streamDisp = stream as IDisposable;
            if (streamDisp != null)
            {
                try { streamDisp.Dispose(); }
                catch { }
            }
        }
    }

    static string ComputeSha256(byte[] bytes)
    {
        using (var sha = SHA256.Create())
        {
            return Convert.ToBase64String(sha.ComputeHash(bytes));
        }
    }

    static Bitmap DecodeBitmap(byte[] bytes)
    {
        try
        {
            using (var ms = new MemoryStream(bytes))
            using (var raw = new Bitmap(ms))
            {
                if (raw.Width <= 0 || raw.Height <= 0) return null;
                return new Bitmap(raw);
            }
        }
        catch
        {
            return null;
        }
    }

    void PublishSnapshot(Snapshot snap, bool artworkUpdated, Bitmap newArtwork, object session)
    {
        Snapshot copy = CloneSnapshot(snap);
        Bitmap supersededArtwork = null;
        bool shouldFlush = false;

        lock (sync)
        {
            if (disposed)
            {
                if (newArtwork != null) newArtwork.Dispose();
                return;
            }

            bool stateChanged = !hasPublishedInitial || !SnapshotsEqual(lastPublishedSnapshot, copy);
            if (!stateChanged && !artworkUpdated)
            {
                if (newArtwork != null) newArtwork.Dispose();
                return;
            }

            hasPublishedInitial = true;
            lastPublishedSnapshot = copy;

            pendingSnapshot = copy;
            lock (stateLock)
            {
                activeSession = session;
            }

            if (artworkUpdated)
            {
                if (hasPendingArtwork && pendingArtwork != null)
                    supersededArtwork = pendingArtwork;
                pendingArtwork = newArtwork;
                hasPendingArtwork = true;
            }

            shouldFlush = true;
        }

        if (supersededArtwork != null)
            supersededArtwork.Dispose();

        if (shouldFlush)
            ScheduleUiFlush();
    }

    void ScheduleUiFlush()
    {
        if (owner == null)
        {
            ApplyPendingToUi();
            return;
        }

        lock (sync)
        {
            if (disposed || uiDispatchPending) return;
            if (!owner.IsHandleCreated || owner.IsDisposed || owner.Disposing) return;
            uiDispatchPending = true;
        }

        try
        {
            owner.BeginInvoke((Action)OnUiFlush);
        }
        catch (ObjectDisposedException)
        {
            lock (sync) { uiDispatchPending = false; }
        }
        catch (InvalidOperationException)
        {
            lock (sync) { uiDispatchPending = false; }
        }
    }

    void OnUiFlush()
    {
        lock (sync)
        {
            uiDispatchPending = false;
        }
        ApplyPendingToUi();
    }

    void ApplyPendingToUi()
    {
        Snapshot snap;
        bool updateArt;
        Bitmap newArt;
        Bitmap oldArt = null;

        lock (sync)
        {
            if (disposed)
            {
                if (pendingArtwork != null)
                {
                    pendingArtwork.Dispose();
                    pendingArtwork = null;
                }
                hasPendingArtwork = false;
                pendingSnapshot = null;
                return;
            }

            snap = pendingSnapshot;
            pendingSnapshot = null;
            updateArt = hasPendingArtwork;
            newArt = pendingArtwork;
            hasPendingArtwork = false;
            pendingArtwork = null;
        }

        if (snap == null && !updateArt) return;

        lock (stateLock)
        {
            if (snap != null)
            {
                Available = snap.Available;
                Playing = snap.Playing;
                CanPrevious = snap.CanPrevious;
                CanNext = snap.CanNext;
                CanToggle = snap.CanToggle;
                CanSeek = snap.CanSeek;
                canPlay = snap.CanPlay;
                canPause = snap.CanPause;
                canPlayPauseToggle = snap.CanPlayPauseToggle;
                Title = snap.Title;
                Artist = snap.Artist;
                Duration = snap.DurationSeconds;
                basePositionSeconds = snap.BasePositionSeconds;
                timelineStartTicks = snap.TimelineStartTicks;
                playbackRate = snap.PlaybackRate;
                timelineUpdatedUtc = snap.TimelineUpdatedUtc;
            }

            if (updateArt)
            {
                oldArt = Artwork;
                Artwork = newArt;
            }
        }

        if (oldArt != null && !object.ReferenceEquals(oldArt, newArt))
            oldArt.Dispose();

        if (changed != null)
            changed();
    }
}
