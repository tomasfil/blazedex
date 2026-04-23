using System.Collections.Immutable;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Opens a single shared <see cref="MSBuildWorkspace"/> for either a
/// solution (multi-project) or a single project, applies the two-stage
/// Razor-SDK filter, and returns the loaded projects + their compilations
/// as a <see cref="WorkspaceLoadResult"/>.
/// </summary>
/// <remarks>
/// A single shared workspace is critical: it unifies
/// <see cref="INamedTypeSymbol"/> identity across projects so cross-project
/// references (e.g. a <c>WidgetExample</c> client referencing
/// <c>WidgetExampleBase</c> in a sibling library) resolve correctly.
/// <para>
/// The two-stage Razor-SDK filter is documented in
/// <c>.claude/plans/step-4/task-01-multi-project-load.md</c>:
/// stage 1 reads the <c>.csproj</c> XML to cheaply pre-filter by SDK name;
/// stage 2 is the authoritative post-load check — the project must contain
/// at least one <c>.razor.g.cs</c> document or it is unloaded.
/// </para>
/// </remarks>
public sealed class WorkspaceLoader
{
    private static readonly ImmutableHashSet<string> RazorSdkNames = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "Microsoft.NET.Sdk.BlazorWebAssembly",
        "Microsoft.NET.Sdk.Razor",
        "Microsoft.NET.Sdk.Web");

    private readonly ILogger<WorkspaceLoader> _logger;

    public WorkspaceLoader(ILogger<WorkspaceLoader> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Loads the workspace described by <paramref name="options"/>. Caller
    /// owns the returned <see cref="MSBuildWorkspace"/> and must dispose it
    /// together with the result (<see cref="WorkspaceLoadResult.Workspace"/>).
    /// </summary>
    public async Task<WorkspaceLoadResult> LoadAsync(
        IndexServiceOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        var loadErrors = ImmutableArray.CreateBuilder<string>();

        var workspace = MSBuildWorkspace.Create();
        workspace.SkipUnrecognizedProjects = true;

        // WHY: attach BEFORE any OpenSolutionAsync / OpenProjectAsync call —
        // the workspace silently degrades otherwise. WorkspaceFailed event
        // handler is obsolete in Workspaces.MSBuild 5.3.0; use
        // RegisterWorkspaceFailedHandler.
        workspace.RegisterWorkspaceFailedHandler(args =>
        {
            var diag = args.Diagnostic;
            var line = $"{diag.Kind}: {diag.Message}";
            loadErrors.Add(line);
            _logger.LogWarning("Workspace diagnostic: {Diagnostic}", line);
        });

        try
        {
            if (!string.IsNullOrWhiteSpace(options.SolutionPath))
            {
                return await LoadSolutionAsync(workspace, options.SolutionPath, loadErrors, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(options.ProjectPath))
            {
                return await LoadSingleProjectAsync(workspace, options.ProjectPath, loadErrors, cancellationToken)
                    .ConfigureAwait(false);
            }

            loadErrors.Add("Neither BLAZEDEX_SOLUTION nor BLAZEDEX_PROJECT is set.");
            return new WorkspaceLoadResult(
                workspace,
                ImmutableArray<LoadedProject>.Empty,
                loadErrors.ToImmutable());
        }
        catch (OperationCanceledException)
        {
            workspace.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workspace load failed");
            loadErrors.Add($"Workspace load failed: {ex.GetType().Name}: {ex.Message}");
            return new WorkspaceLoadResult(
                workspace,
                ImmutableArray<LoadedProject>.Empty,
                loadErrors.ToImmutable());
        }
    }

    /// <summary>
    /// Cheap (50–200 ms) discovery of the project-set <see cref="LoadAsync"/>
    /// would retain — same solution-parse + Stage 1 Razor-SDK XML filter,
    /// without opening an <see cref="MSBuildWorkspace"/>. Used by
    /// <see cref="IndexService"/> to validate a Tier 2 warm-load against the
    /// live filesystem set so added or removed projects between runs invalidate
    /// the cached snapshot before it is promoted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only Stage 1 (csproj XML SDK pre-filter) is applied here — Stage 2
    /// (<c>.razor.g.cs</c> presence in the compilation) requires a full MSBuild
    /// load and is intentionally skipped. Stage 1 alone is sufficient for
    /// project-set discovery because the warm-load path independently
    /// re-validates each retained project's per-file fingerprint as the second
    /// gate; any Stage 1 false-positive is filtered out at fingerprint time.
    /// </para>
    /// <para>
    /// Solution mode parses the <c>.sln</c> via
    /// <see cref="SolutionFile.Parse(string)"/> and iterates
    /// <see cref="SolutionFile.ProjectsInOrder"/>, keeping only entries whose
    /// <see cref="ProjectInSolution.ProjectType"/> is
    /// <see cref="SolutionProjectType.KnownToBeMSBuildFormat"/> (i.e. real
    /// MSBuild .csproj — solution folders, web-deployment projects, and
    /// unknown types are dropped).
    /// </para>
    /// <para>
    /// All exception paths return an empty set — never throw. The caller
    /// treats an empty set as "cannot validate" and falls through to a cold
    /// rebuild.
    /// </para>
    /// </remarks>
    /// <param name="options">Caller's <see cref="IndexServiceOptions"/>.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    public Task<ImmutableHashSet<string>> DiscoverExpectedProjectPathsAsync(
        IndexServiceOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(options.SolutionPath))
            {
                return Task.FromResult(DiscoverFromSolution(options.SolutionPath, cancellationToken));
            }

            if (!string.IsNullOrWhiteSpace(options.ProjectPath))
            {
                var single = ImmutableHashSet.Create(
                    StringComparer.OrdinalIgnoreCase,
                    Path.GetFullPath(options.ProjectPath));
                return Task.FromResult(single);
            }

            return Task.FromResult(
                ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "DiscoverExpectedProjectPathsAsync failed; returning empty set");
            return Task.FromResult(
                ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));
        }
    }

    private ImmutableHashSet<string> DiscoverFromSolution(
        string solutionPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(solutionPath))
        {
            _logger.LogWarning(
                "DiscoverExpectedProjectPathsAsync: solution file not found {SolutionPath}",
                solutionPath);
            return ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
        }

        var solution = SolutionFile.Parse(Path.GetFullPath(solutionPath));
        var builder = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in solution.ProjectsInOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.ProjectType != SolutionProjectType.KnownToBeMSBuildFormat)
            {
                continue;
            }

            var absolutePath = Path.GetFullPath(entry.AbsolutePath);
            if (!absolutePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                // WHY: solution may reference .vbproj / .fsproj / .shproj which
                // SolutionFile reports as KnownToBeMSBuildFormat too; the Razor
                // index is C# only, so non-csproj entries are dropped before
                // the Stage 1 SDK XML probe even runs.
                continue;
            }

            if (!IsRazorSdkByXml(absolutePath))
            {
                continue;
            }

            builder.Add(absolutePath);
        }

        return builder.ToImmutable();
    }

    private async Task<WorkspaceLoadResult> LoadSolutionAsync(
        MSBuildWorkspace workspace,
        string solutionPath,
        ImmutableArray<string>.Builder loadErrors,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(solutionPath))
        {
            loadErrors.Add($"Solution file not found: {solutionPath}");
            return new WorkspaceLoadResult(
                workspace,
                ImmutableArray<LoadedProject>.Empty,
                loadErrors.ToImmutable());
        }

        _logger.LogInformation("Opening solution {SolutionPath}", solutionPath);
        var solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var stage1Matches = 0;
        var loaded = ImmutableArray.CreateBuilder<LoadedProject>();

        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var projectFilePath = project.FilePath;
            if (string.IsNullOrEmpty(projectFilePath))
            {
                continue;
            }

            if (IsRazorSdkByXml(projectFilePath))
            {
                stage1Matches++;
            }
            else
            {
                // Stage 1 skip — will be reconsidered below only if stage 1 yields 0 total.
                continue;
            }

            var accepted = await TryAcceptProjectAsync(project, projectFilePath, cancellationToken)
                .ConfigureAwait(false);
            if (accepted is not null)
            {
                loaded.Add(accepted);
            }
        }

        // WHY: fallback — if stage 1 found nothing at all (e.g. SDK inherited via
        // Directory.Build.props and not declared in individual csproj files), retry
        // every project and rely on stage 2 alone. Spec task-01 §SDK filter strategy.
        if (stage1Matches == 0)
        {
            _logger.LogWarning(
                "Stage 1 Razor-SDK pre-filter matched 0 projects; falling back to stage 2 only for {SolutionPath}",
                solutionPath);

            foreach (var project in solution.Projects)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var projectFilePath = project.FilePath;
                if (string.IsNullOrEmpty(projectFilePath))
                {
                    continue;
                }

                var accepted = await TryAcceptProjectAsync(project, projectFilePath, cancellationToken)
                    .ConfigureAwait(false);
                if (accepted is not null)
                {
                    loaded.Add(accepted);
                }
            }
        }

        _logger.LogInformation(
            "Solution load complete: {ProjectCount} Razor projects retained (stage1={Stage1})",
            loaded.Count,
            stage1Matches);

        return new WorkspaceLoadResult(workspace, loaded.ToImmutable(), loadErrors.ToImmutable());
    }

    /// <summary>
    /// Opens a fresh <see cref="MSBuildWorkspace"/> scoped to the explicit
    /// <paramref name="projectPaths"/> subset. Used by Phase 2 Batch 10
    /// partial-rebuild to reload only the projects inside the reverse-dep
    /// closure after drift. Each path is opened via
    /// <see cref="MSBuildWorkspace.OpenProjectAsync(string, IProgress{ProjectLoadProgress}?, CancellationToken)"/>
    /// so cross-project symbol identity holds within the returned workspace —
    /// a component type defined in one subset project and referenced from
    /// another still resolves to a single <see cref="INamedTypeSymbol"/>.
    /// Caller owns the returned <see cref="WorkspaceLoadResult"/> and must
    /// dispose it.
    /// </summary>
    /// <remarks>
    /// WHY: MSBuildWorkspace cannot hot-reload an existing load — the old
    /// workspace from the previous full build is disposed by the caller and
    /// this method returns a brand-new one scoped to the closure. The
    /// existing two-stage Razor-SDK filter is applied so non-Razor projects
    /// handed in by the caller (e.g. an infrastructure .csproj pulled into
    /// the closure) are silently dropped, matching the contract of
    /// <see cref="LoadAsync(IndexServiceOptions, CancellationToken)"/>.
    /// </remarks>
    public async Task<WorkspaceLoadResult> LoadProjectSubsetAsync(
        IEnumerable<string> projectPaths,
        IndexServiceOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projectPaths);
        ArgumentNullException.ThrowIfNull(options);

        var loadErrors = ImmutableArray.CreateBuilder<string>();

        var workspace = MSBuildWorkspace.Create();
        workspace.SkipUnrecognizedProjects = true;

        // WHY: attach BEFORE any OpenProjectAsync call — mirrors LoadAsync
        // to keep degradation behaviour identical between full and partial
        // rebuild paths.
        workspace.RegisterWorkspaceFailedHandler(args =>
        {
            var diag = args.Diagnostic;
            var line = $"{diag.Kind}: {diag.Message}";
            loadErrors.Add(line);
            _logger.LogWarning("Workspace diagnostic (subset): {Diagnostic}", line);
        });

        var loaded = ImmutableArray.CreateBuilder<LoadedProject>();

        try
        {
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPath in projectPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                // WHY: dedupe defensively — the caller may pass a HashSet OR
                // a list that happens to contain the same path twice after
                // normalization. MSBuildWorkspace.OpenProjectAsync would
                // throw on the second open for the same file path.
                var fullPath = Path.GetFullPath(rawPath);
                if (!seenPaths.Add(fullPath))
                {
                    continue;
                }

                if (!File.Exists(fullPath))
                {
                    loadErrors.Add($"Project file not found: {fullPath}");
                    continue;
                }

                _logger.LogInformation("Subset: opening project {ProjectPath}", fullPath);

                Project project;
                try
                {
                    project = await workspace
                        .OpenProjectAsync(fullPath, cancellationToken: cancellationToken)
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
                        "Subset: OpenProjectAsync failed for {ProjectPath}; skipping",
                        fullPath);
                    loadErrors.Add($"OpenProjectAsync failed for {fullPath}: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                var accepted = await TryAcceptProjectAsync(project, fullPath, cancellationToken)
                    .ConfigureAwait(false);
                if (accepted is not null)
                {
                    loaded.Add(accepted);
                }
            }

            _logger.LogInformation(
                "Subset load complete: {ProjectCount} Razor projects retained",
                loaded.Count);

            return new WorkspaceLoadResult(workspace, loaded.ToImmutable(), loadErrors.ToImmutable());
        }
        catch (OperationCanceledException)
        {
            workspace.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Subset workspace load failed");
            loadErrors.Add($"Subset workspace load failed: {ex.GetType().Name}: {ex.Message}");
            return new WorkspaceLoadResult(
                workspace,
                loaded.ToImmutable(),
                loadErrors.ToImmutable());
        }
    }

    private async Task<WorkspaceLoadResult> LoadSingleProjectAsync(
        MSBuildWorkspace workspace,
        string projectPath,
        ImmutableArray<string>.Builder loadErrors,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(projectPath))
        {
            loadErrors.Add($"Project file not found: {projectPath}");
            return new WorkspaceLoadResult(
                workspace,
                ImmutableArray<LoadedProject>.Empty,
                loadErrors.ToImmutable());
        }

        _logger.LogInformation("Opening project {ProjectPath}", projectPath);
        var project = await workspace.OpenProjectAsync(projectPath, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // WHY: single-project fallback mode preserves Step 2/3 behaviour — we do NOT
        // apply the stage-2 .razor.g.cs filter here. If the user explicitly points
        // BLAZEDEX_PROJECT at a non-Razor project the existing tool responses will
        // naturally return empty rows; that is the same contract Step 3 shipped.
        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))
            ?? throw new InvalidOperationException($"Cannot resolve directory for: {projectPath}");

        var loaded = ImmutableArray.Create(new LoadedProject(project, compilation, directory));
        return new WorkspaceLoadResult(workspace, loaded, loadErrors.ToImmutable());
    }

    private async Task<LoadedProject?> TryAcceptProjectAsync(
        Project project,
        string projectFilePath,
        CancellationToken cancellationToken)
    {
        Compilation? compilation;
        try
        {
            compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "GetCompilationAsync failed for {ProjectPath}; skipping",
                projectFilePath);
            return null;
        }

        if (compilation is null)
        {
            _logger.LogWarning("GetCompilationAsync returned null for {ProjectPath}; skipping", projectFilePath);
            return null;
        }

        // Stage 2 — authoritative filter: at least one Razor-generated syntax tree
        // MUST exist in the compilation. WHY: Razor source-generator outputs
        // materialise in Compilation.SyntaxTrees (in-memory, via MSBuildWorkspace
        // codegen), NOT in Project.Documents — checking Project.Documents always
        // yields false and rejects every project. The correct check is on the
        // compilation trees.
        var hasRazorGenerated = compilation.SyntaxTrees.Any(t =>
            t.FilePath.EndsWith(".razor.g.cs", StringComparison.OrdinalIgnoreCase)
            || t.FilePath.EndsWith("_razor.g.cs", StringComparison.OrdinalIgnoreCase)
            || t.FilePath.Contains("RazorSourceGenerator", StringComparison.OrdinalIgnoreCase));

        if (!hasRazorGenerated)
        {
            _logger.LogDebug(
                "Stage 2 filter: no Razor-generated syntax trees in compilation for {ProjectPath}; skipping",
                projectFilePath);
            return null;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath))
            ?? throw new InvalidOperationException($"Cannot resolve directory for: {projectFilePath}");

        return new LoadedProject(project, compilation, directory);
    }

    private bool IsRazorSdkByXml(string projectFilePath)
    {
        try
        {
            var doc = XDocument.Load(projectFilePath);
            var root = doc.Root;
            if (root is null)
            {
                return false;
            }

            // WHY: root-level Sdk="..." attribute — the common shape
            // (e.g. <Project Sdk="Microsoft.NET.Sdk.Razor">).
            var rootSdkAttr = root.Attribute("Sdk")?.Value;
            if (!string.IsNullOrEmpty(rootSdkAttr) && MatchesAnyRazorSdk(rootSdkAttr))
            {
                return true;
            }

            // WHY: child <Sdk Name="..."/> element form — used for multi-SDK projects.
            foreach (var sdkElement in root.Elements().Where(e => e.Name.LocalName == "Sdk"))
            {
                var name = sdkElement.Attribute("Name")?.Value;
                if (!string.IsNullOrEmpty(name) && MatchesAnyRazorSdk(name))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            // WHY: a malformed csproj must not abort the whole solution load. Stage 2
            // will still gate correctness — the worst case is a non-Razor project gets
            // opened and then discarded after GetCompilationAsync.
            _logger.LogDebug(
                ex,
                "Stage 1 XML pre-filter failed for {ProjectPath}; deferring to stage 2",
                projectFilePath);
            return false;
        }
    }

    private static bool MatchesAnyRazorSdk(string sdkValue)
    {
        // WHY: SDK attributes may carry a version suffix (e.g. "Microsoft.NET.Sdk.Razor/8.0.0").
        // Strip everything after the first '/' before matching.
        var slash = sdkValue.IndexOf('/');
        var bareName = slash < 0 ? sdkValue : sdkValue[..slash];
        return RazorSdkNames.Contains(bareName);
    }
}

/// <summary>
/// Result of a <see cref="WorkspaceLoader.LoadAsync"/> call. Owns the shared
/// <see cref="MSBuildWorkspace"/> — caller is responsible for disposing.
/// </summary>
public sealed record WorkspaceLoadResult(
    MSBuildWorkspace Workspace,
    ImmutableArray<LoadedProject> Projects,
    ImmutableArray<string> LoadErrors) : IDisposable
{
    public void Dispose() => Workspace.Dispose();
}

/// <summary>
/// A project retained by the Razor-SDK two-stage filter, together with its
/// frozen compilation snapshot and its absolute directory. Lifetime is scoped
/// to the enclosing <see cref="WorkspaceLoadResult"/>.
/// </summary>
public sealed record LoadedProject(
    Project Project,
    Compilation? Compilation,
    string ProjectDirectory);
