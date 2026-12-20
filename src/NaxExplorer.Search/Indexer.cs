using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using NaxExplorer.Core;

namespace NaxExplorer.Search;

/// <summary>Which folders and files the index reads.</summary>
public static class IndexRules
{
    /// <summary>Incremented when indexing or semantic eligibility rules change so existing indexes clean up in place.</summary>
    public const int RulesVersion = 2;

    /// <summary>Plain text and HTML files larger than this are recorded by name only; they are usually logs, bundles or data dumps.</summary>
    public const long MaxPlainBytes = 2L * 1024 * 1024;

    /// <summary>Structured data and log files larger than this are recorded by name only.</summary>
    public const long MaxStructuredBytes = 512L * 1024;

    /// <summary>Documents larger than this are recorded by name only.</summary>
    public const long MaxDocumentBytes = 100L * 1024 * 1024;

    /// <summary>At most this much text of one file is read.</summary>
    public const int MaxChars = 400_000;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", ".hg", ".vs", ".idea", ".vscode", "__pycache__", ".venv", "venv", ".tox", ".cache",
        ".gradle", ".nuget", "$RECYCLE.BIN", "System Volume Information", ".mypy_cache", ".pytest_cache", ".next", ".angular",
    };

    private static readonly HashSet<string> SkippedTextFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "composer.lock", "cargo.lock", "poetry.lock",
        "packages.lock.json", "project.assets.json", "bun.lock", "bun.lockb",
    };

    private static readonly HashSet<string> StructuredDataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".xml", ".csv", ".tsv", ".log", ".vtt", ".srt", ".sub",
    };

    /// <summary>
    /// Extensions kept searchable by filename and exact words (FTS5) without semantic vectors, because machine data,
    /// configs, build manifests, stylesheets and bundled scripts rarely answer natural-language meaning queries.
    /// </summary>
    private static readonly HashSet<string> NoMeaningExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".xml", ".csv", ".tsv", ".log", ".vtt", ".srt", ".sub",
        ".ini", ".cfg", ".conf", ".config", ".toml", ".yaml", ".yml", ".properties", ".env",
        ".gitignore", ".gitattributes", ".editorconfig", ".reg", ".inf",
        ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".sln", ".slnx", ".resx", ".resw",
        ".css", ".scss", ".sass", ".less", ".mjs", ".cjs", ".pm",
    };

    private static readonly HashSet<string> NoMeaningNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "license", "license.txt", "license.md",
        "third_party_notices.txt", "third-party-notices.txt", "third_party_notices.md", "third-party-notices.md",
        "notice.txt", "notice.md", "copying", "copying.txt", "patents.txt",
    };

    public static bool SkipFolder(string name, FileAttributes attributes) =>
        SkippedFolders.Contains(name)
        || (attributes & FileAttributes.ReparsePoint) != 0
        || (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    /// <summary>
    /// Path-aware folder exclusion: enters locally populated cloud sync folders (which carry
    /// <see cref="FileAttributes.ReparsePoint"/> without a link target) while skipping junctions, symbolic links,
    /// unfetched cloud folders, hidden/system folders, and known build/VCS folders.
    /// </summary>
    public static bool SkipFolder(string path, string name, FileAttributes attributes) =>
        SkippedFolders.Contains(name)
        || (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0
        || !CloudFiles.CanEnterFolder(path, attributes);

    public static bool SkipFile(FileAttributes attributes) =>
        (attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary)) != 0
        // Cloud files that are not on the disk would be downloaded just to be read.
        || CloudFiles.IsOnlineOnly(attributes);

    private static bool IsMinifiedFileName(string fileName) =>
        fileName.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".min.mjs", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".min.cjs", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".bundle.js", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".chunk.js", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the text of the file is read; otherwise only its name is recorded.</summary>
    public static bool ReadsText(string path, long size)
    {
        string fileName = System.IO.Path.GetFileName(path);
        if (SkippedTextFiles.Contains(fileName) || IsMinifiedFileName(fileName)) return false;
        string extension = System.IO.Path.GetExtension(path);
        if (StructuredDataExtensions.Contains(extension)) return size <= MaxStructuredBytes;
        TextFormat format = TextExtractor.FormatOf(extension);
        return format switch
        {
            TextFormat.None => false,
            TextFormat.Plain or TextFormat.Html or TextFormat.Rtf => size <= MaxPlainBytes,
            _ => size <= MaxDocumentBytes,
        };
    }

    /// <summary>True when a readable file should also receive semantic vectors for meaning search.</summary>
    public static bool EmbedsMeaning(string path)
    {
        string fileName = System.IO.Path.GetFileName(path);
        if (NoMeaningNames.Contains(fileName)) return false;
        string extension = System.IO.Path.GetExtension(path);
        return !NoMeaningExtensions.Contains(extension);
    }

    /// <summary>
    /// Detects minified scripts, single-line JSON dumps and dense encoded blobs in plain or HTML text so they stay
    /// name-only instead of flooding full-text and vector indexes with hundreds of noisy chunks.
    /// </summary>
    public static bool LooksMinifiedOrGenerated(string text)
    {
        if (text.Length < 2048) return false;
        int sampleLength = Math.Min(text.Length, 16_384);
        int whitespace = 0;
        int newlines = 0;
        int currentToken = 0;
        int longestToken = 0;
        for (int i = 0; i < sampleLength; i++)
        {
            char c = text[i];
            if (c == '\n') newlines++;
            if (char.IsWhiteSpace(c))
            {
                whitespace++;
                if (currentToken > longestToken) longestToken = currentToken;
                currentToken = 0;
            }
            else
            {
                currentToken++;
            }
        }
        if (currentToken > longestToken) longestToken = currentToken;
        double whitespaceRatio = (double)whitespace / sampleLength;
        double averageLineLength = (double)sampleLength / (newlines + 1);
        if (whitespaceRatio < 0.03) return true;
        if (averageLineLength > 500 && whitespaceRatio < 0.08) return true;
        return longestToken > 512 && whitespaceRatio < 0.06;
    }
}

