using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Health state of the <see cref="WatcherManager"/>'s underlying
/// <see cref="FileSystemWatcher"/> fleet.
/// </summary>
public enum WatcherHealthState
{
    /// <summary>
    /// No watchers have been initialised yet, OR every watcher was disabled
    /// because creation failed for every configured directory, OR
    /// <c>BLAZEDEX_WATCHER=0</c> has suppressed initialisation.
    /// </summary>
    Disabled,

    /// <summary>
    /// At least one <see cref="FileSystemWatcher"/> is raising events.
    /// Fast-path in <c>IndexService.GetSnapshotAsync</c> may consult
    /// <see cref="WatcherManager.IsHinted"/> to skip the stat re-check
    /// while still honouring the verified-clean window.
    /// </summary>
    Enabled,

    /// <summary>
    /// Recreation budget exhausted (3 failures within 10 seconds). The
    /// watcher stops attempting to recover for the remainder of the
    /// session. The fast-path condition treats this as "always hinted"
    /// via the state gate — <see cref="IndexService"/> falls back to the
    /// Step 3 stat-every-call behaviour.
    /// </summary>
    Failed,
}

/// <summary>
/// Passive dirty-hint provider built on top of a fleet of per-project
/// <see cref="FileSystemWatcher"/> instances. The watcher is a LATENCY
/// hint only — the stat fingerprint check in <see cref="IndexService"/>
/// remains the sole source of truth for freshness.
/// </summary>
/// <remarks>
/// <para>
/// Contract with <see cref="IndexService"/>:
/// <list type="number">
///   <item><description>After a successful stat-clean, <see cref="IndexService"/> calls <see cref="ClearHint"/>. The verified-clean window starts.</description></item>
///   <item><description>Any <see cref="FileSystemWatcher"/> event sets <see cref="IsHinted"/> to <see langword="true"/>. The next tool call must run the full stat check.</description></item>
///   <item><description>On <see cref="FileSystemWatcher.Error"/> we fail-safe: set the hint, log, attempt recreation with a bounded retry budget.</description></item>
/// </list>
/// </para>
/// <para>
/// Watcher unreliability surface (PLAN.md §Freshness): SMB, WSL bridge,
/// save-bursts, symlinks, suspend/resume, and buffer overflow all drop
/// events. The fast-path is therefore gated on a short window (default
/// 250ms) so any dropped event is masked by a stale window that the stat
/// check will immediately verify.
/// </para>
/// </remarks>
public sealed class WatcherManager : IDisposable
{
    // WHY: fail-safe default. Until Initialize runs we MUST assume the cache
    // is dirty so the IndexService stat path never gets skipped on a pre-init
    // read. Interlocked-friendly representation: 0 = clean, 1 = hinted.
    private const int HintedTrue = 1;
    private const int HintedFalse = 0;

    private const int InternalBufferSize = 65536;
    private const int RecreationWindowSeconds = 10;
    private const int RecreationFailureLimit = 3;

    private readonly ILogger<WatcherManager> _logger;
    private readonly Lock _watchersLock = new();
    private readonly List<DateTimeOffset> _recentFailures = [];

    private List<FileSystemWatcher> _watchers = [];
    private int _hinted = HintedTrue;
    private WatcherHealthState _health = WatcherHealthState.Disabled;
    private bool _disposed;

