using System.Collections.Immutable;
using BlazeDex.Mcp.Freshness;

namespace BlazeDex.Mcp.Persistence;

/// <summary>
/// Result of a successful Tier 2 SQLite warm-load. Task 07 populates only
/// the meta + project + fingerprint slice; row tables (component_usage,
/// component_api, handler_binding, page, razor_component) are left to task
/// 08. The shape is intentionally plain POCOs so no Roslyn type leaks across
/// the persistence boundary.
/// </summary>
/// <param name="DatabasePath">
/// Absolute path to the SQLite file that was opened. Surfaced via
/// <c>get_index_status.tier2_db_path</c> for diagnostic tooling.
/// </param>
/// <param name="LoadDuration">
/// Wall-clock time the load path took — opening the connection, applying
/// schema DDL, reading meta rows, loading project + fingerprint rows.
/// Surfaced via <c>get_index_status.tier2_last_load_ms</c>.
/// </param>
/// <param name="ProjectFingerprints">
/// Per-project stat fingerprints reconstructed from the <c>fingerprint</c>
/// table. Keyed on the absolute, case-normalized <c>.csproj</c> path — the
/// same shape <see cref="Indexing.ProjectSnapshot.ProjectPath"/> uses.
/// </param>
public sealed record Tier2Snapshot(
    string DatabasePath,
    TimeSpan LoadDuration,
    ImmutableDictionary<string, Fingerprint> ProjectFingerprints);
