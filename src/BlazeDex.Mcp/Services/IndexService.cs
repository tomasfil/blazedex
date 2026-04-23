using System.Collections.Immutable;
using System.Diagnostics;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Persistence;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Tier 1 in-memory cache around <see cref="ProjectIndexer"/>.
/// Enforces the non-negotiable validate-every-call freshness rule:
/// every request recomputes the stat fingerprint against the filesystem
/// and rebuilds the snapshot if anything diverged.
/// </summary>
/// <remarks>
/// <para>
/// Step 4 task 03: freshness iterates over per-project fingerprints stored
/// on each <see cref="ProjectSnapshot"/>. Any project whose directory
/// fingerprint no longer matches forces a rebuild.
/// </para>
/// <para>
/// Step 4 task 04: drift now also computes the reverse-dependency closure
/// via <see cref="ProjectDependencyGraph.GetReverseClosure(IEnumerable{string})"/>
/// and logs the scope at the point of the rebuild. The rebuild itself is
/// still a full solution rebuild — this is the locked Step 4 decision
/// (<c>task-04-reverse-dep-invalidation.md</c> §"Locked design decision").
/// A future task can swap the rebuild path for a true partial rebuild
/// without changing this class's public contract because the closure is
/// already materialised.
/// </para>
/// </remarks>
public sealed class IndexService
{
    // WHY: Phase 2 Batch 10 E2 — when the reverse-dep closure covers >=80%
    // of the indexed project set, the partial-rebuild path pays strictly more
    // complexity than a fresh full rebuild (closure computation + subset
    // workspace + dedupe seeding + merge). The threshold caps pathological
    // drift patterns (monorepo-wide header changes, Directory.Build.props
    // edits) by short-circuiting to the existing full-rebuild code path.
    private const double FullRebuildThreshold = 0.80;

    private readonly ProjectIndexer _indexer;
    private readonly IndexServiceOptions _options;
    private readonly Tier2Cache _tier2Cache;
    private readonly WatcherManager _watcher;
    private readonly WorkspaceLoader _workspaceLoader;
    private readonly ILogger<IndexService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IndexSnapshot? _current;
    private Tier2Snapshot? _tier2Snapshot;
    private bool _tier2Attempted;

    // WHY: fast-path timestamp (task 10). Lock-free read is safe — a stale
    // value can only defer a fast-path hit by one tool call, never serve
    // stale data. The stat check remains authoritative after the window.
    // WHY: torn-read safety — long is 8 bytes, atomically readable via
    // Volatile.Read/Write on 64-bit .NET. DateTimeOffset is 12 bytes and can
    // tear across threadpool reads on the fast-path.
    private long _lastVerifiedCleanTicksUtc = DateTimeOffset.MinValue.UtcTicks;

    public IndexService(
        ProjectIndexer indexer,
        IndexServiceOptions options,
        Tier2Cache tier2Cache,
        WatcherManager watcher,
        WorkspaceLoader workspaceLoader,
        ILogger<IndexService> logger)
    {
        _indexer = indexer;
        _options = options;
        _tier2Cache = tier2Cache;
        _watcher = watcher;
        _workspaceLoader = workspaceLoader;
        _logger = logger;
    }

    /// <summary>
    /// Absolute path to the Tier 2 SQLite database for the current session,
    /// or <see langword="null"/> when Tier 2 is unavailable (LOCALAPPDATA
    /// unresolved, directory-create failure, or no configured target).
    /// Surfaced via <c>get_index_status.tier2_db_path</c>.
    /// </summary>
    public string? Tier2DatabasePath { get; private set; }

    /// <summary>
    /// Whether the most recent <see cref="Tier2Cache.TryLoadMeta(string)"/>
    /// call returned a usable snapshot. Task 07 returns <see langword="true"/>
    /// even on first-run (empty meta) — Tier 2 is "loaded" in the sense that
    /// the DB file opened cleanly; row-level reuse comes in task 08.
    /// </summary>
    public bool Tier2Loaded { get; private set; }

    /// <summary>
    /// Wall-clock milliseconds the last Tier 2 warm-load took, or
    /// <see langword="null"/> when Tier 2 has not yet been attempted /
    /// failed. Surfaced via <c>get_index_status.tier2_last_load_ms</c>.
    /// </summary>
    public double? Tier2LastLoadMs { get; private set; }