/// <summary>Tells whether background work should wait, so indexing never gets in the way of a game or a presentation.</summary>
public static partial class SystemActivity
{
    public enum Reason
    {
        None,
        FullScreen,
        Battery,
    }

    public static Reason ShouldPause(bool inFullScreen, bool onBattery) => EvaluatePause(inFullScreen, onBattery,
        static () => SHQueryUserNotificationState(out int state) == 0 ? state : null,
        ForegroundCoversMonitor,
        static () => GetSystemPowerStatus(out PowerStatus power) ? power.ACLineStatus : null);

    internal static Reason EvaluatePause(bool inFullScreen, bool onBattery, Func<int?> notificationState,
        Func<bool> foregroundCoversMonitor, Func<byte?> acLineStatus)
    {
        if (inFullScreen && notificationState() is int state && FullScreenPause(state, foregroundCoversMonitor)) return Reason.FullScreen;
        if (onBattery && acLineStatus() == 0) return Reason.Battery;
        return Reason.None;
    }

    /// <summary>
    /// Whether a notification state means a game or presentation is running. Exclusive full-screen programs (3) and
    /// presentation mode (4) always pause. "Busy" (2) is also reported for overlays and other states, so it pauses only
    /// when the window in front really covers its whole monitor, as a borderless full-screen game does.
    /// </summary>
    internal static bool FullScreenPause(int state, Func<bool> foregroundCoversMonitor) => state switch
    {
        3 or 4 => true,
        2 => foregroundCoversMonitor(),
        _ => false,
    };

    private static bool ForegroundCoversMonitor()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero || !GetWindowRect(window, out Rect bounds)) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */), ref info)) return false;
        Rect monitor = info.Monitor;
        return bounds.Left <= monitor.Left && bounds.Top <= monitor.Top && bounds.Right >= monitor.Right && bounds.Bottom >= monitor.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr window, out Rect rect);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>Lowers the processor, disk and memory priority of the calling thread.</summary>
    public static void EnterBackgroundMode() => SetThreadPriority(GetCurrentThread(), 0x00010000);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out PowerStatus status);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriority(IntPtr thread, int priority);
}

