using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Persistence;
using BlazeDex.Mcp.Services;
using BlazeDex.Mcp.Tests.Helpers;
using FluentAssertions;
using Microsoft.Build.Locator;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazeDex.Mcp.Tests.Services;

/// <summary>
/// Regression tests for the Tier 2 warm-load race fix landed in publishing
/// readiness Batch 01. Each test isolates one of the four contract deltas:
/// <list type="number">
///   <item><description>Partial database (warm snapshot missing a project) must fall through to cold rebuild.</description></item>
///   <item><description>Solution gained a project since the last warm-load → fall through.</description></item>
///   <item><description>Solution lost a project since the last warm-load → fall through.</description></item>
///   <item><description>Cold-build write-back is awaited → all projects are durable in Tier 2 before return.</description></item>
/// </list>
/// </summary>
/// <remarks>
/// The four cases target the two private methods Batch 01 introduced on
/// <see cref="IndexService"/> — <c>ValidateLiveProjectSetAsync</c> and
/// <c>WriteSnapshotBackAsync</c> — reached via reflection. Going through the
/// public <c>GetSnapshotAsync</c> would require a real
/// <c>MSBuildWorkspace.OpenSolutionAsync</c> load on the cold-rebuild tail,
/// which is orders of magnitude slower and carries Razor-SDK resolution
/// failure modes that have nothing to do with the race fix under test. The
/// reflection hop pins the observable contract at the exact seam the race
/// fix added, keeping the suite fast and deterministic.
/// </remarks>
public sealed class IndexServiceRaceTests
{
    // WHY: IndexService wires WorkspaceLoader which references
    // Microsoft.Build.Construction.SolutionFile. JIT loads that assembly
    // reference on method entry, so MSBuildLocator.RegisterDefaults() must
    // run before any test method is JIT-compiled. A ModuleInitializer runs
    // exactly once when this test assembly's module is touched, which is
    // strictly before any [Fact] method body executes.
    [ModuleInitializer]
    internal static void InitMSBuildLocator()
    {
        if (!MSBuildLocator.IsRegistered)
        {
            MSBuildLocator.RegisterDefaults();
        }
    }

