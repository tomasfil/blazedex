using System.ComponentModel;
using System.Reflection;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Health-check and index-diagnostic tools.
/// </summary>
/// <remarks>
/// <see cref="GetIndexStatus"/> deliberately peeks the cache without
/// triggering a rebuild — it is the first call to make when something
/// looks wrong, and must never cause implicit work.
/// </remarks>
[McpServerToolType]
public sealed class DiagnosticsTools
{
    private readonly IndexService _indexService;
    private readonly IndexServiceOptions _options;
    private readonly WatcherManager _watcher;
    private readonly ILogger<DiagnosticsTools> _logger;

    public DiagnosticsTools(
        IndexService indexService,
        IndexServiceOptions options,
        WatcherManager watcher,
        ILogger<DiagnosticsTools> logger)
    {
        _indexService = indexService;
        _options = options;
        _watcher = watcher;
        _logger = logger;
    }

    [McpServerTool(Name = "ping")]
    [Description("Health-check tool. Returns \"pong\" to confirm the BlazeDex MCP server is reachable.")]
    public static string Ping() => "pong";

    [McpServerTool(Name = "get_index_status")]
    [Description(
        "Return the current state of the in-memory index without triggering a rebuild. " +
        "Call this first when a component query returns empty or unexpected results. " +
        "State is one of: 'green' (healthy snapshot), 'yellow' (snapshot with parse " +
        "errors), 'red' (snapshot with load errors), 'cold' (nothing built yet, no " +
        "build in flight), 'building' (cold build or rebuild currently in flight on " +
        "another concurrent tool call), 'error' (status read itself failed).")]
    public IndexStatusResponse GetIndexStatus()
    {
        // WHY: surface the configured target even when cold — solution mode wins over
        // project mode. Matches the resolution order in Bootstrap + IndexService.
        var configuredTarget = _options.SolutionPath ?? _options.ProjectPath;

        // WHY: read the running binary's version once per call so MCP clients can
        // detect server version skew without inspecting the executable. Sourced from
        // AssemblyInformationalVersionAttribute, which is auto-generated from the
        // <Version> element in the csproj at build time.
        var blazedexVersion = typeof(DiagnosticsTools).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        try
        {
            var snapshot = _indexService.PeekCurrent();
            if (snapshot is null)
            {
                // WHY: distinguish "nothing ever built, no build in flight" (cold)
                // from "build in flight right now" (building). The MCP SDK dispatches
                // tool calls concurrently — a status call racing a cold build would
                // otherwise report cold + projectCount:0 while another tool call is
                // mid-build on the same singleton IndexService. BuildInProgress is a
                // lock-free _gate probe (SemaphoreSlim.CurrentCount); the snapshot
                // is still null here, so row counts stay zero either way and the
                // "peek never triggers work" contract is preserved.
                var coldOrBuildingState = _indexService.BuildInProgress ? "building" : "cold";
                return new IndexStatusResponse(
                    State: coldOrBuildingState,
                    ProjectPath: configuredTarget,
                    ProjectCount: 0,
                    LastBuiltAtUtc: null,
                    LastBuildMs: null,
                    ComponentsIndexed: 0,
                    FingerprintSize: 0,
                    LoadErrors: [],
                    ParseErrors: [],
                    Error: null,
                    Tier2DbPath: _indexService.Tier2DatabasePath,
                    Tier2Loaded: _indexService.Tier2Loaded,
                    Tier2LastLoadMs: _indexService.Tier2LastLoadMs,
                    WatcherEnabled: _options.WatcherEnabled,
                    WatcherHealth: _watcher.Health.ToString().ToLowerInvariant(),
                    VerifiedCleanWindowMs: _options.VerifiedCleanWindowMs,
                    LastRebuildWasPartial: false,
                    LastRebuildProjectCount: 0,
                    BlazedexVersion: blazedexVersion);
            }

            var state = snapshot.LoadErrors.Length > 0
                ? "red"
                : snapshot.ParseErrors.Length > 0 ? "yellow" : "green";

            // WHY: top-level ProjectPath field on the snapshot is gone in task 03
            // — it now lives per-project. Surface SolutionPath when the workspace
            // was loaded via a .sln; otherwise fall back to the single project's
            // path (single-project fallback mode guarantees exactly one entry).
            var surfacedProjectPath = snapshot.SolutionPath
                ?? snapshot.ProjectSnapshots.Values.FirstOrDefault()?.ProjectPath
                ?? configuredTarget;

            return new IndexStatusResponse(
                State: state,
                ProjectPath: surfacedProjectPath,
                ProjectCount: snapshot.ProjectCount,
                LastBuiltAtUtc: snapshot.BuiltAtUtc.ToString("O"),
                LastBuildMs: snapshot.BuildDuration.TotalMilliseconds,
                ComponentsIndexed: snapshot.UsageCount,
                FingerprintSize: snapshot.FingerprintSize,
                LoadErrors: snapshot.LoadErrors,
                ParseErrors: snapshot.ParseErrors,
                Error: null,
                Tier2DbPath: _indexService.Tier2DatabasePath,
                Tier2Loaded: _indexService.Tier2Loaded,
                Tier2LastLoadMs: _indexService.Tier2LastLoadMs,
                WatcherEnabled: _options.WatcherEnabled,
                WatcherHealth: _watcher.Health.ToString().ToLowerInvariant(),
                VerifiedCleanWindowMs: _options.VerifiedCleanWindowMs,
                LastRebuildWasPartial: snapshot.LastRebuildWasPartial,
                LastRebuildProjectCount: snapshot.LastRebuildProjectCount,
                BlazedexVersion: blazedexVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "get_index_status failed");
            return new IndexStatusResponse(
                State: "error",
                ProjectPath: configuredTarget,
                ProjectCount: 0,
                LastBuiltAtUtc: null,
                LastBuildMs: null,
                ComponentsIndexed: 0,
                FingerprintSize: 0,
                LoadErrors: [],
                ParseErrors: [],
                Error: $"{ex.GetType().Name}: {ex.Message}",
                Tier2DbPath: _indexService.Tier2DatabasePath,
                Tier2Loaded: _indexService.Tier2Loaded,
                Tier2LastLoadMs: _indexService.Tier2LastLoadMs,
                WatcherEnabled: _options.WatcherEnabled,
                WatcherHealth: _watcher.Health.ToString().ToLowerInvariant(),
                VerifiedCleanWindowMs: _options.VerifiedCleanWindowMs,
                LastRebuildWasPartial: false,
                LastRebuildProjectCount: 0,
                BlazedexVersion: blazedexVersion);
        }
    }
}