/// <summary>
/// Owns the loaded model. It is loaded on first use and released promptly after background indexing finishes, on
/// fullscreen or battery pauses, or after an idle search window, so graphics memory and RAM are only held while needed.
/// Callers hold a lease while they use it.
/// </summary>
public sealed class EmbedderHost : IDisposable
{
    public static readonly TimeSpan DefaultIdleTime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultBackgroundIdleTime = TimeSpan.FromSeconds(20);

    private readonly Func<IEmbedder> _factory;
    private readonly TimeSpan _idleTime;
    private readonly TimeSpan _backgroundIdleTime;
    private readonly Lock _gate = new();
    private readonly Timer _timer;
    private IEmbedder? _embedder;
    private int _leases;
    private DateTime _releaseAfter;
    private bool _disposed;

    public EmbedderHost(Func<IEmbedder> factory, TimeSpan? idleTime = null, TimeSpan? backgroundIdleTime = null, TimeSpan? pollInterval = null)
    {
        _factory = factory;
        _idleTime = idleTime ?? DefaultIdleTime;
        _backgroundIdleTime = backgroundIdleTime ?? (_idleTime < DefaultBackgroundIdleTime ? _idleTime : DefaultBackgroundIdleTime);
        TimeSpan poll = pollInterval ?? TimeSpan.FromSeconds(10);
        _timer = new Timer(_ => ReleaseIfIdle(), null, poll, poll);
    }

    /// <summary>Where the model runs, or null while it is not loaded.</summary>
    public string? Device
    {
        get
        {
            lock (_gate) return _embedder?.Device;
        }
    }

    public bool IsLoaded
    {
        get
        {
            lock (_gate) return _embedder is not null;
        }
    }

    /// <summary>Loads the model when needed. Dispose the lease when done; the model stays warm until idle.</summary>
    public Lease Acquire() => Acquire(_idleTime);

    /// <summary>Loads the model for background indexing using the shorter background idle hold.</summary>
    public Lease AcquireBackground() => Acquire(_backgroundIdleTime);

    private Lease Acquire(TimeSpan holdDuration)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _embedder ??= _factory();
            _leases++;
            ExtendHold(holdDuration);
            return new Lease(this, _embedder, holdDuration);
        }
    }

    private void ExtendHold(TimeSpan holdDuration)
    {
        DateTime candidate = DateTime.UtcNow + holdDuration;
        if (candidate > _releaseAfter) _releaseAfter = candidate;
    }

    private void Return(TimeSpan holdDuration)
    {
        lock (_gate)
        {
            _leases--;
            ExtendHold(holdDuration);
            if (_disposed && _leases == 0)
            {
                _embedder?.Dispose();
                _embedder = null;
                _releaseAfter = DateTime.MinValue;
            }
        }
    }

    /// <summary>Releases the loaded model immediately when no search or indexing lease is active.</summary>
    public bool ReleaseIfUnused()
    {
        lock (_gate)
        {
            if (_embedder is null || _leases > 0) return false;
            _embedder.Dispose();
            _embedder = null;
            _releaseAfter = DateTime.MinValue;
            return true;
        }
    }

    private void ReleaseIfIdle()
    {
        lock (_gate)
        {
            if (_embedder is null || _leases > 0 || DateTime.UtcNow < _releaseAfter) return;
            _embedder.Dispose();
            _embedder = null;
            _releaseAfter = DateTime.MinValue;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
            if (_leases == 0)
            {
                _embedder?.Dispose();
                _embedder = null;
                _releaseAfter = DateTime.MinValue;
            }
        }
    }

    public sealed class Lease(EmbedderHost host, IEmbedder embedder, TimeSpan holdDuration) : IDisposable
    {
        private int _returned;

        public IEmbedder Embedder { get; } = embedder;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0) host.Return(holdDuration);
        }
    }
}

public enum IndexerPhase
{
    Starting,
    Scanning,
    Indexing,
    Paused,
    Idle,
    Failed,
}

public sealed record IndexerStatus(IndexerPhase Phase, int Documents, int Files, int Queued, string? Current, string? Detail, string? Device);