    /// <summary>
    /// <see langword="true"/> when a cold build, warm load, or drift-triggered
    /// rebuild is currently holding <see cref="_gate"/>. Read by
    /// <c>DiagnosticsTools.GetIndexStatus</c> to distinguish "cold (nothing ever
    /// built, no build in flight)" from "building (build in flight right now)"
    /// without acquiring the gate. Lock-free: a racing reader may observe a
    /// transient flip at the millisecond boundary around gate acquire/release,
    /// which is acceptable for a diagnostic signal.
    /// </summary>
    /// <remarks>
    /// WHY: the MCP SDK dispatches <c>tools/call</c> handlers concurrently — a
    /// status call racing a cold build would otherwise see <c>_current == null</c>
    /// and report <c>cold</c> + <c>projectCount:0</c> even though another tool
    /// call is mid-build on the same singleton <see cref="IndexService"/>.
    /// <see cref="SemaphoreSlim.CurrentCount"/> is a lock-free atomic read, so
    /// this property preserves the "peek never triggers work" contract that
    /// <see cref="PeekCurrent"/> relies on. The semaphore is constructed with
    /// initial count 1, so <c>CurrentCount == 0</c> iff the gate is held.
    /// </remarks>
    public bool BuildInProgress => _gate.CurrentCount == 0;