    [Fact]
    public async Task WarmLoad_PartialDatabase_FallsThroughToColdBuild()
    {
        using var fixture = RaceFixture.CreateWithProjects(3);
        var (tier2Snapshot, _) = fixture.BuildTier2SnapshotForProjectSubset(take: 1);
        var logger = new ListLogger<IndexService>();
        var indexService = fixture.BuildIndexService(logger);

        var result = await InvokeValidateLiveProjectSetAsync(indexService, tier2Snapshot);

        result.Should().BeFalse(
            "warm-load must fall through to cold build when Tier 2 holds fewer projects than the live solution");
        logger.Messages.Should().Contain(
            m => m.Contains("project-set drift", StringComparison.OrdinalIgnoreCase)
                && m.Contains("persisted=1", StringComparison.OrdinalIgnoreCase)
                && m.Contains("expected=3", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WarmLoad_SolutionGainedProject_FallsThroughToColdBuild()
    {
        using var fixture = RaceFixture.CreateWithProjects(4);
        var (tier2Snapshot, _) = fixture.BuildTier2SnapshotForProjectSubset(take: 3);
        var logger = new ListLogger<IndexService>();
        var indexService = fixture.BuildIndexService(logger);

        var result = await InvokeValidateLiveProjectSetAsync(indexService, tier2Snapshot);

        result.Should().BeFalse(
            "warm-load must fall through to cold build when the live solution has gained a project since the snapshot was persisted");
        logger.Messages.Should().Contain(
            m => m.Contains("project-set drift", StringComparison.OrdinalIgnoreCase)
                && m.Contains("persisted=3", StringComparison.OrdinalIgnoreCase)
                && m.Contains("expected=4", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WarmLoad_SolutionLostProject_FallsThroughToColdBuild()
    {
        using var fixture = RaceFixture.CreateWithProjects(2);
        var tier2Snapshot = fixture.BuildTier2SnapshotWithExtraPhantomProject();
        var logger = new ListLogger<IndexService>();
        var indexService = fixture.BuildIndexService(logger);

        var result = await InvokeValidateLiveProjectSetAsync(indexService, tier2Snapshot);

        result.Should().BeFalse(
            "warm-load must fall through to cold build when the live solution has lost a project since the snapshot was persisted");
        logger.Messages.Should().Contain(
            m => m.Contains("project-set drift", StringComparison.OrdinalIgnoreCase)
                && m.Contains("persisted=3", StringComparison.OrdinalIgnoreCase)
                && m.Contains("expected=2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ColdBuild_WriteBackAwaited_Tier2ContainsAllProjects()
    {
        using var fixture = RaceFixture.CreateWithProjects(3);
        var freshSnapshot = fixture.BuildFreshIndexSnapshotFromFixtureProjects();
        var databasePath = fixture.CreateTier2Database();
        var logger = new ListLogger<IndexService>();
        var indexService = fixture.BuildIndexService(logger);
        SetIndexServiceProperty(indexService, nameof(IndexService.Tier2DatabasePath), databasePath);

        await InvokeWriteSnapshotBackAsync(indexService, databasePath, freshSnapshot);

        var reloaded = fixture.Tier2Cache.TryLoadMeta(databasePath);
        reloaded.Should().NotBeNull("Tier 2 must open cleanly after the awaited write-back completes");
        reloaded!.ProjectFingerprints.Keys.Should().BeEquivalentTo(
            freshSnapshot.ProjectSnapshots.Keys,
            "every project in the cold-build snapshot must be durable in Tier 2 the moment GetSnapshotAsync would return — the race fix requires the write-back to be awaited, not fire-and-forget");

        var rehydrated = fixture.Tier2Cache.ReadProjectSnapshots(
            databasePath,
            freshSnapshot.ProjectSnapshots.Keys.ToArray(),
            CancellationToken.None);
        rehydrated.Should().NotBeNull();
        rehydrated!.Should().HaveCount(freshSnapshot.ProjectSnapshots.Count);
    }

    private static async Task<bool> InvokeValidateLiveProjectSetAsync(
        IndexService indexService,
        Tier2Snapshot tier2Snapshot)
    {
        var method = typeof(IndexService).GetMethod(
            "ValidateLiveProjectSetAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "IndexService.ValidateLiveProjectSetAsync not found — Batch 01 contract broken.");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var taskObj = method.Invoke(indexService, new object[] { tier2Snapshot, cts.Token })
            ?? throw new InvalidOperationException(
                "ValidateLiveProjectSetAsync returned null — expected Task<bool>.");
        return await (Task<bool>)taskObj;
    }

    private static async Task InvokeWriteSnapshotBackAsync(
        IndexService indexService,
        string databasePath,
        IndexSnapshot snapshot)
    {
        var method = typeof(IndexService).GetMethod(
            "WriteSnapshotBackAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "IndexService.WriteSnapshotBackAsync not found — Batch 01 contract broken.");

        var taskObj = method.Invoke(indexService, new object[] { databasePath, snapshot })
            ?? throw new InvalidOperationException(
                "WriteSnapshotBackAsync returned null — expected Task.");
        await (Task)taskObj;
    }

    private static void SetIndexServiceProperty(IndexService indexService, string name, object? value)
    {
        var prop = typeof(IndexService).GetProperty(
            name,
            BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"IndexService.{name} not found.");
        prop.SetValue(indexService, value);
    }

    /// <summary>
    /// Captures every <see cref="ILogger.Log{TState}"/> call into an in-memory
    /// list so tests can assert on structured log output without coupling to
    /// Microsoft.Extensions.Logging.Abstractions-level sinks.
    /// </summary>
    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    /// <summary>
    /// Builds a disposable per-test filesystem fixture with <c>N</c> fake
    /// Razor-SDK <c>.csproj</c> files and a minimal <c>.sln</c> that references
    /// every one of them. The fixture owns the <see cref="Tier2Cache"/> and a
    /// unique temp root so parallel test runs never collide.
    /// </summary>
    /// <remarks>
    /// The csproj files carry only the bare Sdk attribute
    /// (<c>Microsoft.NET.Sdk.Razor</c>) — that is the sole thing
    /// <see cref="WorkspaceLoader.DiscoverExpectedProjectPathsAsync"/>
    /// inspects during Stage 1, and it never hands the csproj to MSBuild.
    /// <see cref="Microsoft.Build.Construction.SolutionFile.Parse(string)"/>
    /// likewise does not build the solution; it only tokenizes the .sln text.
    /// </remarks>
    private sealed class RaceFixture : IDisposable
    {
        private const string RazorSdkCsprojContent = "<Project Sdk=\"Microsoft.NET.Sdk.Razor\" />";

        private const string CSharpProjectTypeGuid = "{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}";

        public string RootDirectory { get; }

        public string SolutionPath { get; }

        public ImmutableArray<string> ProjectPaths { get; }

        public Tier2Cache Tier2Cache { get; }

        private readonly WorkspaceLoader _workspaceLoader;
        private readonly ProjectIndexer _projectIndexer;

        private RaceFixture(
            string rootDirectory,
            string solutionPath,
            ImmutableArray<string> projectPaths,
            Tier2Cache tier2Cache,
            WorkspaceLoader workspaceLoader,
            ProjectIndexer projectIndexer)
        {
            RootDirectory = rootDirectory;
            SolutionPath = solutionPath;
            ProjectPaths = projectPaths;
            Tier2Cache = tier2Cache;
            _workspaceLoader = workspaceLoader;
            _projectIndexer = projectIndexer;
        }

        public static RaceFixture CreateWithProjects(int projectCount)
        {
            var rootDirectory = Path.Combine(
                Path.GetTempPath(),
                "BlazeDexRaceTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rootDirectory);

            var projectPathsBuilder = ImmutableArray.CreateBuilder<string>(projectCount);
            for (var i = 0; i < projectCount; i++)
            {
                var projectName = $"Proj{i}";
                var projectDirectory = Path.Combine(rootDirectory, projectName);
                Directory.CreateDirectory(projectDirectory);
                var projectPath = Path.Combine(projectDirectory, $"{projectName}.csproj");
                File.WriteAllText(projectPath, RazorSdkCsprojContent);
                projectPathsBuilder.Add(Path.GetFullPath(projectPath));
            }

            var projectPaths = projectPathsBuilder.ToImmutable();

            var solutionPath = Path.Combine(rootDirectory, "RaceFixture.sln");
            File.WriteAllText(solutionPath, BuildSolutionFileContent(rootDirectory, projectPaths));

            var tier2Cache = new Tier2Cache(NullLogger<Tier2Cache>.Instance);
            var workspaceLoader = new WorkspaceLoader(NullLogger<WorkspaceLoader>.Instance);
            var projectIndexer = new ProjectIndexer(workspaceLoader, NullLogger<ProjectIndexer>.Instance);

            return new RaceFixture(
                rootDirectory,
                solutionPath,
                projectPaths,
                tier2Cache,
                workspaceLoader,
                projectIndexer);
        }

        public IndexService BuildIndexService(ILogger<IndexService> logger)
        {
            var options = new IndexServiceOptions
            {
                SolutionPath = SolutionPath,
                WatcherEnabled = false,
                VerifiedCleanWindowMs = 0,
            };

            var watcher = new WatcherManager(NullLogger<WatcherManager>.Instance);
            return new IndexService(
                _projectIndexer,
                options,
                Tier2Cache,
                watcher,
                _workspaceLoader,
                logger);
        }

        /// <summary>
        /// Builds a <see cref="Tier2Snapshot"/> whose <c>ProjectFingerprints</c>
        /// dictionary contains the first <paramref name="take"/> project paths
        /// from the fixture. Each entry points at <see cref="Fingerprint.Empty"/>
        /// — the validator only inspects the key set, not the fingerprint
        /// contents, so empty values keep the arrange step cheap and free of
        /// real filesystem reads.
        /// </summary>
        public (Tier2Snapshot Snapshot, ImmutableArray<string> IncludedPaths) BuildTier2SnapshotForProjectSubset(int take)
        {
            var includedPaths = ProjectPaths.Take(take).ToImmutableArray();
            var fingerprints = ImmutableDictionary.CreateBuilder<string, Fingerprint>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var path in includedPaths)
            {
                fingerprints[path] = Fingerprint.Empty;
            }

            var snapshot = new Tier2Snapshot(
                DatabasePath: Path.Combine(RootDirectory, "unused.db"),
                LoadDuration: TimeSpan.Zero,
                ProjectFingerprints: fingerprints.ToImmutable());

            return (snapshot, includedPaths);
        }

        /// <summary>
        /// Builds a <see cref="Tier2Snapshot"/> containing every live fixture
        /// project plus one phantom path that does not exist on disk. Models the
        /// "solution lost a project" scenario: the persisted set is a strict
        /// superset of the live set, so <c>SetEquals</c> returns false.
        /// </summary>
        public Tier2Snapshot BuildTier2SnapshotWithExtraPhantomProject()
        {
            var fingerprints = ImmutableDictionary.CreateBuilder<string, Fingerprint>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var path in ProjectPaths)
            {
                fingerprints[path] = Fingerprint.Empty;
            }

            var phantomPath = Path.Combine(RootDirectory, "PhantomRemoved", "PhantomRemoved.csproj");
            fingerprints[Path.GetFullPath(phantomPath)] = Fingerprint.Empty;

            return new Tier2Snapshot(
                DatabasePath: Path.Combine(RootDirectory, "unused.db"),
                LoadDuration: TimeSpan.Zero,
                ProjectFingerprints: fingerprints.ToImmutable());
        }

        /// <summary>
        /// Opens (or creates) a scratch Tier 2 SQLite database under the
        /// fixture root so the cold-build write-back test can assert round-trip
        /// persistence without reaching into <c>%LOCALAPPDATA%</c>.
        /// </summary>
        public string CreateTier2Database()
        {
            var databasePath = Path.Combine(RootDirectory, "race-fixture.db");
            var bootstrap = Tier2Cache.TryLoadMeta(databasePath);
            bootstrap.Should().NotBeNull("Tier 2 schema bootstrap must succeed on a fresh file");
            return databasePath;
        }

        /// <summary>
        /// Synthesises an <see cref="IndexSnapshot"/> that mirrors what a real
        /// cold build of this fixture would produce: one
        /// <see cref="ProjectSnapshot"/> per fixture csproj, no Layer 2 rows.
        /// Good enough for write-back verification — the SQLite path exercises
        /// the same per-project loop as the production cold-build code path.
        /// </summary>
        public IndexSnapshot BuildFreshIndexSnapshotFromFixtureProjects()
        {
            var projects = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var path in ProjectPaths)
            {
                projects[path] = SnapshotFactory.EmptyProject(path);
            }

            var empty = SnapshotFactory.EmptySnapshot();
            return empty with
            {
                SolutionPath = SolutionPath,
                ProjectSnapshots = projects.ToImmutable(),
                ProjectCount = projects.Count,
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDirectory))
                {
                    Directory.Delete(RootDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
                // WHY: SQLite can hold a file handle briefly after Dispose on
                // some Windows configurations; a best-effort cleanup is enough
                // because the temp root is uniquely namespaced per test run
                // and the OS will reap %TEMP% eventually.
            }
            catch (UnauthorizedAccessException)
            {
                // WHY: same rationale as IOException — never fail a test run
                // because of a transient cleanup error on Windows.
            }
        }

        private static string BuildSolutionFileContent(string rootDirectory, ImmutableArray<string> projectPaths)
        {
            var writer = new System.Text.StringBuilder();
            writer.AppendLine();
            writer.AppendLine("Microsoft Visual Studio Solution File, Format Version 12.00");
            writer.AppendLine("# Visual Studio Version 17");

            foreach (var projectPath in projectPaths)
            {
                var name = Path.GetFileNameWithoutExtension(projectPath);
                var relative = Path.GetRelativePath(rootDirectory, projectPath).Replace('/', '\\');
                var projectGuid = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
                writer.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "Project(\"{0}\") = \"{1}\", \"{2}\", \"{3}\"",
                    CSharpProjectTypeGuid,
                    name,
                    relative,
                    projectGuid));
                writer.AppendLine("EndProject");
            }

            writer.AppendLine("Global");
            writer.AppendLine("\tGlobalSection(SolutionConfigurationPlatforms) = preSolution");
            writer.AppendLine("\t\tDebug|Any CPU = Debug|Any CPU");
            writer.AppendLine("\t\tRelease|Any CPU = Release|Any CPU");
            writer.AppendLine("\tEndGlobalSection");
            writer.AppendLine("EndGlobal");
            return writer.ToString();
        }
    }
}