/// <summary>
/// Keeps the index in step with the indexed folders. A scan compares the folders with the index and queues new and
/// changed files; folder watchers queue later changes. One background thread with lowered priority reads the text,
/// splits it into pieces, computes their vectors in batches and saves each file in one transaction. It pauses while a
/// full-screen program such as a game runs and, if set, while the PC runs on battery. It never changes the user's files.
/// </summary>
public sealed class Indexer : IDisposable
{
    private const int BatchChunks = 48;
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private readonly IndexStore _store;
    private readonly EmbedderHost _host;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, DateTime> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<WorkItem> _queue = new();
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private volatile bool _stopping;
    private volatile bool _rescan;
    private IReadOnlyList<string> _roots = [];
    private long _rootsVersion;
    private bool _pendingRulesCommit;
    private long _pendingRulesGeneration;

    /// <summary>Completes only after the worker has stopped using its database and model.</summary>
    public Task Completion => _completed.Task;
    private IndexerStatus _status = new(IndexerPhase.Starting, 0, 0, 0, null, null, null);
    private DateTime _lastReport;
    private long _nextActivityCheck;
    private SystemActivity.Reason _activityReason;
    private bool _checkedFullScreen, _checkedBattery;

    public bool PauseInFullScreen { get; set; } = true;

    public bool PauseOnBattery { get; set; } = true;

    /// <summary>Set by the user to stop indexing until it is cleared.</summary>
    public bool UserPaused { get; set; }

    public IndexerStatus Status
    {
        get
        {
            lock (_gate) return _status;
        }
    }

    /// <summary>Raised on the indexer's thread, at most twice a second, and always when the phase changes.</summary>
    public event Action<IndexerStatus>? StatusChanged;

    public Indexer(IndexStore store, EmbedderHost host) : this(store, host, SystemActivity.ShouldPause) { }

    private readonly Func<bool, bool, SystemActivity.Reason> _activity;

    internal Indexer(IndexStore store, EmbedderHost host, Func<bool, bool, SystemActivity.Reason> activity)
    {
        _store = store;
        _host = host;
        _activity = activity;
        _thread = new Thread(Run) { IsBackground = true, Name = "Nax-Explorer indexer", Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>Starts indexing the folders. Call <see cref="SetRoots"/> later to change them.</summary>
    public void Start(IReadOnlyList<string> roots)
    {
        SetRoots(roots);
        _thread.Start();
    }

    /// <summary>Changes the indexed folders. Files outside the new folders leave the index at the next scan.</summary>
    public void SetRoots(IReadOnlyList<string> roots)
    {
        var existing = roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        lock (_gate)
        {
            if (_stopping) return;
            _roots = existing;
            _rootsVersion++;
            _pendingRulesCommit = false;
            _queue.Clear();
            _queued.Clear();
            _changed.Clear();
            _rescan = true;
        }
        RestartWatchers();
        Rescan();
    }

    public void Rescan()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _rescan = true;
            _wake.Set();
        }
    }

    /// <summary>Lets the indexer check its pause conditions and queue again at once.</summary>
    public void Nudge()
    {
        lock (_gate) { if (!_stopping) _wake.Set(); }
    }

    private void RestartWatchers()
    {
        lock (_gate)
        {
            if (_stopping) return;
            foreach (FileSystemWatcher watcher in _watchers) watcher.Dispose();
            _watchers.Clear();
            foreach (string root in _roots)
            {
                try
                {
                    var watcher = new FileSystemWatcher(root)
                    {
                        IncludeSubdirectories = true,
                        // Attributes too: a cloud file that the sync app downloads changes only its attributes, and
                        // becomes readable for the index then.
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                        InternalBufferSize = 64 * 1024,
                    };
                    watcher.Created += (_, e) => Changed(e.FullPath);
                    // A folder reports a change when its attributes or its list of files change; new, renamed and
                    // deleted files report themselves, so walking the whole folder again would only cost time.
                    // A file whose attributes change costs one look: unchanged size and date end it at once.
                    watcher.Changed += (_, e) =>
                    {
                        if (!Directory.Exists(e.FullPath)) Changed(e.FullPath);
                    };
                    watcher.Deleted += (_, e) => Changed(e.FullPath);
                    watcher.Renamed += (_, e) =>
                    {
                        Changed(e.OldFullPath);
                        Changed(e.FullPath);
                    };
                    // Too many changes at once: a scan finds them all.
                    watcher.Error += (_, _) => Rescan();
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    // Without a watcher the folder is still indexed by every scan.
                }
            }
        }
    }

