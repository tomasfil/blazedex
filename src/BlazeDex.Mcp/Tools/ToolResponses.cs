using BlazeDex.Mcp.Indexing;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Structured response shape for <c>find_component_usages</c>.
/// </summary>
public sealed record FindComponentUsagesResponse(
    string Query,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<ComponentUsageRow> Rows,
    string? Error);

/// <summary>
/// Structured response shape for <c>list_razor_components</c>.
/// </summary>
public sealed record ListRazorComponentsResponse(
    string? Glob,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<RazorComponentRow> Rows,
    string? Error);

/// <summary>
/// Structured response shape for <c>list_pages</c>.
/// </summary>
public sealed record ListPagesResponse(
    string? Glob,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<RazorPageRow> Rows,
    string? Error);

/// <summary>
/// Structured response shape for <c>find_handler_bindings</c>.
/// </summary>
public sealed record FindHandlerBindingsResponse(
    string Query,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<HandlerBindingRow> Rows,
    string? Error);

/// <summary>
/// Structured response shape for <c>get_component_api</c>.
/// </summary>
/// <param name="Query">The component query as supplied by the caller.</param>
/// <param name="Row">The resolved component API surface, or <see langword="null"/> when no component matched.</param>
/// <param name="Alternates">Other component FQNs that also matched the query when <paramref name="Row"/> is ambiguous.</param>
/// <param name="Error">Structured error message when the call failed; <see langword="null"/> on success.</param>
public sealed record GetComponentApiResponse(
    string Query,
    ComponentApiRow? Row,
    IReadOnlyList<string> Alternates,
    string? Error);

/// <summary>
/// Structured response shape for <c>get_index_status</c>.
/// </summary>
/// <remarks>
/// Task 07 additive fields (non-breaking):
/// <list type="bullet">
///   <item><description><see cref="Tier2DbPath"/> — absolute path to the Tier 2 SQLite file, or <see langword="null"/> when Tier 2 is unavailable.</description></item>
///   <item><description><see cref="Tier2Loaded"/> — whether the last warm-load attempt returned a usable snapshot.</description></item>
///   <item><description><see cref="Tier2LastLoadMs"/> — wall-clock ms of the last warm-load, or <see langword="null"/> when never attempted.</description></item>
/// </list>
/// Publishing-readiness additive field (non-breaking):
/// <list type="bullet">
///   <item><description><see cref="BlazedexVersion"/> — running binary version sourced from <see cref="System.Reflection.AssemblyInformationalVersionAttribute"/>; lets MCP clients detect server version skew without inspecting the executable.</description></item>
/// </list>
/// </remarks>
public sealed record IndexStatusResponse(
    string State,
    string? ProjectPath,
    int ProjectCount,
    string? LastBuiltAtUtc,
    double? LastBuildMs,
    int ComponentsIndexed,
    int FingerprintSize,
    IReadOnlyList<string> LoadErrors,
    IReadOnlyList<string> ParseErrors,
    string? Error,
    string? Tier2DbPath = null,
    bool Tier2Loaded = false,
    double? Tier2LastLoadMs = null,
    bool WatcherEnabled = false,
    string WatcherHealth = "disabled",
    int VerifiedCleanWindowMs = 0,
    bool LastRebuildWasPartial = false,
    int LastRebuildProjectCount = 0,
    string? BlazedexVersion = null);
