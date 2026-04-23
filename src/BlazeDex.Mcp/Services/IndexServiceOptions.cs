namespace BlazeDex.Mcp.Services;

/// <summary>
/// Runtime configuration for the index workspace. Hybrid shape:
/// either a solution path (multi-project mode) or a single project path
/// (Step 2/3 fallback). Both are resolved from environment variables by
/// <see cref="Bootstrap"/> — no default is baked into the binary.
/// </summary>
/// <remarks>
/// Resolution order at load time:
/// <list type="number">
///   <item><description><c>BLAZEDEX_SOLUTION</c> → <see cref="SolutionPath"/> → multi-project load via <c>MSBuildWorkspace.OpenSolutionAsync</c> with two-stage Razor-SDK filter.</description></item>
///   <item><description><c>BLAZEDEX_PROJECT</c> → <see cref="ProjectPath"/> → single-project load via <c>MSBuildWorkspace.OpenProjectAsync</c> (unchanged Step 2/3 behaviour).</description></item>
/// </list>
/// If both are set, <see cref="SolutionPath"/> wins.
/// </remarks>
public sealed class IndexServiceOptions
{
    /// <summary>
    /// Absolute path to a <c>.sln</c> / <c>.slnx</c> file. When non-null
    /// the workspace loads every project in the solution and filters to
    /// Razor-SDK ones via the two-stage filter in <c>WorkspaceLoader</c>.
    /// </summary>
    public string? SolutionPath { get; init; }

    /// <summary>
    /// Absolute path to a single <c>.csproj</c>. Used as the fallback when
    /// <see cref="SolutionPath"/> is not set. Preserves the Step 2/3 smoke
    /// test contract.
    /// </summary>
    public string? ProjectPath { get; init; }

    /// <summary>
    /// Task 10 fast-path latency window (milliseconds). While the
    /// watcher has no pending hint AND the last stat-clean occurred
    /// within this window, <see cref="IndexService"/> serves the cached
    /// snapshot without re-running the fingerprint check. Correctness
    /// is bounded by the window — any event dropped by
    /// <see cref="FileSystemWatcher"/> (SMB, WSL bridge, save-bursts,
    /// overflow) is masked for at most this duration before the stat
    /// check takes over. <c>0</c> disables the fast-path entirely.
    /// </summary>
    public int VerifiedCleanWindowMs { get; init; } = 250;

    /// <summary>
    /// Task 10 watcher master switch. When <see langword="false"/> the
    /// <see cref="WatcherManager"/> is never initialised and the
    /// fast-path short-circuits to "always stat-check" (Step 3 behaviour).
    /// Toggled via <c>BLAZEDEX_WATCHER</c>.
    /// </summary>
    public bool WatcherEnabled { get; init; } = true;
}