    private void Changed(string path)
    {
        lock (_gate)
        {
            if (_stopping) return;
            _changed[path] = DateTime.UtcNow;
            _wake.Set();
        }
    }

    private void Run()
    {
        try { RunUntilStopped(); }
        finally
        {
            // Synchronize disposal with RequestStop so setting _stopping cannot race _stop.Cancel() / _wake.Set().
            lock (_gate)
            {
                _stopping = true;
                _wake.Dispose();
                _stop.Dispose();
            }
            _completed.TrySetResult();
        }
    }

    private void RunUntilStopped()
    {
        SystemActivity.EnterBackgroundMode();
        while (!_stopping)
        {
            try
            {
                if (!WaitForResume()) break;
                bool rescan;
                lock (_gate) { rescan = _rescan; _rescan = false; }
                if (rescan)
                {
                    Scan();
                }
                TakeSettledChanges();
                if (QueueCount == 0)
                {
                    CommitPendingRulesIfDrained();
                    Report(IndexerPhase.Idle, null, null, force: _status.Phase != IndexerPhase.Idle);
                    // Power and foreground changes do not produce file events. Keep pause status current even
                    // with an empty queue, rather than waiting thirty seconds for the next idle wake-up.
                    _wake.WaitOne(TimeSpan.FromSeconds(PauseOnBattery || PauseInFullScreen || !_changed.IsEmpty ? 1 : 30));
                    continue;
                }
                IndexBatch();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (_stopping) break;
                Report(IndexerPhase.Failed, null, ex.Message, force: true);
                _wake.WaitOne(TimeSpan.FromSeconds(30));
            }
        }
    }

    /// <summary>Pauses scanning and watcher processing too, before either can read folders or change the index.</summary>
    private bool WaitForResume()
    {
        while (!_stopping)
        {
            bool userPaused = UserPaused;
            SystemActivity.Reason reason = userPaused ? SystemActivity.Reason.None : ActivityReason();
            if (!userPaused && reason == SystemActivity.Reason.None) return true;
            _host.ReleaseIfUnused();
            Report(IndexerPhase.Paused, null, userPaused ? "user" : reason == SystemActivity.Reason.FullScreen ? "fullscreen" : "battery", force: _status.Phase != IndexerPhase.Paused);
            _wake.WaitOne(TimeSpan.FromSeconds(1));
        }
        return false;
    }

    private SystemActivity.Reason ActivityReason()
    {
        // Check between files without asking Windows about the foreground window for every entry of a large scan.
        long now = Environment.TickCount64;
        bool fullScreen = PauseInFullScreen, battery = PauseOnBattery;
        if (now >= _nextActivityCheck || fullScreen != _checkedFullScreen || battery != _checkedBattery)
        {
            _activityReason = _activity(fullScreen, battery);
            _checkedFullScreen = fullScreen;
            _checkedBattery = battery;
            _nextActivityCheck = now + 250;
        }
        return _activityReason;
    }

    private int QueueCount
    {
        get
        {
            lock (_gate) return _queue.Count;
        }
    }

    private void Enqueue(WorkItem item, bool first)
    {
        lock (_gate)
        {
            if (!_queued.Add(item.Path)) return;
            if (first) _queue.AddFirst(item);
            else _queue.AddLast(item);
        }
    }

    private WorkItem? Dequeue()
    {
        lock (_gate)
        {
            if (_queue.First is not { } node) return null;
            _queue.RemoveFirst();
            _queued.Remove(node.Value.Path);
            return node.Value;
        }
    }

