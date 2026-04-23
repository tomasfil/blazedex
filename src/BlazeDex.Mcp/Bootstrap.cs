using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp;

/// <summary>
/// Host bootstrap. Lives in a separate type so that <c>Program.cs</c> can call
/// <see cref="Microsoft.Build.Locator.MSBuildLocator.RegisterDefaults"/> BEFORE
/// the JIT resolves any <c>Microsoft.Build.*</c> / <c>Microsoft.CodeAnalysis.*</c>
/// assembly reference that this method body transitively touches.
/// </summary>
internal static class Bootstrap
{
    private const string ProjectPathEnvVar = "BLAZEDEX_PROJECT";
    private const string SolutionPathEnvVar = "BLAZEDEX_SOLUTION";
    private const string VerifiedCleanWindowEnvVar = "BLAZEDEX_VERIFIED_CLEAN_WINDOW_MS";
    private const string WatcherEnabledEnvVar = "BLAZEDEX_WATCHER";
    private const int DefaultVerifiedCleanWindowMs = 250;

    public static async Task RunAsync(string[] args)
    {
        // WHY: CreateEmptyApplicationBuilder avoids the default console logger that writes to
        // stdout and corrupts JSON-RPC framing on stdio transport. CreateApplicationBuilder
        // and CreateDefaultBuilder both wire such a sink.
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);

        // WHY: stdio reserves stdout for JSON-RPC. ALL logging must go to stderr.
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        // WHY: workspace target is runtime-configured via env vars — no default is baked
        // into the binary so the MCP stays host-agnostic. Missing values are surfaced as
        // structured error rows from tool calls, never at host startup (ping must still
        // work). BLAZEDEX_SOLUTION wins over BLAZEDEX_PROJECT when both are set — the
        // solution loader is the Step 4 default; BLAZEDEX_PROJECT is the Step 2/3 fallback.
        var solutionPath = Environment.GetEnvironmentVariable(SolutionPathEnvVar);
        var projectPath = Environment.GetEnvironmentVariable(ProjectPathEnvVar);

        // WHY: the host-level ILogger is not built yet; spin up a minimal
        // LoggerFactory that mirrors the stderr sink just so the env-var
        // parse warnings have a proper sink. Disposed inline once used.
        using var bootstrapLoggerFactory = LoggerFactory.Create(logging =>
        {
            logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        });
        var bootstrapLogger = bootstrapLoggerFactory.CreateLogger("BlazeDex.Mcp.Bootstrap");

        var verifiedCleanWindowMs = ResolveVerifiedCleanWindowMs(bootstrapLogger);
        var watcherEnabled = ResolveWatcherEnabled();
        builder.Services.AddSingleton(new IndexServiceOptions
        {
            SolutionPath = solutionPath,
            ProjectPath = projectPath,
            VerifiedCleanWindowMs = verifiedCleanWindowMs,
            WatcherEnabled = watcherEnabled,
        });

        builder.Services.AddSingleton<WorkspaceLoader>();
        builder.Services.AddSingleton<ProjectIndexer>();
        builder.Services.AddSingleton<Tier2Cache>();
        builder.Services.AddSingleton<WatcherManager>();
        builder.Services.AddSingleton<IndexService>();

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        await builder.Build().RunAsync();
    }

    private static int ResolveVerifiedCleanWindowMs(ILogger logger)
    {
        var raw = Environment.GetEnvironmentVariable(VerifiedCleanWindowEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultVerifiedCleanWindowMs;
        }

        if (!int.TryParse(raw, out var parsed))
        {
            logger.LogWarning(
                "Bootstrap: {Env}={Raw} is not an integer; falling back to default {Default}",
                VerifiedCleanWindowEnvVar,
                raw,
                DefaultVerifiedCleanWindowMs);
            return DefaultVerifiedCleanWindowMs;
        }

        if (parsed < 0)
        {
            logger.LogWarning(
                "Bootstrap: {Env}={Raw} is negative; clamping to 0 (fast-path disabled)",
                VerifiedCleanWindowEnvVar,
                raw);
            return 0;
        }

        return parsed;
    }

    private static bool ResolveWatcherEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(WatcherEnabledEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        // WHY: treat explicit 0/false (case-insensitive) as disabled.
        // Anything else — "1", "true", "on", typos — defaults to enabled
        // so a mis-set env var never silently kills fast-path perf.
        return !(raw.Equals("0", StringComparison.Ordinal)
            || raw.Equals("false", StringComparison.OrdinalIgnoreCase));
    }
}