    /// <summary>
    /// Returns a fresh <see cref="IndexSnapshot"/>. Sub-millisecond when every
    /// per-project fingerprint matches the current filesystem; full rebuild
    /// (~15-20s per PLAN.md) when anything changed in any project.
    /// </summary>
    public async Task<IndexSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.SolutionPath)
            && string.IsNullOrWhiteSpace(_options.ProjectPath))
        {
            throw new InvalidOperationException(
                "Neither BLAZEDEX_SOLUTION nor BLAZEDEX_PROJECT environment variable is set.");
        }

        var cached = _current;

        // WHY: task 10 fast-path. When the watcher is healthy and has not
        // raised a hint, and the last stat-clean is within the verified-clean
        // window, we skip the stat check entirely. Any dropped watcher event
        // is bounded to the window — the stat check takes over at window end.
        if (cached is not null
            && _options.WatcherEnabled
            && _options.VerifiedCleanWindowMs > 0
            && _watcher.Health == WatcherHealthState.Enabled
            && !_watcher.IsHinted
            && (DateTimeOffset.UtcNow.UtcTicks - Volatile.Read(ref _lastVerifiedCleanTicksUtc))
               < TimeSpan.FromMilliseconds(_options.VerifiedCleanWindowMs).Ticks)
        {
            return cached;
        }

        if (cached is not null && FindStaleProjects(cached).Count == 0)
        {
            Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.UtcNow.UtcTicks);
            _watcher.ClearHint();
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // WHY: re-check after acquiring the gate — another caller may have rebuilt already.
            cached = _current;
            if (cached is not null)
            {
                var staleAfterGate = FindStaleProjects(cached);
                if (staleAfterGate.Count == 0)
                {
                    Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.UtcNow.UtcTicks);
                    _watcher.ClearHint();
                    return cached;
                }

                // WHY: compute the reverse-dep closure and decide between
                // partial rebuild (Phase 2 Batch 10 E2) and the full-rebuild
                // fallback. The threshold check prevents pathological drift
                // patterns from paying partial-rebuild complexity with no
                // latency win.
                var rebuildScope = cached.DependencyGraph.GetReverseClosure(staleAfterGate);
                var totalProjects = cached.ProjectSnapshots.Count;
                var closureSize = rebuildScope.Count;
                var thresholdCount = (int)Math.Ceiling(totalProjects * FullRebuildThreshold);
                var useFullRebuild = totalProjects == 0 || closureSize >= thresholdCount;

                if (useFullRebuild)
                {
                    _logger.LogInformation(
                        "Drift detected in projects [{StaleList}]; reverse-dep closure = [{ClosureList}] ({ClosureSize}/{TotalProjects} ≥ {ThresholdPercent:P0}); falling back to full rebuild",
                        string.Join(", ", staleAfterGate),
                        string.Join(", ", rebuildScope),
                        closureSize,
                        totalProjects,
                        FullRebuildThreshold);
                }
                else
                {
                    _logger.LogInformation(
                        "Drift detected in projects [{StaleList}]; reverse-dep closure = [{ClosureList}] ({ClosureSize}/{TotalProjects} < {ThresholdPercent:P0}); running partial rebuild",
                        string.Join(", ", staleAfterGate),
                        string.Join(", ", rebuildScope),
                        closureSize,
                        totalProjects,
                        FullRebuildThreshold);

                    var partial = await _indexer
                        .BuildPartialAsync(_options, cached, rebuildScope, cancellationToken)
                        .ConfigureAwait(false);

                    // WHY: validate-every-call fingerprint rule (CLAUDE.md
                    // non-negotiable) — the merged snapshot must still pass
                    // the stat check before it is promoted. A reused project
                    // whose directory drifted between the initial staleness
                    // check and now would otherwise silently serve stale rows.
                    var stalePostMerge = FindStaleProjects(partial);
                    if (stalePostMerge.Count != 0)
                    {
                        _logger.LogWarning(
                            "Partial rebuild yielded still-stale projects [{StaleList}]; falling through to full rebuild",
                            string.Join(", ", stalePostMerge));
                    }
                    else
                    {
                        _current = partial;
                        BootstrapWatcher(partial);
                        Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.UtcNow.UtcTicks);
                        _watcher.ClearHint();

                        // WHY: Tier 2 write-back mirrors the full-rebuild
                        // path — every project in the merged snapshot is
                        // re-persisted. Reused projects pay a cheap upsert
                        // but the fingerprint write is idempotent.
                        var partialDatabasePath = Tier2DatabasePath;
                        if (partialDatabasePath is not null)
                        {
                            _ = Task.Run(() => WriteSnapshotBack(partialDatabasePath, partial), CancellationToken.None);
                        }

                        return partial;
                    }
                }
            }
            else
            {
                _logger.LogInformation("Cold build: no snapshot cached.");
                // WHY: first cold-start is the only place Tier 2 can contribute.
                // Task 07 loaded meta/project/fingerprint; task 08 now attempts a
                // full row-table warm-load if every project's fingerprint is clean.
                TryLoadTier2();

                var warm = TryWarmLoadRowTables(cancellationToken);
                if (warm is not null)
                {
                    // WHY: Phase 2 Batch 01 E3 guard — per-project fingerprint
                    // checks cannot detect set-level drift (added or removed
                    // csproj between runs). Validate the warm snapshot's
                    // project set against the same solution-parse + Stage 1
                    // Razor-SDK filter the cold-load path uses so the expected
                    // set matches exactly what BuildAsync would load. Raw
                    // filesystem enumeration cannot do this — a non-Razor
                    // .csproj added under the solution root would otherwise
                    // trigger a false drift. On mismatch, discard and fall
                    // through to the cold Roslyn build path.
                    if (_tier2Snapshot is not null
                        && !await ValidateLiveProjectSetAsync(_tier2Snapshot, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        _logger.LogWarning(
                            "Tier 2 warm-load project set mismatch — discarding snapshot, falling through to cold build");
                    }
                    else
                    {
                        _current = warm;
                        BootstrapWatcher(warm);
                        Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.UtcNow.UtcTicks);
                        return warm;
                    }
                }
            }

            var fresh = await _indexer.BuildAsync(_options, cancellationToken).ConfigureAwait(false);
            _current = fresh;
            BootstrapWatcher(fresh);
            Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.UtcNow.UtcTicks);

            // WHY: cold-build write-back is awaited (race fix — publishing
            // readiness Batch 01). Task 08's original fire-and-forget left a
            // race window where a second cold-start could observe an empty
            // Tier 2 between the first start's BuildAsync return and the
            // background Task.Run's commit. Awaiting inside the gate makes
            // the first call's tail latency cost the SQLite write
            // (~50–200 ms per project) but guarantees Tier 2 is durable
            // before the next caller can race against it. The drift-rebuild
            // write-back further up STAYS fire-and-forget — it runs after
            // the cache is already populated and can never empty Tier 2.
            var databasePath = Tier2DatabasePath;
            if (databasePath is not null)
            {
                await WriteSnapshotBackAsync(databasePath, fresh).ConfigureAwait(false);
            }

            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    private IndexSnapshot? TryWarmLoadRowTables(CancellationToken cancellationToken)
    {
        if (!Tier2Loaded || _tier2Snapshot is null || Tier2DatabasePath is null)
        {
            return null;
        }

        var tier2 = _tier2Snapshot;
        if (tier2.ProjectFingerprints.Count == 0)
        {
            // WHY: first-run DB — no project rows yet. Skip warm-load so the
            // cold build + write-back path populates the cache for the NEXT
            // process start.
            return null;
        }

        foreach (var (csprojPath, storedFingerprint) in tier2.ProjectFingerprints)
        {
            var projectDirectory = Path.GetDirectoryName(csprojPath);
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                _logger.LogInformation(
                    "Tier 2 warm-load aborted: project directory missing for {Project}",
                    csprojPath);
                return null;
            }

            var liveFingerprint = FingerprintBuilder.Build(projectDirectory);
            if (!storedFingerprint.Matches(liveFingerprint))
            {
                _logger.LogInformation(
                    "Tier 2 warm-load aborted: fingerprint drift in {Project} — falling through to cold build",
                    csprojPath);
                return null;
            }
        }

        var projectPaths = tier2.ProjectFingerprints.Keys.ToArray();
        var stopwatch = Stopwatch.StartNew();
        var snapshots = _tier2Cache.ReadProjectSnapshots(Tier2DatabasePath, projectPaths, cancellationToken);
        if (snapshots is null || snapshots.Count == 0)
        {
            return null;
        }

        var snapshot = FoldSnapshots(snapshots, _options.SolutionPath);
        stopwatch.Stop();
        Tier2LastLoadMs = stopwatch.Elapsed.TotalMilliseconds;

        _logger.LogInformation(
            "Tier 2 warm-load served {ComponentCount} components in {Elapsed}ms",
            snapshot.RazorComponents.Length,
            stopwatch.ElapsedMilliseconds);

        return snapshot;
    }

    internal static IndexSnapshot FoldSnapshots(IReadOnlyList<ProjectSnapshot> snapshots, string? solutionPath)
    {
        var projectSnapshotBuilder = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
        var usages = ImmutableArray.CreateBuilder<ComponentUsageRow>();
        var components = ImmutableArray.CreateBuilder<RazorComponentRow>();
        var pages = ImmutableArray.CreateBuilder<RazorPageRow>();
        var bindings = ImmutableArray.CreateBuilder<HandlerBindingRow>();
        var apis = ImmutableArray.CreateBuilder<ComponentApiRow>();
        var renderFragmentDefs = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
        var renderFragmentUsages = ImmutableArray.CreateBuilder<RenderFragmentUsageRow>();
        var cascadingProviders = ImmutableArray.CreateBuilder<CascadingValueProviderRow>();
        var cascadingConsumers = ImmutableArray.CreateBuilder<CascadingValueConsumerRow>();
        var attributeBindings = ImmutableArray.CreateBuilder<ComponentAttributeBindingRow>();
        var renderModes = ImmutableArray.CreateBuilder<RenderModeRow>();
        var navLinkUsages = ImmutableArray.CreateBuilder<NavLinkUsageRow>();
        var navigateToCalls = ImmutableArray.CreateBuilder<NavigateToCallRow>();
        var anchorHrefs = ImmutableArray.CreateBuilder<AnchorHrefRow>();

        foreach (var project in snapshots)
        {
            projectSnapshotBuilder[project.ProjectPath] = project;
            usages.AddRange(project.ComponentUsages);
            components.AddRange(project.RazorComponents);
            pages.AddRange(project.RazorPages);
            bindings.AddRange(project.HandlerBindings);
            apis.AddRange(project.ComponentApis);
            renderFragmentDefs.AddRange(project.RenderFragmentDefs);
            renderFragmentUsages.AddRange(project.RenderFragmentUsages);
            cascadingProviders.AddRange(project.CascadingProviders);
            cascadingConsumers.AddRange(project.CascadingConsumers);
            attributeBindings.AddRange(project.AttributeBindings);
            renderModes.AddRange(project.RenderModes);
            navLinkUsages.AddRange(project.NavLinkUsages);
            navigateToCalls.AddRange(project.NavigateToCalls);
            anchorHrefs.AddRange(project.AnchorHrefs);
        }

        // WHY: the dependency graph is not reconstructed on warm-load — task 08
        // §B keeps the graph as a cold-build-only output. Callers that depend
        // on transitive closure (step 4 task 04 logs only) accept an empty
        // graph on warm-load; a future step can persist project_dep rows and
        // rebuild the graph here without reshaping IndexSnapshot.
        // WHY: Phase 2 Batches 03-08 added nine Layer 2 union arrays as
        // init-only properties on IndexSnapshot (outside the positional ctor)
        // so they are assigned via object-initializer syntax here — without
        // this fold, warm-loaded snapshots return empty arrays for every
        // Phase 2 tool and Batch 10 partial-rebuild would regress.
        return new IndexSnapshot(
            SolutionPath: solutionPath,
            ProjectSnapshots: projectSnapshotBuilder.ToImmutable(),
            DependencyGraph: ProjectDependencyGraph.Empty,
            ProjectCount: snapshots.Count,
            BuiltAtUtc: DateTime.UtcNow,
            BuildDuration: TimeSpan.Zero,
            ComponentUsages: usages.ToImmutable(),
            RazorComponents: components.ToImmutable(),
            RazorPages: pages.ToImmutable(),
            HandlerBindings: bindings.ToImmutable(),
            ComponentApis: apis.ToImmutable(),
            LoadErrors: ImmutableArray<string>.Empty,
            ParseErrors: ImmutableArray<string>.Empty)
        {
            RenderFragmentDefs = renderFragmentDefs.ToImmutable(),
            RenderFragmentUsages = renderFragmentUsages.ToImmutable(),
            CascadingProviders = cascadingProviders.ToImmutable(),
            CascadingConsumers = cascadingConsumers.ToImmutable(),
            AttributeBindings = attributeBindings.ToImmutable(),
            // WHY: cross-project dedup — the same component can appear in multiple
            // project snapshots (shared references). Without dedup, warm-load
            // unions produce duplicate render-mode rows that inflate rule-engine
            // conflict counts.
            RenderModes = ProjectIndexer.DeduplicateRenderModes(renderModes),
            NavLinkUsages = navLinkUsages.ToImmutable(),
            NavigateToCalls = navigateToCalls.ToImmutable(),
            AnchorHrefs = anchorHrefs.ToImmutable(),
        };
    }

    private void WriteSnapshotBack(string databasePath, IndexSnapshot snapshot)
    {
        foreach (var project in snapshot.ProjectSnapshots.Values)
        {
            try
            {
                _tier2Cache.WriteProjectSnapshot(
                    databasePath,
                    project,
                    _options.SolutionPath,
                    CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // WHY: WriteProjectSnapshot re-throws OCE by contract
                // (Tier2Cache.RowTables.cs). Even though CancellationToken.None
                // is passed today, keep the explicit rethrow so a future
                // caller that threads a real token cannot silently downgrade
                // cancellation to a warning log.
                throw;
            }
            catch (Exception ex)
            {
                // WHY: the whole point of write-back is it runs off the hot
                // path — any failure here must never bubble. Tier2Cache already
                // logs at warning; this outer catch defends against unexpected
                // exceptions not yet classified there.
                _logger.LogWarning(ex, "Tier 2 write-back failed for {Project}", project.ProjectPath);
            }
        }
    }

    private async Task WriteSnapshotBackAsync(string databasePath, IndexSnapshot snapshot)
    {
        // WHY: per-project loop mirrors the sync WriteSnapshotBack so the
        // failure semantics are identical — one project's commit failure
        // never aborts the whole write-back, and OperationCanceledException
        // still propagates so the cold-build path can observe cancellation.
        // The await is deliberate: the cold-build caller holds the gate and
        // waits for every project to land in Tier 2 before releasing it.
        foreach (var project in snapshot.ProjectSnapshots.Values)
        {
            try
            {
                await _tier2Cache
                    .WriteProjectSnapshotAsync(
                        databasePath,
                        project,
                        _options.SolutionPath,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Tier 2 cold-build write-back failed for {Project}",
                    project.ProjectPath);
            }
        }
    }

    /// <summary>
    /// Validates a Tier 2 warm-load snapshot's persisted project set against
    /// the live solution-parse + Stage 1 Razor-SDK filter the cold-build path
    /// would compute.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the persisted set equals the discovered set
    /// (case-insensitive ordinal); otherwise <see langword="false"/>. An empty
    /// discovered set is treated as "cannot validate" and returns
    /// <see langword="false"/> so the caller falls through to a cold rebuild.
    /// </returns>
    private async Task<bool> ValidateLiveProjectSetAsync(Tier2Snapshot tier2, CancellationToken ct)
    {
        var expectedPaths = await _workspaceLoader
            .DiscoverExpectedProjectPathsAsync(_options, ct)
            .ConfigureAwait(false);

        if (expectedPaths.IsEmpty)
        {
            _logger.LogWarning(
                "Tier 2 project-set validation: discovery returned empty set — discarding warm-load");
            return false;
        }

        var storedPaths = ImmutableHashSet.CreateRange(
            StringComparer.OrdinalIgnoreCase,
            tier2.ProjectFingerprints.Keys.Select(Path.GetFullPath));

        if (storedPaths.SetEquals(expectedPaths))
        {
            return true;
        }

        // WHY: log counts only, not the full path list — the path list can be
        // arbitrarily long on a large solution and the operator can rerun with
        // debug-level logging if they need the full diff. Counts are enough to
        // diagnose "added/removed N projects between runs" at a glance.
        _logger.LogWarning(
            "Tier 2 project-set drift detected: persisted={PersistedCount} expected={ExpectedCount} — discarding warm-load",
            storedPaths.Count,
            expectedPaths.Count);
        return false;
    }

    /// <summary>
    /// Returns the cached snapshot without triggering a build. Used by
    /// diagnostic tools that must NOT cause implicit work.
    /// </summary>
    public IndexSnapshot? PeekCurrent() => _current;

    /// <summary>
    /// Drops the Tier 1 cached snapshot so the next <see cref="GetSnapshotAsync"/>
    /// call will stat-recheck every project and rebuild from scratch. Used by
    /// edit tools (e.g. <c>add_parameter</c>) after a successful apply so the
    /// fresh file content is surfaced on the next tool call.
    /// </summary>
    /// <param name="projectPath">
    /// Absolute path to the <c>.csproj</c> whose project was mutated. Currently
    /// recorded for the log line only — the rebuild itself is still a full
    /// solution rebuild per the Step 4 locked decision. Kept on the signature
    /// so a future partial-rebuild path does not reshape this contract.
    /// </param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <remarks>
    /// WHY: we clear the snapshot pointer AND reset the verified-clean
    /// timestamp AND the watcher hint so the task 10 fast-path cannot serve
    /// the pre-edit snapshot on the very next call. The non-negotiable
    /// validate-every-call fingerprint rule is preserved because
    /// <see cref="GetSnapshotAsync"/> still runs <see cref="FindStaleProjects"/>
    /// before returning any rebuilt snapshot.
    /// </remarks>
    public async Task InvalidateProjectAsync(string projectPath, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _logger.LogInformation(
                "Tier 1 invalidation requested for {Project} — dropping cached snapshot; next call will rebuild",
                projectPath);

            _current = null;
            Volatile.Write(ref _lastVerifiedCleanTicksUtc, DateTimeOffset.MinValue.UtcTicks);
            _watcher.ClearHint();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Best-effort one-time Tier 2 warm-load. Runs on the first cold build
    /// only (subsequent stale rebuilds reuse the state recorded here). All
    /// failures are swallowed and logged by <see cref="Tier2Cache"/>; this
    /// method never throws.
    /// </summary>
    private void TryLoadTier2()
    {
        if (_tier2Attempted)
        {
            return;
        }

        _tier2Attempted = true;

        var target = _options.SolutionPath ?? _options.ProjectPath;
        var databasePath = _tier2Cache.ResolveDatabasePath(target);
        Tier2DatabasePath = databasePath;
        if (databasePath is null)
        {
            return;
        }

        var snapshot = _tier2Cache.TryLoadMeta(databasePath);
        if (snapshot is null)
        {
            Tier2Loaded = false;
            Tier2LastLoadMs = null;
            return;
        }

        _tier2Snapshot = snapshot;
        Tier2Loaded = true;
        Tier2LastLoadMs = snapshot.LoadDuration.TotalMilliseconds;
        _logger.LogInformation(
            "Tier 2 warm-load succeeded: {ProjectCount} project fingerprints loaded in {Elapsed}ms",
            snapshot.ProjectFingerprints.Count,
            snapshot.LoadDuration.TotalMilliseconds);
    }

    /// <summary>
    /// Initialises the passive <see cref="WatcherManager"/> with the project
    /// directories of the just-built snapshot. Task 10. Skipped entirely when
    /// <see cref="IndexServiceOptions.WatcherEnabled"/> is <see langword="false"/>
    /// so no I/O is spent on a watcher the fast-path cannot consult.
    /// </summary>
    private void BootstrapWatcher(IndexSnapshot snapshot)
    {
        if (!_options.WatcherEnabled)
        {
            return;
        }

        var directories = snapshot.ProjectSnapshots.Values
            .Select(p => p.ProjectDirectory)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _watcher.Initialize(directories);
    }

    private static List<string> FindStaleProjects(IndexSnapshot cached)
    {
        var stale = new List<string>();
        foreach (var project in cached.ProjectSnapshots.Values)
        {
            var current = FingerprintBuilder.Build(project.ProjectDirectory);
            if (!project.Fingerprint.Matches(current))
            {
                stale.Add(project.ProjectPath);
            }
        }

        return stale;
    }
}