    /// <summary>Compares the indexed folders with the index: queues new and changed documents and forgets what is gone.</summary>
    private void Scan()
    {
        IReadOnlyList<string> roots;
        long generation;
        lock (_gate) { roots = _roots; generation = _rootsVersion; }
        Report(IndexerPhase.Scanning, null, null, force: true);
        bool rulesUpgraded = _store.GetMeta("rules") != IndexRules.RulesVersion.ToString();
        Dictionary<string, KnownFile> known = _store.KnownFiles();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = new List<WorkItem>();
        var names = new List<(string, long, long)>();
        var downgradeIds = new List<long>();
        var stripVectorIds = new List<long>();
        var upgradeReindexCount = 0;
        foreach (string root in roots)
        {
            foreach (FileEntry entry in Walk(root))
            {
                if (!WaitForResume() || _rescan) return;
                lock (_gate) { if (_stopping || generation != _rootsVersion) return; }
                seen.Add(entry.FullPath);
                int beforeWork = work.Count;
                KnownFile? existing = known.GetValueOrDefault(entry.FullPath);
                Consider(entry, existing, work, names, downgradeIds, stripVectorIds, rulesUpgraded);
                if (rulesUpgraded && work.Count > beforeWork && existing is not null && existing.Size == entry.Size && existing.Modified == entry.ModifiedUtc.Ticks)
                    upgradeReindexCount++;
                if (names.Count >= 2000)
                {
                    if (!WaitForResume()) return;
                    lock (_gate)
                    {
                        if (_stopping || generation != _rootsVersion) return;
                        _store.SaveNamesOnly(names);
                    }
                    names.Clear();
                }
                if (seen.Count % 500 == 0) Report(IndexerPhase.Scanning, null, null);
            }
        }
        if (!WaitForResume()) return;
        lock (_gate)
        {
            if (_stopping || generation != _rootsVersion) return;
            _store.SaveNamesOnly(names);
            if (downgradeIds.Count > 0) _store.DowngradeToNameOnly(downgradeIds);
            if (stripVectorIds.Count > 0) _store.StripVectors(stripVectorIds);
            _store.Remove(known.Where(k => !seen.Contains(k.Key)).Select(k => k.Value.Id).ToList());
            if (rulesUpgraded)
            {
                if (upgradeReindexCount == 0)
                {
                    _store.SetMeta("rules", IndexRules.RulesVersion.ToString());
                    _pendingRulesCommit = false;
                }
                else
                {
                    // Defer persisting rules_version until queued upgrade re-extractions drain cleanly.
                    _pendingRulesCommit = true;
                    _pendingRulesGeneration = generation;
                }
            }
            // The most recently changed documents are read first.
            foreach (WorkItem item in work.OrderByDescending(w => w.Modified)) Enqueue(item, first: false);
        }
        Report(IndexerPhase.Scanning, null, null, force: true);
    }

    private void CommitPendingRulesIfDrained()
    {
        lock (_gate)
        {
            if (!_pendingRulesCommit || _stopping || _rescan || _queue.Count > 0 || _pendingRulesGeneration != _rootsVersion) return;
            _store.SetMeta("rules", IndexRules.RulesVersion.ToString());
            _pendingRulesCommit = false;
        }
    }

    private static void Consider(
        FileEntry entry,
        KnownFile? known,
        List<WorkItem> work,
        List<(string, long, long)> names,
        List<long>? downgradeIds = null,
        List<long>? stripVectorIds = null,
        bool rulesUpgraded = false)
    {
        long modified = entry.ModifiedUtc.Ticks;
        bool readsText = IndexRules.ReadsText(entry.FullPath, entry.Size);
        bool unchanged = known is not null && known.Size == entry.Size && known.Modified == modified;
        if (unchanged)
        {
            if (known!.State == FileState.Indexed)
            {
                if (!readsText)
                {
                    downgradeIds?.Add(known.Id);
                }
                else if (rulesUpgraded)
                {
                    if (!IndexRules.EmbedsMeaning(entry.FullPath))
                    {
                        stripVectorIds?.Add(known.Id);
                    }
                    else if (TextExtractor.FormatOf(Path.GetExtension(entry.FullPath)) == TextFormat.Html)
                    {
                        work.Add(new WorkItem(entry.FullPath, entry.Size, modified));
                    }
                }
            }
            return;
        }
        if (readsText) work.Add(new WorkItem(entry.FullPath, entry.Size, modified));
        else
        {
            if (known is { State: FileState.Indexed }) downgradeIds?.Add(known.Id);
            names.Add((entry.FullPath, entry.Size, modified));
        }
    }