    public WatcherManager(ILogger<WatcherManager> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Current health of the watcher fleet. Read by <see cref="IndexService"/>
    /// to gate the fast-path on <see cref="WatcherHealthState.Enabled"/>.
    /// </summary>
    public WatcherHealthState Health
    {
        get
        {
            lock (_watchersLock)
            {
                return _health;
            }
        }
    }

    /// <summary>
    /// <see langword="true"/> when any watcher has observed a filesystem
    /// event since the last <see cref="ClearHint"/>, OR when the watcher
    /// has never been initialised (fail-safe), OR when an <see cref="FileSystemWatcher.Error"/>
    /// event forced the hint on. Thread-safe.
    /// </summary>
    public bool IsHinted => Volatile.Read(ref _hinted) == HintedTrue;

    /// <summary>
    /// Disposes any existing watchers and creates one per project directory.
    /// Per-directory creation failures are tolerated (the others still come
    /// up). If every directory fails the manager stays in
    /// <see cref="WatcherHealthState.Disabled"/> and the hint remains
    /// <see langword="true"/> so <see cref="IndexService"/> falls back to
    /// the Step 3 stat-every-call behaviour.
    /// </summary>
    /// <param name="projectDirectories">Absolute paths to watch (one per loaded project).</param>
    public void Initialize(IReadOnlyList<string> projectDirectories)
    {
        ArgumentNullException.ThrowIfNull(projectDirectories);

        lock (_watchersLock)
        {
            if (_disposed)
            {
                return;
            }

            // WHY: FileSystemWatcher events dispatch on ThreadPool threads.
            // An in-flight OnChanged from the about-to-be-disposed watcher set
            // can execute between unsubscribe and hint-reset — without this
            // carry-over a legitimate concurrent edit landing during Initialize
            // would get clobbered and hidden by the fast-path window for up to
            // VerifiedCleanWindowMs. The bounded window still eventually catches
            // it via the stat check, but we preserve the hint to minimise latency.
            var preInitHint = Volatile.Read(ref _hinted);
            DisposeWatchersUnderLock();

            if (projectDirectories.Count == 0)
            {
                _health = WatcherHealthState.Disabled;
                Volatile.Write(ref _hinted, HintedTrue);
                return;
            }

            var created = new List<FileSystemWatcher>(projectDirectories.Count);
            foreach (var directory in projectDirectories)
            {
                var watcher = TryCreateWatcherUnderLock(directory);
                if (watcher is not null)
                {
                    created.Add(watcher);
                }
            }

            _watchers = created;
            if (created.Count == 0)
            {
                _health = WatcherHealthState.Disabled;
                Volatile.Write(ref _hinted, HintedTrue);
                _logger.LogWarning(
                    "WatcherManager: all {Count} directories failed to initialise; watcher disabled",
                    projectDirectories.Count);
                return;
            }

            // WHY: reset hint BEFORE enabling events so the post-Initialize
            // state is synchronised with the just-built clean snapshot.
            // Events created after this line will correctly flip the hint.
            Volatile.Write(ref _hinted, HintedFalse);

            // WHY: EnableRaisingEvents is flipped on LAST, after all watchers are
            // wired and the hint has been reset, so that no watcher begins firing
            // events into an uninitialised hint field.
            foreach (var watcher in created)
            {
                watcher.EnableRaisingEvents = true;
            }

            // WHY: preserve any hint set during Init — either carry-over from the
            // old set's in-flight events that raced the dispose, or a brand-new
            // event from the NEW set that fired between its EnableRaisingEvents
            // flip and here. Either way, the next tool call MUST run the full
            // stat check instead of hitting the fast-path.
            if (preInitHint == HintedTrue)
            {
                Volatile.Write(ref _hinted, HintedTrue);
            }

            _health = WatcherHealthState.Enabled;
            _logger.LogInformation(
                "WatcherManager: {Count} of {Total} directories watched",
                created.Count,
                projectDirectories.Count);
        }
    }

    /// <summary>
    /// Resets the dirty hint. Called by <see cref="IndexService"/> right
    /// after a successful stat-clean — the subsequent fast-path window
    /// starts here.
    /// </summary>
    public void ClearHint()
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _hinted, HintedFalse);
    }

    public void Dispose()
    {
        lock (_watchersLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeWatchersUnderLock();
            _health = WatcherHealthState.Disabled;
            Volatile.Write(ref _hinted, HintedTrue);
        }
    }

    private FileSystemWatcher? TryCreateWatcherUnderLock(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            _logger.LogWarning(
                "WatcherManager: skipping non-existent directory {Directory}",
                directory);
            return null;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = InternalBufferSize,
                NotifyFilter = NotifyFilters.LastWrite
                    | NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime,
            };

            watcher.Created += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Error += OnError;
            return watcher;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            _logger.LogWarning(
                ex,
                "WatcherManager: failed to create watcher for {Directory}; skipping",
                directory);
            return null;
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        Interlocked.Exchange(ref _hinted, HintedTrue);
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        // WHY: fail-safe — buffer overflow etc. means we MUST assume drift.
        // The stat check in IndexService is the only recovery mechanism.
        Interlocked.Exchange(ref _hinted, HintedTrue);
        var exception = e.GetException();
        _logger.LogWarning(exception, "WatcherManager: FileSystemWatcher.Error — hint forced on; attempting recreation");

        if (!TryRecordFailureAndCheckBudget())
        {
            return;
        }

        if (sender is FileSystemWatcher failed)
        {
            TryRecreate(failed);
        }
    }

    private bool TryRecordFailureAndCheckBudget()
    {
        lock (_watchersLock)
        {
            var now = DateTimeOffset.UtcNow;
            var cutoff = now - TimeSpan.FromSeconds(RecreationWindowSeconds);
            _recentFailures.RemoveAll(ts => ts < cutoff);
            _recentFailures.Add(now);
            if (_recentFailures.Count > RecreationFailureLimit)
            {
                if (_health != WatcherHealthState.Failed)
                {
                    _health = WatcherHealthState.Failed;
                    _logger.LogWarning(
                        "WatcherManager: recreation budget exhausted ({Count} failures in {Window}s); watcher marked Failed for this session",
                        _recentFailures.Count,
                        RecreationWindowSeconds);
                }

                return false;
            }

            return true;
        }
    }

    private void TryRecreate(FileSystemWatcher failed)
    {
        lock (_watchersLock)
        {
            if (_disposed || _health == WatcherHealthState.Failed)
            {
                return;
            }

            var path = failed.Path;
            try
            {
                failed.EnableRaisingEvents = false;
                failed.Created -= OnChanged;
                failed.Changed -= OnChanged;
                failed.Deleted -= OnChanged;
                failed.Renamed -= OnChanged;
                failed.Error -= OnError;
                failed.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WatcherManager: ignoring dispose exception for {Path}", path);
            }

            _watchers.Remove(failed);

            var replacement = TryCreateWatcherUnderLock(path);
            if (replacement is null)
            {
                if (_watchers.Count == 0)
                {
                    _health = WatcherHealthState.Disabled;
                    Volatile.Write(ref _hinted, HintedTrue);
                }

                return;
            }

            replacement.EnableRaisingEvents = true;
            _watchers.Add(replacement);
        }
    }

    private void DisposeWatchersUnderLock()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Created -= OnChanged;
                watcher.Changed -= OnChanged;
                watcher.Deleted -= OnChanged;
                watcher.Renamed -= OnChanged;
                watcher.Error -= OnError;
                watcher.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WatcherManager: ignoring dispose exception for {Path}", watcher.Path);
            }
        }

        _watchers = [];
    }
}