    private static IEnumerable<FileEntry> Walk(string root)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = 0 };
        var entries = new FileSystemEnumerable<FileEntry>(root, DirectoryReader.ToEntry, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !IndexRules.SkipFile(entry.Attributes),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IndexRules.SkipFolder(entry.ToFullPath(), entry.FileName.ToString(), entry.Attributes),
        };
        IEnumerator<FileEntry> enumerator;
        try
        {
            enumerator = entries.GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        using (enumerator)
        {
            while (true)
            {
                try
                {
                    if (!enumerator.MoveNext()) yield break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    yield break;
                }
                yield return enumerator.Current;
            }
        }
    }

    /// <summary>Handles watcher events that have been quiet for a few seconds, so files are read after they are written.</summary>
    private void TakeSettledChanges()
    {
        if (_changed.IsEmpty) return;
        DateTime now = DateTime.UtcNow;
        IReadOnlyList<string> roots;
        long generation;
        lock (_gate) { roots = _roots; generation = _rootsVersion; }
        foreach (var (path, time) in _changed)
        {
            if (!WaitForResume()) return;
            lock (_gate) { if (_stopping || generation != _rootsVersion) return; }
            if (now - time < Settle) continue;
            if (!_changed.TryRemove(new KeyValuePair<string, DateTime>(path, time))) continue;
            if (!Included(path, roots))
            {
                _store.RemoveUnder(path);
                continue;
            }
            if (Directory.Exists(path))
            {
                // A new or renamed folder: everything in it is looked at.
                var names = new List<(string, long, long)>();
                var work = new List<WorkItem>();
                var downgradeIds = new List<long>();
                foreach (FileEntry entry in Walk(path))
                {
                    if (!WaitForResume()) return;
                    Consider(entry, _store.Find(entry.FullPath), work, names, downgradeIds);
                }
                if (!WaitForResume()) return;
                lock (_gate)
                {
                    if (_stopping || generation != _rootsVersion) return;
                    _store.SaveNamesOnly(names);
                    if (downgradeIds.Count > 0) _store.DowngradeToNameOnly(downgradeIds);
                    foreach (WorkItem item in work) Enqueue(item, first: true);
                }
                continue;
            }
            FileEntry? file = DirectoryReader.ReadOne(path);
            if (file is null || file.IsContainer || IndexRules.SkipFile(file.Attributes))
            {
                // Gone: the file itself, or a folder with everything that was in it.
                if (_store.Find(path) is not null) _store.Remove(path);
                else _store.RemoveUnder(path);
                continue;
            }
            var fileWork = new List<WorkItem>();
            var fileNames = new List<(string, long, long)>();
            var fileDowngrade = new List<long>();
            Consider(file, _store.Find(file.FullPath), fileWork, fileNames, fileDowngrade);
            lock (_gate)
            {
                if (_stopping || generation != _rootsVersion) return;
                _store.SaveNamesOnly(fileNames);
                if (fileDowngrade.Count > 0) _store.DowngradeToNameOnly(fileDowngrade);
                foreach (WorkItem item in fileWork) Enqueue(item, first: true);
            }
        }
    }

    /// <summary>Reads a few documents, computes the vectors of all their pieces in one go and saves each document.</summary>
    private void IndexBatch()
    {
        long generation;
        lock (_gate) generation = _rootsVersion;
        var prepared = new List<(WorkItem Item, List<string> Chunks, string Title, string FileName, bool EmbedMeaning)>();
        int pieces = 0;
        while (pieces < BatchChunks && WaitForResume() && Dequeue() is { } item)
        {
            if (!Current(item.Path, generation)) continue;
            Report(IndexerPhase.Indexing, item.Path, null);
            string? text = TextExtractor.Extract(item.Path, IndexRules.MaxChars, token: _stop.Token);
            TextFormat format = TextExtractor.FormatOf(Path.GetExtension(item.Path));
            bool skipAsMinified = text is not null && format is TextFormat.Plain or TextFormat.Html && IndexRules.LooksMinifiedOrGenerated(text);
            if (text is null || string.IsNullOrWhiteSpace(text) || skipAsMinified)
            {
                if (!WaitForResume()) return;
                lock (_gate)
                {
                    if (Current(item.Path, generation)) _store.Save(item.Path, item.Size, item.Modified, text is null ? FileState.Failed : FileState.NameOnly, []);
                }
                continue;
            }
            List<string> chunks = Chunker.Split(text);
            string fileName = Path.GetFileName(item.Path);
            string title = Path.GetFileNameWithoutExtension(item.Path);
            bool embedMeaning = IndexRules.EmbedsMeaning(item.Path);
            prepared.Add((item, chunks, title, fileName, embedMeaning));
            pieces += chunks.Count;
        }
        if (prepared.Count == 0 || !WaitForResume()) return;
        lock (_gate) { if (_stopping || generation != _rootsVersion) return; }

        var inputs = new List<string>(pieces);
        foreach (var (_, chunks, title, _, embedMeaning) in prepared)
        {
            if (!embedMeaning) continue;
            foreach (string chunk in chunks) inputs.Add("passage: " + title + "\n" + chunk);
        }
        float[][] vectors = [];
        if (inputs.Count > 0)
        {
            using EmbedderHost.Lease lease = _host.AcquireBackground();
            vectors = lease.Embedder.Embed(inputs, _stop.Token);
        }
        int next = 0;
        foreach (var (item, chunks, _, fileName, embedMeaning) in prepared)
        {
            // Power can change during a native model call. Retain its results in memory until indexing may
            // resume instead of committing them to the database after the pause condition became active.
            if (!WaitForResume()) return;
            var stored = new List<StoredChunk>(chunks.Count);
            for (int i = 0; i < chunks.Count; i++)
            {
                // Include the full file name (with extension) in the first piece so exact-word queries can match it too.
                string body = i == 0 ? fileName + "\n" + chunks[i] : chunks[i];
                sbyte[] vector = embedMeaning ? VectorMath.Quantize(vectors[next++]) : [];
                stored.Add(new StoredChunk(body, vector));
            }
            lock (_gate)
            {
                if (Current(item.Path, generation)) _store.Save(item.Path, item.Size, item.Modified, FileState.Indexed, stored);
            }
        }
        Report(IndexerPhase.Indexing, prepared[^1].Item.Path, null, force: QueueCount == 0);
    }

    private void Report(IndexerPhase phase, string? current, string? detail, bool force = false)
    {
        if (_stopping) return;
        DateTime now = DateTime.UtcNow;
        if (!force && now - _lastReport < TimeSpan.FromMilliseconds(500)) return;
        _lastReport = now;
        var (files, documents, _) = _store.Counts();
        var status = new IndexerStatus(phase, documents, files, QueueCount, current, detail, _host.Device);
        lock (_gate) _status = status;
        StatusChanged?.Invoke(status);
    }

    /// <summary>
    /// Signals the worker thread to stop without blocking the caller. Await <see cref="Completion"/> when waiting for
    /// the database and model to be released.
    /// </summary>
    public void RequestStop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _stop.Cancel();
            _wake.Set();
            foreach (FileSystemWatcher watcher in _watchers) watcher.Dispose();
            _watchers.Clear();
        }
        if ((_thread.ThreadState & System.Threading.ThreadState.Unstarted) != 0)
        {
            _wake.Dispose();
            _stop.Dispose();
            _completed.TrySetResult();
        }
    }

    public void Dispose()
    {
        RequestStop();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(10));
    }

    private bool Current(string path, long generation)
    {
        lock (_gate)
        {
            if (_stopping || generation != _rootsVersion || !Included(path, _roots)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) == 0 && !IndexRules.SkipFile(attributes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Watcher events obey the same ancestor exclusions as a full scan.</summary>
    private static bool Included(string path, IReadOnlyList<string> roots)
    {
        foreach (string root in roots)
        {
            if (!PathTools.IsSameOrInside(path, root)) continue;
            try
            {
                string? folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                while (folder is not null && !PathTools.SameLocation(folder, root))
                {
                    if (IndexRules.SkipFolder(folder, Path.GetFileName(folder), File.GetAttributes(folder))) break;
                    folder = Path.GetDirectoryName(folder);
                }
                if (folder is not null && PathTools.SameLocation(folder, root)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private sealed record WorkItem(string Path, long Size, long Modified);
}
