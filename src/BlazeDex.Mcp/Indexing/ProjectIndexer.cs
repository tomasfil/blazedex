using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// Delegates workspace loading to <see cref="WorkspaceLoader"/> (either a
/// whole solution or a single project), walks each project's Razor-generated
/// syntax trees, and assembles the two-layer <see cref="IndexSnapshot"/>
/// (per-project Layer 1 + folded Layer 2 union arrays).
/// </summary>
/// <remarks>
/// POCOs are extracted inside the workspace lifetime; no Roslyn object
/// escapes this class (CLAUDE.md Gotchas §"Never cache Roslyn objects").
/// Cross-project dedupe runs over Layer 1 <see cref="ProjectSnapshot"/>
/// contributions so the same component type appearing in two projects is
/// surfaced exactly once in the Layer 2 union arrays.
/// </remarks>
public sealed class ProjectIndexer
{
    private readonly WorkspaceLoader _workspaceLoader;
    private readonly ILogger<ProjectIndexer> _logger;

    public ProjectIndexer(WorkspaceLoader workspaceLoader, ILogger<ProjectIndexer> logger)
    {
        _workspaceLoader = workspaceLoader;
        _logger = logger;
    }

    public async Task<IndexSnapshot> BuildAsync(
        IndexServiceOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        var primaryPath = options.SolutionPath ?? options.ProjectPath;
        if (string.IsNullOrWhiteSpace(primaryPath))
        {
            throw new InvalidOperationException(
                "Neither BLAZEDEX_SOLUTION nor BLAZEDEX_PROJECT is set.");
        }

        _logger.LogInformation("Building index for {PrimaryPath}", primaryPath);
        var sw = Stopwatch.StartNew();

        var solutionLoadErrors = ImmutableArray.CreateBuilder<string>();

        // WHY: cross-project dedupe sets span every project in the load. The
        // MSBuildWorkspace unifies INamedTypeSymbol identity across projects
        // that share a referenced library, so a component must be emitted into
        // Layer 2 exactly once even when it naturally surfaces in multiple
        // per-project walks.
        var seenComponentApiFqns = new HashSet<string>(StringComparer.Ordinal);
        var seenPageFqns = new HashSet<string>(StringComparer.Ordinal);
        var seenComponentFqns = new HashSet<string>(StringComparer.Ordinal);
        var coveredRazorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var loadResult = await _workspaceLoader.LoadAsync(options, cancellationToken).ConfigureAwait(false);
        foreach (var line in loadResult.LoadErrors)
        {
            solutionLoadErrors.Add(line);
        }

        var projectSnapshots = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var loaded in loadResult.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var projectSnapshot = await BuildProjectSnapshotAsync(
                loaded,
                seenComponentFqns,
                seenPageFqns,
                seenComponentApiFqns,
                coveredRazorPaths,
                cancellationToken).ConfigureAwait(false);

            if (projectSnapshot is null)
            {
                continue;
            }

            // WHY: dedupe by normalized project path — two LoadedProject entries
            // for the same .csproj would collide on the dictionary key and
            // ArgumentException. MSBuildWorkspace does not emit duplicates today
            // but the guard keeps the contract explicit.
            projectSnapshots[projectSnapshot.ProjectPath] = projectSnapshot;
        }

        // WHY: single-project fallback with zero accepted projects still needs
        // a deterministic per-project fingerprint entry so IsStillFresh has
        // something to iterate. Emit an empty ProjectSnapshot covering the
        // configured target directory — behaviour mirrors Step 3 where a
        // misconfigured target produces empty rows, not an exception.
        if (projectSnapshots.Count == 0)
        {
            var fallbackDirectory = Path.GetDirectoryName(Path.GetFullPath(primaryPath))
                ?? throw new InvalidOperationException($"Cannot resolve directory for: {primaryPath}");
            var fallbackKey = NormalizeProjectPath(primaryPath);
            projectSnapshots[fallbackKey] = new ProjectSnapshot(
                ProjectPath: fallbackKey,
                ProjectDirectory: fallbackDirectory,
                Fingerprint: FingerprintBuilder.Build(fallbackDirectory),
                ComponentUsages: ImmutableArray<ComponentUsageRow>.Empty,
                RazorComponents: ImmutableArray<RazorComponentRow>.Empty,
                RazorPages: ImmutableArray<RazorPageRow>.Empty,
                HandlerBindings: ImmutableArray<HandlerBindingRow>.Empty,
                ComponentApis: ImmutableArray<ComponentApiRow>.Empty,
                RenderFragmentDefs: ImmutableArray<ComponentFragmentRow>.Empty,
                RenderFragmentUsages: ImmutableArray<RenderFragmentUsageRow>.Empty,
                CascadingProviders: ImmutableArray<CascadingValueProviderRow>.Empty,
                CascadingConsumers: ImmutableArray<CascadingValueConsumerRow>.Empty,
                AttributeBindings: ImmutableArray<ComponentAttributeBindingRow>.Empty,
                RenderModes: ImmutableArray<RenderModeRow>.Empty,
                NavLinkUsages: ImmutableArray<NavLinkUsageRow>.Empty,
                NavigateToCalls: ImmutableArray<NavigateToCallRow>.Empty,
                AnchorHrefs: ImmutableArray<AnchorHrefRow>.Empty,
                LoadErrors: ImmutableArray<string>.Empty,
                ParseErrors: ImmutableArray<string>.Empty);
        }

        var projectSnapshotMap = projectSnapshots.ToImmutable();

        // WHY: orphan emission must run AFTER every project has contributed its
        // recovered razor paths — a .razor file "belongs" to whichever project's
        // fingerprint lists it, and may be covered by any project's walker.
        // Emit orphans by appending to the dictionary's owning project snapshot
        // so Layer 1 stays authoritative; Layer 2 is folded below.
        projectSnapshotMap = AppendOrphanRazorComponents(projectSnapshotMap, coveredRazorPaths);

        // Fold Layer 1 → Layer 2 union arrays.
        var usages = ImmutableArray.CreateBuilder<ComponentUsageRow>();
        var components = ImmutableArray.CreateBuilder<RazorComponentRow>();
        var pages = ImmutableArray.CreateBuilder<RazorPageRow>();
        var bindings = ImmutableArray.CreateBuilder<HandlerBindingRow>();
        var componentApis = ImmutableArray.CreateBuilder<ComponentApiRow>();
        var renderFragmentDefs = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
        var renderFragmentUsagesAll = ImmutableArray.CreateBuilder<RenderFragmentUsageRow>();
        var cascadingProvidersAll = ImmutableArray.CreateBuilder<CascadingValueProviderRow>();
        var cascadingConsumersAll = ImmutableArray.CreateBuilder<CascadingValueConsumerRow>();
        var attributeBindingsAll = ImmutableArray.CreateBuilder<ComponentAttributeBindingRow>();
        var renderModesAll = ImmutableArray.CreateBuilder<RenderModeRow>();
        var navLinkUsagesAll = ImmutableArray.CreateBuilder<NavLinkUsageRow>();
        var navigateToCallsAll = ImmutableArray.CreateBuilder<NavigateToCallRow>();
        var anchorHrefsAll = ImmutableArray.CreateBuilder<AnchorHrefRow>();
        var parseErrors = ImmutableArray.CreateBuilder<string>();
        var loadErrors = ImmutableArray.CreateBuilder<string>();
        loadErrors.AddRange(solutionLoadErrors);

        foreach (var projectSnapshot in projectSnapshotMap.Values)
        {
            usages.AddRange(projectSnapshot.ComponentUsages);
            components.AddRange(projectSnapshot.RazorComponents);
            pages.AddRange(projectSnapshot.RazorPages);
            bindings.AddRange(projectSnapshot.HandlerBindings);
            componentApis.AddRange(projectSnapshot.ComponentApis);
            if (!projectSnapshot.RenderFragmentDefs.IsDefaultOrEmpty)
            {
                renderFragmentDefs.AddRange(projectSnapshot.RenderFragmentDefs);
            }
            if (!projectSnapshot.RenderFragmentUsages.IsDefaultOrEmpty)
            {
                renderFragmentUsagesAll.AddRange(projectSnapshot.RenderFragmentUsages);
            }
            if (!projectSnapshot.CascadingProviders.IsDefaultOrEmpty)
            {
                cascadingProvidersAll.AddRange(projectSnapshot.CascadingProviders);
            }
            if (!projectSnapshot.CascadingConsumers.IsDefaultOrEmpty)
            {
                cascadingConsumersAll.AddRange(projectSnapshot.CascadingConsumers);
            }
            if (!projectSnapshot.AttributeBindings.IsDefaultOrEmpty)
            {
                attributeBindingsAll.AddRange(projectSnapshot.AttributeBindings);
            }
            if (!projectSnapshot.RenderModes.IsDefaultOrEmpty)
            {
                renderModesAll.AddRange(projectSnapshot.RenderModes);
            }
            if (!projectSnapshot.NavLinkUsages.IsDefaultOrEmpty)
            {
                navLinkUsagesAll.AddRange(projectSnapshot.NavLinkUsages);
            }
            if (!projectSnapshot.NavigateToCalls.IsDefaultOrEmpty)
            {
                navigateToCallsAll.AddRange(projectSnapshot.NavigateToCalls);
            }
            if (!projectSnapshot.AnchorHrefs.IsDefaultOrEmpty)
            {
                anchorHrefsAll.AddRange(projectSnapshot.AnchorHrefs);
            }
            parseErrors.AddRange(projectSnapshot.ParseErrors);
            loadErrors.AddRange(projectSnapshot.LoadErrors);
        }

        // WHY: build the dep graph from LoadedProjects (not ProjectSnapshots)
        // because Roslyn's Project.ProjectReferences is the authoritative edge
        // source. The graph stores only normalized path strings, so no Roslyn
        // object leaks into the IndexSnapshot that outlives the workspace.
        // Fully qualified to disambiguate from Microsoft.CodeAnalysis.ProjectDependencyGraph.
        var dependencyGraph = BlazeDex.Mcp.Services.ProjectDependencyGraph.Build(loadResult.Projects);

        sw.Stop();
        _logger.LogInformation(
            "Index built in {Elapsed}ms — {ProjectCount} projects, {UsageCount} usages, {ComponentCount} components, {PageCount} pages, {BindingCount} bindings, {ApiCount} component APIs, {LoadErrors} load errors, {ParseErrors} parse errors",
            sw.ElapsedMilliseconds,
            projectSnapshotMap.Count,
            usages.Count,
            components.Count,
            pages.Count,
            bindings.Count,
            componentApis.Count,
            loadErrors.Count,
            parseErrors.Count);

        return new IndexSnapshot(
            SolutionPath: options.SolutionPath,
            ProjectSnapshots: projectSnapshotMap,
            DependencyGraph: dependencyGraph,
            ProjectCount: projectSnapshotMap.Count,
            BuiltAtUtc: DateTime.UtcNow,
            BuildDuration: sw.Elapsed,
            ComponentUsages: usages.ToImmutable(),
            RazorComponents: components.ToImmutable(),
            RazorPages: pages.ToImmutable(),
            HandlerBindings: bindings.ToImmutable(),
            ComponentApis: componentApis.ToImmutable(),
            LoadErrors: loadErrors.ToImmutable(),
            ParseErrors: parseErrors.ToImmutable())
        {
            RenderFragmentDefs = renderFragmentDefs.ToImmutable(),
            RenderFragmentUsages = renderFragmentUsagesAll.ToImmutable(),
            CascadingProviders = cascadingProvidersAll.ToImmutable(),
            CascadingConsumers = cascadingConsumersAll.ToImmutable(),
            AttributeBindings = attributeBindingsAll.ToImmutable(),
            RenderModes = DeduplicateRenderModes(renderModesAll),
            NavLinkUsages = navLinkUsagesAll.ToImmutable(),
            NavigateToCalls = navigateToCallsAll.ToImmutable(),
            AnchorHrefs = anchorHrefsAll.ToImmutable(),
            LastRebuildWasPartial = false,
            LastRebuildProjectCount = projectSnapshotMap.Count,
        };
    }

    /// <summary>
    /// Phase 2 Batch 10 E2 partial-rebuild entry point. Reuses every
    /// <see cref="ProjectSnapshot"/> from <paramref name="previousSnapshot"/>
    /// whose path is NOT in <paramref name="projectsToRebuild"/>, opens a
    /// fresh subset workspace for the rebuild set, walks those projects,
    /// and merges the two halves into a new <see cref="IndexSnapshot"/>.
    /// </summary>
    /// <remarks>
    /// WHY: the reused <see cref="ProjectSnapshot"/> entries carry their
    /// existing Layer 1 row arrays AND their stat fingerprints unchanged
    /// through to the assembled snapshot — <see cref="IndexService"/> still
    /// validates the merged snapshot via <c>FindStaleProjects</c> before
    /// serving, so the non-negotiable validate-every-call freshness rule is
    /// preserved end-to-end.
    /// <para>
    /// WHY: the cross-project dedupe sets (<c>seenComponentFqns</c>, etc.)
    /// are pre-seeded from the reused project snapshots so a component
    /// defined in a reused project cannot be duplicated by a rebuild-subset
    /// walker that happens to see the same <see cref="INamedTypeSymbol"/>
    /// through its own compilation's metadata references.
    /// </para>
    /// <para>
    /// WHY: the previous <see cref="IndexSnapshot.DependencyGraph"/> is
    /// carried over unchanged. A true rebuild of the graph requires the
    /// full solution workspace, which partial rebuild deliberately avoids.
    /// A csproj ProjectReference edit would change the graph, but that is
    /// rare enough and the 80% threshold fallback ensures pathological
    /// drift patterns always land on a full rebuild that re-graphs.
    /// </para>
    /// </remarks>
    public async Task<IndexSnapshot> BuildPartialAsync(
        IndexServiceOptions options,
        IndexSnapshot previousSnapshot,
        IReadOnlySet<string> projectsToRebuild,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(previousSnapshot);
        ArgumentNullException.ThrowIfNull(projectsToRebuild);

        _logger.LogInformation(
            "Partial rebuild: {RebuildCount} of {TotalCount} projects",
            projectsToRebuild.Count,
            previousSnapshot.ProjectSnapshots.Count);
        var sw = Stopwatch.StartNew();

        // WHY: split previous snapshots into rebuild/reuse halves using the
        // path-normalized key that both the dependency graph closure and the
        // ProjectSnapshot key already share.
        var toReuse = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
        var rebuildTargets = new List<string>();
        foreach (var (key, snapshot) in previousSnapshot.ProjectSnapshots)
        {
            if (projectsToRebuild.Contains(key))
            {
                rebuildTargets.Add(key);
            }
            else
            {
                toReuse[key] = snapshot;
            }
        }

        // WHY: seed cross-project dedupe sets + covered razor paths from
        // reused projects so the rebuild walkers skip any row whose FQN /
        // razor file was already emitted by a reused project snapshot.
        var seenComponentApiFqns = new HashSet<string>(StringComparer.Ordinal);
        var seenPageFqns = new HashSet<string>(StringComparer.Ordinal);
        var seenComponentFqns = new HashSet<string>(StringComparer.Ordinal);
        var coveredRazorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reused in toReuse.Values)
        {
            foreach (var row in reused.ComponentApis)
            {
                if (!string.IsNullOrEmpty(row.ComponentFullName))
                {
                    seenComponentApiFqns.Add(row.ComponentFullName);
                }
            }

            foreach (var row in reused.RazorPages)
            {
                if (!string.IsNullOrEmpty(row.ComponentFullName))
                {
                    seenPageFqns.Add(row.ComponentFullName);
                }
            }

            foreach (var row in reused.RazorComponents)
            {
                if (!string.IsNullOrEmpty(row.ComponentFullName))
                {
                    seenComponentFqns.Add(row.ComponentFullName);
                }

                if (!string.IsNullOrEmpty(row.File))
                {
                    coveredRazorPaths.Add(row.File);
                }
            }
        }

        var rebuiltSnapshots = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
        var subsetLoadErrors = ImmutableArray.CreateBuilder<string>();

        if (rebuildTargets.Count > 0)
        {
            using var loadResult = await _workspaceLoader
                .LoadProjectSubsetAsync(rebuildTargets, options, cancellationToken)
                .ConfigureAwait(false);

            foreach (var line in loadResult.LoadErrors)
            {
                subsetLoadErrors.Add(line);
            }

            var targetSet = new HashSet<string>(rebuildTargets, StringComparer.OrdinalIgnoreCase);

            foreach (var loaded in loadResult.Projects)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // WHY: defensive gate — the subset workspace load applies
                // the Razor-SDK filter which may drop a project that was in
                // the requested target set. Only walk projects we asked for.
                var filePath = loaded.Project.FilePath;
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    continue;
                }

                var normalized = NormalizeProjectPath(filePath);
                if (!targetSet.Contains(normalized))
                {
                    continue;
                }

                var projectSnapshot = await BuildProjectSnapshotAsync(
                    loaded,
                    seenComponentFqns,
                    seenPageFqns,
                    seenComponentApiFqns,
                    coveredRazorPaths,
                    cancellationToken).ConfigureAwait(false);

                if (projectSnapshot is null)
                {
                    continue;
                }

                rebuiltSnapshots[projectSnapshot.ProjectPath] = projectSnapshot;
            }
        }

        // WHY: merge reused + rebuilt. The reused half keeps its original
        // row arrays unchanged — only the rebuilt half is freshly walked.
        var mergedBuilder = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, snapshot) in toReuse)
        {
            mergedBuilder[key] = snapshot;
        }

        foreach (var (key, snapshot) in rebuiltSnapshots)
        {
            mergedBuilder[key] = snapshot;
        }

        var mergedMap = mergedBuilder.ToImmutable();

        // WHY: orphan emission runs only over the rebuilt project subset —
        // reused projects already carry whatever orphan rows they produced
        // at their last full build, and their coveredRazorPaths contribution
        // is already reflected in the seeded set above.
        if (rebuildTargets.Count > 0)
        {
            var rebuiltSlice = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, snapshot) in rebuiltSnapshots)
            {
                rebuiltSlice[key] = snapshot;
            }

            var orphaned = AppendOrphanRazorComponents(rebuiltSlice.ToImmutable(), coveredRazorPaths);
            var reMerged = ImmutableDictionary.CreateBuilder<string, ProjectSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, snapshot) in toReuse)
            {
                reMerged[key] = snapshot;
            }
            foreach (var (key, snapshot) in orphaned)
            {
                reMerged[key] = snapshot;
            }
            mergedMap = reMerged.ToImmutable();
        }

        // Fold Layer 1 → Layer 2 union arrays across the full merged map.
        var usages = ImmutableArray.CreateBuilder<ComponentUsageRow>();
        var components = ImmutableArray.CreateBuilder<RazorComponentRow>();
        var pages = ImmutableArray.CreateBuilder<RazorPageRow>();
        var bindings = ImmutableArray.CreateBuilder<HandlerBindingRow>();
        var componentApis = ImmutableArray.CreateBuilder<ComponentApiRow>();
        var renderFragmentDefs = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
        var renderFragmentUsagesAll = ImmutableArray.CreateBuilder<RenderFragmentUsageRow>();
        var cascadingProvidersAll = ImmutableArray.CreateBuilder<CascadingValueProviderRow>();
        var cascadingConsumersAll = ImmutableArray.CreateBuilder<CascadingValueConsumerRow>();
        var attributeBindingsAll = ImmutableArray.CreateBuilder<ComponentAttributeBindingRow>();
        var renderModesAll = ImmutableArray.CreateBuilder<RenderModeRow>();
        var navLinkUsagesAll = ImmutableArray.CreateBuilder<NavLinkUsageRow>();
        var navigateToCallsAll = ImmutableArray.CreateBuilder<NavigateToCallRow>();
        var anchorHrefsAll = ImmutableArray.CreateBuilder<AnchorHrefRow>();
        var parseErrors = ImmutableArray.CreateBuilder<string>();
        var loadErrors = ImmutableArray.CreateBuilder<string>();
        loadErrors.AddRange(subsetLoadErrors);

        foreach (var projectSnapshot in mergedMap.Values)
        {
            usages.AddRange(projectSnapshot.ComponentUsages);
            components.AddRange(projectSnapshot.RazorComponents);
            pages.AddRange(projectSnapshot.RazorPages);
            bindings.AddRange(projectSnapshot.HandlerBindings);
            componentApis.AddRange(projectSnapshot.ComponentApis);
            if (!projectSnapshot.RenderFragmentDefs.IsDefaultOrEmpty)
            {
                renderFragmentDefs.AddRange(projectSnapshot.RenderFragmentDefs);
            }
            if (!projectSnapshot.RenderFragmentUsages.IsDefaultOrEmpty)
            {
                renderFragmentUsagesAll.AddRange(projectSnapshot.RenderFragmentUsages);
            }
            if (!projectSnapshot.CascadingProviders.IsDefaultOrEmpty)
            {
                cascadingProvidersAll.AddRange(projectSnapshot.CascadingProviders);
            }
            if (!projectSnapshot.CascadingConsumers.IsDefaultOrEmpty)
            {
                cascadingConsumersAll.AddRange(projectSnapshot.CascadingConsumers);
            }
            if (!projectSnapshot.AttributeBindings.IsDefaultOrEmpty)
            {
                attributeBindingsAll.AddRange(projectSnapshot.AttributeBindings);
            }
            if (!projectSnapshot.RenderModes.IsDefaultOrEmpty)
            {
                renderModesAll.AddRange(projectSnapshot.RenderModes);
            }
            if (!projectSnapshot.NavLinkUsages.IsDefaultOrEmpty)
            {
                navLinkUsagesAll.AddRange(projectSnapshot.NavLinkUsages);
            }
            if (!projectSnapshot.NavigateToCalls.IsDefaultOrEmpty)
            {
                navigateToCallsAll.AddRange(projectSnapshot.NavigateToCalls);
            }
            if (!projectSnapshot.AnchorHrefs.IsDefaultOrEmpty)
            {
                anchorHrefsAll.AddRange(projectSnapshot.AnchorHrefs);
            }
            parseErrors.AddRange(projectSnapshot.ParseErrors);
            loadErrors.AddRange(projectSnapshot.LoadErrors);
        }

        sw.Stop();
        _logger.LogInformation(
            "Partial index built in {Elapsed}ms — {ProjectCount} projects ({Rebuilt} rebuilt, {Reused} reused)",
            sw.ElapsedMilliseconds,
            mergedMap.Count,
            rebuiltSnapshots.Count,
            toReuse.Count);

        // WHY: dep graph is carried forward from the previous snapshot — see
        // method XML docs for the rationale on why re-graphing is deliberately
        // skipped for partial rebuild.
        return new IndexSnapshot(
            SolutionPath: options.SolutionPath,
            ProjectSnapshots: mergedMap,
            DependencyGraph: previousSnapshot.DependencyGraph,
            ProjectCount: mergedMap.Count,
            BuiltAtUtc: DateTime.UtcNow,
            BuildDuration: sw.Elapsed,
            ComponentUsages: usages.ToImmutable(),
            RazorComponents: components.ToImmutable(),
            RazorPages: pages.ToImmutable(),
            HandlerBindings: bindings.ToImmutable(),
            ComponentApis: componentApis.ToImmutable(),
            LoadErrors: loadErrors.ToImmutable(),
            ParseErrors: parseErrors.ToImmutable())
        {
            RenderFragmentDefs = renderFragmentDefs.ToImmutable(),
            RenderFragmentUsages = renderFragmentUsagesAll.ToImmutable(),
            CascadingProviders = cascadingProvidersAll.ToImmutable(),
            CascadingConsumers = cascadingConsumersAll.ToImmutable(),
            AttributeBindings = attributeBindingsAll.ToImmutable(),
            RenderModes = DeduplicateRenderModes(renderModesAll),
            NavLinkUsages = navLinkUsagesAll.ToImmutable(),
            NavigateToCalls = navigateToCallsAll.ToImmutable(),
            AnchorHrefs = anchorHrefsAll.ToImmutable(),
            LastRebuildWasPartial = true,
            LastRebuildProjectCount = rebuiltSnapshots.Count,
        };
    }

    /// <summary>
    /// Walks the Razor-generated syntax trees of a single <see cref="LoadedProject"/>
    /// and returns its Layer 1 <see cref="ProjectSnapshot"/>. The per-project
    /// fingerprint is captured at this point so freshness validation covers
    /// exactly the directory the rows were derived from.
    /// </summary>
    private async Task<ProjectSnapshot?> BuildProjectSnapshotAsync(
        LoadedProject loaded,
        HashSet<string> seenComponentFqns,
        HashSet<string> seenPageFqns,
        HashSet<string> seenComponentApiFqns,
        HashSet<string> coveredRazorPaths,
        CancellationToken cancellationToken)
    {
        var projectFilePath = loaded.Project.FilePath;
        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return null;
        }

        var projectPath = NormalizeProjectPath(projectFilePath);
        var fingerprint = FingerprintBuilder.Build(loaded.ProjectDirectory);

        var loadErrors = ImmutableArray.CreateBuilder<string>();
        var parseErrors = ImmutableArray.CreateBuilder<string>();
        var usages = ImmutableArray.CreateBuilder<ComponentUsageRow>();
        var components = ImmutableArray.CreateBuilder<RazorComponentRow>();
        var pages = ImmutableArray.CreateBuilder<RazorPageRow>();
        var bindings = ImmutableArray.CreateBuilder<HandlerBindingRow>();
        var componentApis = ImmutableArray.CreateBuilder<ComponentApiRow>();
        var renderFragmentUsages = ImmutableArray.CreateBuilder<RenderFragmentUsageRow>();
        var cascadingProviders = ImmutableArray.CreateBuilder<CascadingValueProviderRow>();
        var cascadingConsumers = ImmutableArray.CreateBuilder<CascadingValueConsumerRow>();
        var attributeBindings = ImmutableArray.CreateBuilder<ComponentAttributeBindingRow>();
        var renderModes = ImmutableArray.CreateBuilder<RenderModeRow>();
        var navLinkUsages = ImmutableArray.CreateBuilder<NavLinkUsageRow>();
        var navigateToCalls = ImmutableArray.CreateBuilder<NavigateToCallRow>();
        var anchorHrefs = ImmutableArray.CreateBuilder<AnchorHrefRow>();
        var seenClassLevelRenderModeFqns = new HashSet<string>(StringComparer.Ordinal);

        var compilation = loaded.Compilation;
        if (compilation is null)
        {
            loadErrors.Add($"GetCompilationAsync returned null for {projectFilePath}.");
        }
        else
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (IsRazorGeneratedTree(tree))
                {
                    try
                    {
                        var semanticModel = compilation.GetSemanticModel(tree);
                        var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                        CollectOpenComponentInvocations(root, semanticModel, usages);
                        CollectRazorComponents(root, semanticModel, tree, components, seenComponentFqns, coveredRazorPaths);
                        CollectRoutePages(root, semanticModel, tree, pages, seenPageFqns);
                        CollectHandlerBindings(root, semanticModel, bindings);
                        CollectComponentApis(root, semanticModel, tree, componentApis, seenComponentApiFqns, cascadingConsumers);
                        CollectRenderFragmentUsages(root, semanticModel, renderFragmentUsages);
                        CollectCascadingProviders(root, semanticModel, cascadingProviders);
                        CollectComponentAttributeBindings(root, semanticModel, attributeBindings);
                        CollectRenderModes(root, semanticModel, renderModes, seenClassLevelRenderModeFqns);
                        CollectNavLinkUsages(root, semanticModel, navLinkUsages);
                        CollectAnchorHrefs(root, semanticModel, anchorHrefs);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // WHY: per-file degradation — skip broken tree, continue siblings.
                        var msg = $"{tree.FilePath}: {ex.GetType().Name}: {ex.Message}";
                        parseErrors.Add(msg);
                        _logger.LogWarning("Walker error on {Tree}: {Error}", tree.FilePath, ex.Message);
                    }
                }
                else
                {
                    // WHY: NavigateTo calls live in hand-authored C#/Razor code-behind,
                    // not in the Razor generator output. Scan non-generated trees only
                    // so the walker never double-counts a .razor.g.cs emission that
                    // wraps user code in a synthesized partial method.
                    try
                    {
                        var semanticModel = compilation.GetSemanticModel(tree);
                        var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                        CollectNavigateToCalls(root, semanticModel, navigateToCalls);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var msg = $"{tree.FilePath}: {ex.GetType().Name}: {ex.Message}";
                        parseErrors.Add(msg);
                        _logger.LogWarning("Walker error on {Tree}: {Error}", tree.FilePath, ex.Message);
                    }
                }
            }
        }

        var componentApisImmutable = componentApis.ToImmutable();

        // WHY: the per-project RenderFragmentDefs list is derived by flattening
        // each component's Fragments bucket — authoritatively populated during
        // the API walker above. Keeping a project-scoped copy alongside the
        // Fragments bucket lets Tier 2 write it back to its own row table
        // without re-walking the nested API rows, and lets Layer 2 fold it
        // into a flat union array for in-memory queries.
        var renderFragmentDefs = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
        foreach (var api in componentApisImmutable)
        {
            if (!api.Fragments.IsDefaultOrEmpty)
            {
                renderFragmentDefs.AddRange(api.Fragments);
            }
        }

        return new ProjectSnapshot(
            ProjectPath: projectPath,
            ProjectDirectory: loaded.ProjectDirectory,
            Fingerprint: fingerprint,
            ComponentUsages: usages.ToImmutable(),
            RazorComponents: components.ToImmutable(),
            RazorPages: pages.ToImmutable(),
            HandlerBindings: bindings.ToImmutable(),
            ComponentApis: componentApisImmutable,
            RenderFragmentDefs: renderFragmentDefs.ToImmutable(),
            RenderFragmentUsages: renderFragmentUsages.ToImmutable(),
            CascadingProviders: cascadingProviders.ToImmutable(),
            CascadingConsumers: cascadingConsumers.ToImmutable(),
            AttributeBindings: attributeBindings.ToImmutable(),
            RenderModes: renderModes.ToImmutable(),
            NavLinkUsages: navLinkUsages.ToImmutable(),
            NavigateToCalls: navigateToCalls.ToImmutable(),
            AnchorHrefs: anchorHrefs.ToImmutable(),
            LoadErrors: loadErrors.ToImmutable(),
            ParseErrors: parseErrors.ToImmutable());
    }

    /// <summary>
    /// Appends yellow orphan <see cref="RazorComponentRow"/> rows for every
    /// <c>.razor</c> file present in a project's fingerprint that no walker
    /// managed to bind to a component class. The orphan row is attached to
    /// the project whose fingerprint lists the file.
    /// </summary>
    private static ImmutableDictionary<string, ProjectSnapshot> AppendOrphanRazorComponents(
        ImmutableDictionary<string, ProjectSnapshot> snapshots,
        HashSet<string> coveredRazorPaths)
    {
        var result = snapshots;
        foreach (var (projectPath, snapshot) in snapshots)
        {
            var additions = ImmutableArray.CreateBuilder<RazorComponentRow>();
            foreach (var path in snapshot.Fingerprint.Entries.Keys)
            {
                if (!path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (coveredRazorPaths.Contains(path))
                {
                    continue;
                }

                // WHY: _Imports.razor is not a component — it only contributes
                // @using directives to the generator. Do not surface as a row.
                if (string.Equals(Path.GetFileName(path), "_Imports.razor", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // WHY: claim the path so sibling projects (overlapping fingerprint
                // directories under a monorepo Directory.Build.props) do not emit
                // a duplicate orphan row for the same file.
                coveredRazorPaths.Add(path);

                var shortName = Path.GetFileNameWithoutExtension(path);
                var (orphanCodeBehind, orphanStylesheet) = ResolveCodeBehindPartners(path);
                additions.Add(new RazorComponentRow(
                    File: path,
                    ComponentName: shortName,
                    ComponentFullName: null,
                    IsPage: false,
                    Resolved: false,
                    Reason: "no component class produced for this .razor file",
                    CodeBehindFile: orphanCodeBehind,
                    StylesheetFile: orphanStylesheet,
                    // WHY: orphan rows have no type symbol to inspect — fall back to
                    // the Razor generator's default emitted accessibility ("internal")
                    // so find_unused_components excludes them when includePublic=false
                    // stays conservative.
                    Accessibility: "internal"));
            }

            if (additions.Count > 0)
            {
                var merged = snapshot.RazorComponents.AddRange(additions);
                result = result.SetItem(projectPath, snapshot with { RazorComponents = merged });
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the absolute, case-normalized <c>.csproj</c> path used as the
    /// stable identity key for a <see cref="ProjectSnapshot"/>. Matches the
    /// shape SQLite Tier 2 (task 07) will persist under.
    /// </summary>
    private static string NormalizeProjectPath(string projectPath) =>
        Path.GetFullPath(projectPath);

    /// <summary>
    /// Filename-triple join: given a <c>.razor</c> file at <c>/dir/X.razor</c>, probe
    /// whether the sibling code-behind (<c>X.razor.cs</c>) and scoped stylesheet
    /// (<c>X.razor.css</c>) exist on disk. Returns absolute, fully-qualified paths
    /// for siblings that exist; <see langword="null"/> for those that do not.
    /// </summary>
    /// <remarks>
    /// Pure direct <see cref="File.Exists(string)"/> probes — never walks the
    /// filesystem. Two stat calls per component (~200 µs), baked into the row at
    /// index build time so tool methods do not touch the filesystem.
    /// </remarks>
    private static (string? CodeBehindFile, string? StylesheetFile) ResolveCodeBehindPartners(string razorFilePath)
    {
        if (string.IsNullOrEmpty(razorFilePath))
        {
            return (null, null);
        }

        // WHY: only probe when the row's File actually is a .razor source. Yellow
        // rows that fall back to tree.FilePath may point at a .razor.g.cs instead,
        // in which case the sibling probe is meaningless.
        if (!razorFilePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var codeBehindPath = razorFilePath + ".cs";
        var stylesheetPath = razorFilePath + ".css";

        string? codeBehind = null;
        string? stylesheet = null;

        try
        {
            if (File.Exists(codeBehindPath))
            {
                codeBehind = Path.GetFullPath(codeBehindPath);
            }

            if (File.Exists(stylesheetPath))
            {
                stylesheet = Path.GetFullPath(stylesheetPath);
            }
        }
        catch (IOException)
        {
            // WHY: transient FS error on a single probe must never break indexing —
            // yellow > red. A missing sibling will simply stay null this build and
            // the next freshness rebuild will re-probe.
        }
        catch (UnauthorizedAccessException)
        {
            // WHY: same as IOException — permissions flake on one file should not
            // abort the whole component row.
        }

        return (codeBehind, stylesheet);
    }

    private static bool IsRazorGeneratedTree(SyntaxTree tree)
    {
        var path = tree.FilePath;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path.Contains("RazorSourceGenerator", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".razor.g.cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("_razor.g.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectRazorComponents(
        SyntaxNode root,
        SemanticModel semanticModel,
        SyntaxTree tree,
        ImmutableArray<RazorComponentRow>.Builder components,
        HashSet<string> seenComponentFqns,
        HashSet<string> coveredRazorPaths)
    {
        // WHY: only top-level-ish class declarations in the tree represent a generated
        // Razor component type. Nested render-fragment closures are not classes, so
        // DescendantNodes over ClassDeclarationSyntax is safe and cheap.
        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            {
                continue;
            }

            // WHY: the Razor generator emits one partial class per .razor file plus
            // internal helper types (e.g. the __TypeHelpers nested class). Filter to
            // ComponentBase-derived types — that's the definition of "Razor component".
            if (!InheritsComponentBase(symbol))
            {
                continue;
            }

            var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!seenComponentFqns.Add(fullName))
            {
                continue;
            }

            var shortName = symbol.Name;
            var isPage = HasRouteAttribute(symbol);
            var razorPath = TryResolveRazorSourcePath(classDecl, tree);

            bool resolved;
            string? reason;
            string filePath;

            if (razorPath is not null)
            {
                filePath = razorPath;
                resolved = true;
                reason = null;
                coveredRazorPaths.Add(razorPath);
            }
            else
            {
                // WHY: preserve yellow row — component class exists but we could not
                // map it back to a .razor source file (possible during broken builds
                // or when the generator elided #line directives).
                filePath = tree.FilePath;
                resolved = false;
                reason = "no .razor source mapping for component class";
            }

            var (codeBehindFile, stylesheetFile) = ResolveCodeBehindPartners(filePath);
            var accessibility = symbol.DeclaredAccessibility.ToString().ToLowerInvariant();

            components.Add(new RazorComponentRow(
                File: filePath,
                ComponentName: shortName,
                ComponentFullName: fullName,
                IsPage: isPage,
                Resolved: resolved,
                Reason: reason,
                CodeBehindFile: codeBehindFile,
                StylesheetFile: stylesheetFile,
                Accessibility: accessibility));
        }
    }

    private static bool InheritsComponentBase(INamedTypeSymbol symbol)
    {
        for (var current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            // WHY: match by simple name — covers ComponentBase, OwningComponentBase, and
            // custom intermediates like WidgetExampleBase without requiring metadata
            // probes. ToDisplayString would also work but is more expensive.
            if (current.Name is "ComponentBase" or "OwningComponentBase")
            {
                return true;
            }

            // WHY: fully-qualified check as a safety net for non-standard base namespaces.
            var fqn = current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (fqn.Contains("Microsoft.AspNetCore.Components.ComponentBase", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRouteAttribute(INamedTypeSymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (IsRouteAttribute(attribute.AttributeClass))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="attributeClass"/> is
    /// <c>Microsoft.AspNetCore.Components.RouteAttribute</c> or any user-defined
    /// attribute whose simple name ends with <c>RouteAttribute</c>. Shared by
    /// <see cref="HasRouteAttribute"/> (is-page flag) and
    /// <see cref="CollectRoutePages"/> (one row per route template).
    /// </summary>
    private static bool IsRouteAttribute(INamedTypeSymbol? attributeClass)
    {
        if (attributeClass is null)
        {
            return false;
        }

        // WHY: Blazor's ComponentBase emits [RouteAttribute("/path")] per @page
        // directive. Match by simple name — any attribute whose type name is
        // exactly "RouteAttribute" is considered a routing attribute. Covers
        // both Microsoft.AspNetCore.Components.RouteAttribute and the MVC
        // variant used in server-render fallback projects.
        return attributeClass.Name is "RouteAttribute";
    }

    private static void CollectRoutePages(
        SyntaxNode root,
        SemanticModel semanticModel,
        SyntaxTree tree,
        ImmutableArray<RazorPageRow>.Builder pages,
        HashSet<string> seenPageFqns)
    {
        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            {
                continue;
            }

            if (!InheritsComponentBase(symbol))
            {
                continue;
            }

            var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            // WHY: attributes are unified on the INamedTypeSymbol across all
            // partials — visit each symbol exactly once to avoid emitting one
            // row per partial declaration.
            if (!seenPageFqns.Add(fullName))
            {
                continue;
            }

            var shortName = symbol.Name;
            var razorPath = TryResolveRazorSourcePath(classDecl, tree) ?? tree.FilePath;

            foreach (var attribute in symbol.GetAttributes())
            {
                if (!IsRouteAttribute(attribute.AttributeClass))
                {
                    continue;
                }

                // WHY: RouteAttribute's single ctor arg is the template string
                // literal. Any shape other than a single string constant (named
                // arg, non-literal, syntax error) is a yellow row — never drop.
                // WHY: extract the @page directive's line number from the
                // attribute syntax node via GetMappedLineSpan(). The Razor
                // generator emits [RouteAttribute("/path")] with a #line
                // directive that maps back to the .razor source location.
                var declLine = 0;
                if (attribute.ApplicationSyntaxReference is { } syntaxRef)
                {
                    var attrMapped = syntaxRef.GetSyntax().GetLocation().GetMappedLineSpan();
                    if (!string.IsNullOrEmpty(attrMapped.Path)
                        && IsRazorSourceMapping(attrMapped, tree))
                    {
                        declLine = attrMapped.StartLinePosition.Line + 1;
                    }
                }

                if (attribute.ConstructorArguments.Length == 1
                    && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: string template })
                {
                    pages.Add(new RazorPageRow(
                        File: razorPath,
                        ComponentName: shortName,
                        ComponentFullName: fullName,
                        RouteTemplate: template,
                        DeclLine: declLine,
                        Resolved: true,
                        Reason: null));
                }
                else
                {
                    pages.Add(new RazorPageRow(
                        File: razorPath,
                        ComponentName: shortName,
                        ComponentFullName: fullName,
                        RouteTemplate: string.Empty,
                        DeclLine: declLine,
                        Resolved: false,
                        Reason: "route template is not a string literal constant"));
                }
            }
        }
    }

    private static string? TryResolveRazorSourcePath(ClassDeclarationSyntax classDecl, SyntaxTree tree)
    {
        // 1. Try the class identifier — works when the generator placed it inside a
        // #line region mapped to the source .razor.
        var identMapped = classDecl.Identifier.GetLocation().GetMappedLineSpan();
        if (IsRazorSourceMapping(identMapped, tree))
        {
            return identMapped.Path;
        }

        // 2. Scan the class body for the first descendant whose mapped location is
        // the .razor source — the AddComponentParameter / markup lambda bodies are
        // the reliable mapped anchors. First mapping wins.
        if (TryFirstRazorMapping(classDecl, tree, out var bodyMapped))
        {
            return bodyMapped.Path;
        }

        return null;
    }

    private static void CollectOpenComponentInvocations(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<ComponentUsageRow>.Builder usages)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!TryGetOpenComponentTypeArg(invocation, out var typeArg))
            {
                continue;
            }

            // WHY: syntactic short name is always available — semantic resolution is best-effort.
            var shortName = ExtractShortName(typeArg);

            string? fullName = null;
            bool resolved = false;
            string? reason = null;

            try
            {
                var info = semanticModel.GetSymbolInfo(typeArg);
                var typeSymbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                if (typeSymbol is not null)
                {
                    fullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    resolved = true;
                }
                else
                {
                    reason = info.CandidateReason == CandidateReason.None
                        ? "unresolved type argument"
                        : $"candidate reason: {info.CandidateReason}";
                }
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
            }

            // WHY: __builder.OpenComponent<T>(seq) sits in a synthesized `#line hidden`
            // block, so neither the invocation nor the type-argument has a source
            // mapping. The first user-authored fragment that IS mapped back to the
            // .razor is the first `AddComponentParameter`/body token emitted after the
            // OpenComponent call — its #line directive points at the component tag's
            // line in the source.
            var mapped = ResolveUsageLocation(invocation, typeArg);
            var file = mapped.Path;
            var line = mapped.StartLinePosition.Line + 1;
            var column = mapped.StartLinePosition.Character + 1;

            // WHY: preserve yellow rows even when a row has no source mapping at all.
            if (string.IsNullOrEmpty(file))
            {
                file = invocation.SyntaxTree.FilePath;
                resolved = false;
                reason ??= "no source mapping — component used inside synthesized code only";
            }

            usages.Add(new ComponentUsageRow(
                ComponentName: shortName,
                ComponentFullName: fullName,
                File: file,
                Line: line,
                Column: column,
                Resolved: resolved,
                Reason: reason));
        }
    }

    private static void CollectHandlerBindings(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<HandlerBindingRow>.Builder bindings)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!TryGetEventCallbackFactoryCreateHandlerArg(invocation, out var handlerArg))
            {
                continue;
            }

            // WHY: syntactic short name always available even when semantic resolution fails.
            var shortName = ExtractHandlerShortName(handlerArg.Expression);

            string? fullName = null;
            string? containingTypeShortName = null;
            bool resolved = false;
            string? reason = null;

            try
            {
                var info = semanticModel.GetSymbolInfo(handlerArg.Expression);
                var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                if (symbol is IMethodSymbol method)
                {
                    // WHY: compose the FQN manually as `ContainingType.Method` prefixed
                    // with the containing namespace. SymbolDisplayFormat.FullyQualifiedFormat
                    // on method-group references sometimes collapses to the bare method
                    // name depending on how the Razor generator emitted the argument —
                    // explicit construction guarantees the suffix matcher sees
                    // `WidgetExampleBase.HandleValueChanged` as spec §10 requires.
                    var containing = method.ContainingType;
                    if (containing is not null)
                    {
                        var typeFqn = containing.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        fullName = $"{typeFqn}.{method.Name}";
                        containingTypeShortName = containing.Name;
                    }
                    else
                    {
                        fullName = method.Name;
                    }

                    resolved = true;
                }
                else if (symbol is not null)
                {
                    reason = $"symbol is {symbol.Kind}, expected Method";
                }
                else
                {
                    reason = info.CandidateReason == CandidateReason.None
                        ? "unresolved handler symbol"
                        : $"candidate reason: {info.CandidateReason}";
                }
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
            }

            // WHY: the handler identifier in EventCallback.Factory.Create(this, Handler)
            // is the user-authored token — its #line mapping points straight at the
            // .razor source column of the attribute value. If that fails, walk outward
            // through the enclosing statement/block using the same strategy as
            // ResolveUsageLocation so we still land on a .razor row.
            var mapped = ResolveHandlerLocation(invocation, handlerArg);
            var file = mapped.Path;
            var line = mapped.StartLinePosition.Line + 1;
            var column = mapped.StartLinePosition.Character + 1;

            if (string.IsNullOrEmpty(file))
            {
                file = invocation.SyntaxTree.FilePath;
                resolved = false;
                reason ??= "no source mapping — binding emitted inside synthesized code only";
            }

            // WHY: fall back to the enclosing partial class short name when the
            // semantic handler symbol could not pin down the containing component
            // (e.g. a sibling parse error invalidated the method symbol).
            if (string.IsNullOrEmpty(containingTypeShortName))
            {
                containingTypeShortName = ResolveEnclosingComponentShortName(invocation, semanticModel)
                    ?? string.Empty;
            }

            bindings.Add(new HandlerBindingRow(
                File: file,
                Line: line,
                Column: column,
                HandlerName: shortName,
                HandlerFullName: fullName,
                ContainingComponentName: containingTypeShortName,
                Resolved: resolved,
                Reason: reason));
        }
    }

    private static void CollectComponentApis(
        SyntaxNode root,
        SemanticModel semanticModel,
        SyntaxTree tree,
        ImmutableArray<ComponentApiRow>.Builder componentApis,
        HashSet<string> seenComponentApiFqns,
        ImmutableArray<CascadingValueConsumerRow>.Builder cascadingConsumers)
    {
        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            {
                continue;
            }

            if (!InheritsComponentBase(symbol))
            {
                continue;
            }

            var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            // WHY: GetMembers() on a Roslyn INamedTypeSymbol already unifies all
            // partial declarations — code-behind (.razor.cs) and generator
            // output (.razor.g.cs) are merged. No CODEBEHIND_PARTNERS join.
            if (!seenComponentApiFqns.Add(fullName))
            {
                continue;
            }

            var parameters = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentParameterRow>();
            var events = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentEventRow>();
            var injects = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentInjectRow>();
            var cascadingParameters = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentCascadingParameterRow>();
            var methods = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentMethodRow>();
            var lifecycleOverrides = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentMethodRow>();
            var fields = ImmutableArray.CreateBuilder<ComponentApiRow.ComponentFieldRow>();
            var fragments = ImmutableArray.CreateBuilder<ComponentFragmentRow>();

            // WHY: resolve declaring .razor file up front so the fragment rows
            // (which share the same declaration site as the component type) can
            // cite it without another scan. Matches the razorPath fallback used
            // for apiCodeBehindFile below.
            var componentDeclarationFile = TryResolveRazorSourcePath(classDecl, tree) ?? tree.FilePath;

            // WHY: dedupe by property/event/method/field name — when a derived
            // class overrides or shadows a base member we want the most-derived
            // declaration to win without emitting the base copy as well.
            var seenPropertyNames = new HashSet<string>(StringComparer.Ordinal);
            var seenEventNames = new HashSet<string>(StringComparer.Ordinal);
            var seenMethodSignatures = new HashSet<string>(StringComparer.Ordinal);
            var seenFieldNames = new HashSet<string>(StringComparer.Ordinal);

            // WHY: walk the inheritance chain. [Parameter]/[Inject]/etc members
            // commonly live on a user-authored base class (e.g. WidgetExample
            // inherits WidgetExampleBase : ComponentBase). Stop at
            // ComponentBase itself so we don't surface framework-internal members.
            for (var current = symbol; current is not null; current = current.BaseType)
            {
                if (current.Name is "ComponentBase" or "OwningComponentBase" or "object" or "Object")
                {
                    break;
                }

                foreach (var member in current.GetMembers())
                {
                    switch (member)
                    {
                        case IPropertySymbol property:
                            CollectPropertyMember(
                                property,
                                seenPropertyNames,
                                parameters,
                                events,
                                injects,
                                cascadingParameters,
                                fragments,
                                fullName,
                                componentDeclarationFile,
                                cascadingConsumers);
                            break;

                        case IMethodSymbol method:
                            CollectMethodMember(
                                method,
                                seenMethodSignatures,
                                methods,
                                lifecycleOverrides);
                            break;

                        case IEventSymbol eventSymbol:
                            CollectEventMember(eventSymbol, seenEventNames, events);
                            break;

                        case IFieldSymbol field:
                            CollectFieldMember(field, seenFieldNames, fields);
                            break;
                    }
                }
            }

            var classAttributes = CollectClassAttributes(symbol);
            var genericConstraints = CollectGenericConstraints(symbol);
            var classDocComment = TryParseDocComment(symbol);

            var (apiCodeBehindFile, apiStylesheetFile) = ResolveCodeBehindPartners(componentDeclarationFile);

            componentApis.Add(new ComponentApiRow(
                ComponentName: symbol.Name,
                ComponentFullName: fullName,
                File: componentDeclarationFile,
                Parameters: parameters.ToImmutable(),
                Events: events.ToImmutable(),
                Injects: injects.ToImmutable(),
                Resolved: true,
                Reason: null,
                CodeBehindFile: apiCodeBehindFile,
                StylesheetFile: apiStylesheetFile,
                CascadingParameters: cascadingParameters.ToImmutable(),
                Methods: methods.ToImmutable(),
                LifecycleOverrides: lifecycleOverrides.ToImmutable(),
                Fields: fields.ToImmutable(),
                ClassAttributes: classAttributes,
                GenericConstraints: genericConstraints,
                DocComment: classDocComment,
                Fragments: fragments.ToImmutable()));
        }
    }

    /// <summary>
    /// A2: walk the Razor-generated tree for render-fragment emission forms.
    /// Two matching shapes:
    /// <list type="number">
    ///   <item><description><c>__builder.AddAttribute(seq, "Slot", (RenderFragment…)(lambda))</c></description></item>
    ///   <item><description><c>__builder.AddComponentParameter(seq, "Slot", (RenderFragment…)(lambda))</c></description></item>
    /// </list>
    /// The discriminator is a third-argument <see cref="CastExpressionSyntax"/>
    /// whose type text contains <c>"RenderFragment"</c>. Locations are always
    /// extracted via <see cref="Location.GetMappedLineSpan"/> — never by hand
    /// parsing <c>#line</c> directives.
    /// </summary>
    private static void CollectRenderFragmentUsages(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<RenderFragmentUsageRow>.Builder usages)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            var methodName = memberAccess.Name.Identifier.ValueText;
            if (methodName is not ("AddAttribute" or "AddComponentParameter"))
            {
                continue;
            }

            var args = invocation.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            // Arg 0 = sequence number, arg 1 = slot name literal, arg 2 = cast
            // to RenderFragment (discriminator). Reject anything else cleanly.
            if (args[2].Expression is not CastExpressionSyntax castExpression)
            {
                continue;
            }

            var castTypeText = castExpression.Type.ToString();
            if (!castTypeText.Contains("RenderFragment", StringComparison.Ordinal))
            {
                continue;
            }

            if (args[1].Expression is not LiteralExpressionSyntax slotLiteral
                || !slotLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                continue;
            }

            var slotName = slotLiteral.Token.ValueText;
            if (string.IsNullOrEmpty(slotName))
            {
                continue;
            }

            var parentFqn = ResolveEnclosingComponentFullName(invocation, semanticModel);
            if (parentFqn is null)
            {
                continue;
            }

            // Discriminate non-generic RenderFragment vs RenderFragment<T>
            // via the semantic type of the cast expression. Fallback to the
            // cast type text if the semantic model failed.
            bool isNonGeneric;
            string? contextTypeName = null;
            var castTypeInfo = semanticModel.GetTypeInfo(castExpression).Type;
            if (castTypeInfo is INamedTypeSymbol namedCast
                && string.Equals(namedCast.Name, "RenderFragment", StringComparison.Ordinal))
            {
                if (namedCast.Arity == 0)
                {
                    isNonGeneric = true;
                }
                else
                {
                    isNonGeneric = false;
                    contextTypeName = namedCast.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                }
            }
            else
            {
                // WHY: semantic info was unavailable — fall back to the text
                // form. Heuristic: `<` in the cast type text implies the
                // generic variant.
                isNonGeneric = !castTypeText.Contains('<');
            }

            var contextParameterName = isNonGeneric
                ? string.Empty
                : ExtractContextParameterName(castExpression.Expression);

            var slotLocation = args[1].Expression.GetLocation().GetMappedLineSpan();
            string? reason = null;
            var resolved = true;
            string usageFile;
            int usageLine;
            int usageColumn;

            if (!string.IsNullOrEmpty(slotLocation.Path)
                && IsRazorSourceMapping(slotLocation, invocation.SyntaxTree))
            {
                usageFile = slotLocation.Path;
                usageLine = slotLocation.StartLinePosition.Line + 1;
                usageColumn = slotLocation.StartLinePosition.Character + 1;
            }
            else
            {
                // WHY: yellow — generator elided #line for the literal token;
                // fall back to the enclosing invocation's mapped span and flag
                // the row so downstream tools can surface the degradation.
                var fallback = invocation.GetLocation().GetMappedLineSpan();
                usageFile = fallback.Path;
                usageLine = fallback.StartLinePosition.Line + 1;
                usageColumn = fallback.StartLinePosition.Character + 1;
                resolved = false;
                reason = "render-fragment usage not mapped to .razor source";
            }

            usages.Add(new RenderFragmentUsageRow(
                ParentComponentFullName: parentFqn,
                SlotName: slotName,
                IsNonGeneric: isNonGeneric,
                ContextTypeName: contextTypeName,
                ContextParameterName: contextParameterName,
                UsageFile: usageFile,
                UsageLine: usageLine,
                UsageColumn: usageColumn,
                Resolved: resolved,
                Reason: reason));
        }
    }

    /// <summary>
    /// A4: walk the Razor-generated tree for <c>&lt;CascadingValue&gt;</c>
    /// provider sites. Two matching emission shapes:
    /// <list type="number">
    ///   <item><description>
    ///     <c>__builder.OpenComponent&lt;Microsoft.AspNetCore.Components.CascadingValue&lt;TValue&gt;&gt;(seq)</c>
    ///     — the direct form. <c>TValue</c> comes from the generic type argument.
    ///   </description></item>
    ///   <item><description>
    ///     <c>RuntimeHelpers.TypeInference.CreateCascadingValue_N(...)</c>
    ///     — the inference helper form. <c>TValue</c> comes from the method's
    ///     return type (<c>CascadingValue&lt;TValue&gt;</c>).
    ///   </description></item>
    /// </list>
    /// Sibling <c>AddComponentParameter(seq, "Value" | "IsFixed" | "Name", …)</c>
    /// calls on the same enclosing builder scope contribute the arguments.
    /// Locations always come from <see cref="Location.GetMappedLineSpan"/> —
    /// never hand-parsed <c>#line</c> directives.
    /// </summary>
    private static void CollectCascadingProviders(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<CascadingValueProviderRow>.Builder providers)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!TryMatchCascadingValueOpen(invocation, semanticModel, out var valueTypeFqn)
                && !TryMatchCreateCascadingValue(invocation, semanticModel, out valueTypeFqn))
            {
                continue;
            }

            var providerComponentFqn = ResolveEnclosingComponentFullName(invocation, semanticModel);
            if (providerComponentFqn is null)
            {
                continue;
            }

            // Scan sibling AddComponentParameter calls within the enclosing
            // block for the Value / IsFixed / Name arguments. Blazor emits the
            // full CascadingValue component in a single block-statement scope.
            var (cascadeName, isFixed) = ExtractCascadingValueArguments(invocation);

            var mapped = invocation.GetLocation().GetMappedLineSpan();
            string providerFile;
            int providerLine;
            bool resolved = true;
            string? reason = null;

            if (!string.IsNullOrEmpty(mapped.Path)
                && IsRazorSourceMapping(mapped, invocation.SyntaxTree))
            {
                providerFile = mapped.Path;
                providerLine = mapped.StartLinePosition.Line + 1;
            }
            else
            {
                // WHY: yellow — generator block is not mapped back to the
                // .razor source. Fall back to the tree's file path and flag
                // the row so downstream tools can surface the degradation.
                providerFile = invocation.SyntaxTree.FilePath;
                providerLine = 0;
                resolved = false;
                reason = "cascading-value provider not mapped to .razor source";
            }

            if (valueTypeFqn is null)
            {
                resolved = false;
                reason ??= "TValue could not be resolved semantically";
            }

            providers.Add(new CascadingValueProviderRow(
                ProviderComponentFullName: providerComponentFqn,
                ProviderFile: providerFile,
                ProviderLine: providerLine,
                ValueTypeFullName: valueTypeFqn,
                CascadeName: cascadeName,
                IsFixed: isFixed,
                Resolved: resolved,
                Reason: reason));
        }
    }

    private static bool TryMatchCascadingValueOpen(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        out string? valueTypeFqn)
    {
        valueTypeFqn = null;

        // __builder.OpenComponent<CascadingValue<TValue>>(seq)
        if (!TryGetOpenComponentTypeArg(invocation, out var typeArg))
        {
            return false;
        }

        // The type argument must itself be a generic name whose identifier is
        // "CascadingValue". Peel any qualified/alias wrapper first.
        var peeled = PeelToSimpleName(typeArg);
        if (peeled is not GenericNameSyntax genericName)
        {
            return false;
        }

        if (!string.Equals(genericName.Identifier.ValueText, "CascadingValue", StringComparison.Ordinal))
        {
            return false;
        }

        if (genericName.TypeArgumentList.Arguments.Count != 1)
        {
            return false;
        }

        var tValueSyntax = genericName.TypeArgumentList.Arguments[0];
        var info = semanticModel.GetSymbolInfo(tValueSyntax);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is ITypeSymbol typeSymbol)
        {
            valueTypeFqn = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return true;
    }

    private static bool TryMatchCreateCascadingValue(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        out string? valueTypeFqn)
    {
        valueTypeFqn = null;

        // RuntimeHelpers.TypeInference.CreateCascadingValue_N(...)
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        // The helper name may be a GenericName or a plain IdentifierName. The
        // prefix is always "CreateCascadingValue_".
        string methodName = memberAccess.Name switch
        {
            GenericNameSyntax g => g.Identifier.ValueText,
            IdentifierNameSyntax i => i.Identifier.ValueText,
            _ => string.Empty,
        };

        if (!methodName.StartsWith("CreateCascadingValue_", StringComparison.Ordinal))
        {
            return false;
        }

        // TValue rides on the helper's return type — CascadingValue<TValue>.
        var info = semanticModel.GetSymbolInfo(invocation);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is IMethodSymbol method
            && method.ReturnType is INamedTypeSymbol returnType
            && returnType.Arity == 1
            && string.Equals(returnType.Name, "CascadingValue", StringComparison.Ordinal))
        {
            valueTypeFqn = returnType.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return true;
    }

    private static SimpleNameSyntax? PeelToSimpleName(TypeSyntax type)
    {
        var current = type;
        while (true)
        {
            switch (current)
            {
                case QualifiedNameSyntax qualified:
                    current = qualified.Right;
                    continue;
                case AliasQualifiedNameSyntax aliased:
                    current = aliased.Name;
                    continue;
                case SimpleNameSyntax simple:
                    return simple;
                default:
                    return null;
            }
        }
    }

    private static (string? CascadeName, bool IsFixed) ExtractCascadingValueArguments(
        InvocationExpressionSyntax openInvocation)
    {
        string? cascadeName = null;
        var isFixed = false;

        // WHY: the generator emits a CascadingValue open + its parameters +
        // child content + CloseComponent inside a single enclosing block
        // (method body or a nested if / using / block). Walk sibling
        // InvocationExpressions up the nearest block ancestor and collect
        // any AddComponentParameter(seq, "Value"|"IsFixed"|"Name", ...) calls.
        var scope = openInvocation.FirstAncestorOrSelf<BlockSyntax>();
        if (scope is null)
        {
            return (cascadeName, isFixed);
        }

        foreach (var sibling in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (sibling.Expression is not MemberAccessExpressionSyntax siblingMember)
            {
                continue;
            }

            if (!string.Equals(siblingMember.Name.Identifier.ValueText, "AddComponentParameter", StringComparison.Ordinal))
            {
                continue;
            }

            var args = sibling.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            if (args[1].Expression is not LiteralExpressionSyntax nameLiteral
                || !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                continue;
            }

            var parameterName = nameLiteral.Token.ValueText;
            var valueExpr = args[2].Expression;

            switch (parameterName)
            {
                case "Name":
                    if (valueExpr is LiteralExpressionSyntax stringLit
                        && stringLit.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        cascadeName = stringLit.Token.ValueText;
                    }
                    break;

                case "IsFixed":
                    if (valueExpr is LiteralExpressionSyntax boolLit)
                    {
                        if (boolLit.IsKind(SyntaxKind.TrueLiteralExpression))
                        {
                            isFixed = true;
                        }
                        else if (boolLit.IsKind(SyntaxKind.FalseLiteralExpression))
                        {
                            isFixed = false;
                        }
                    }
                    break;
            }
        }

        return (cascadeName, isFixed);
    }

    private static string? ResolveEnclosingComponentFullName(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var classDecl = invocation.FirstAncestorOrSelf<ClassDeclarationSyntax>();
        if (classDecl is null)
        {
            return null;
        }

        if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
        {
            return null;
        }

        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static string ExtractContextParameterName(ExpressionSyntax castInner)
    {
        // WHY: the generator emits `(context) => (__builder2) => {...}` for
        // `RenderFragment<T>`. Peel a single outer parenthesis layer then pull
        // the outer lambda parameter identifier. If the shape does not match
        // (e.g. imperative factory call) fall back to the Blazor default
        // `"context"` sentinel so downstream tooling has a usable name.
        var expression = castInner;
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        switch (expression)
        {
            case SimpleLambdaExpressionSyntax simple:
                return simple.Parameter.Identifier.ValueText;

            case ParenthesizedLambdaExpressionSyntax parenLambda
                when parenLambda.ParameterList.Parameters.Count > 0:
                return parenLambda.ParameterList.Parameters[0].Identifier.ValueText;
        }

        return "context";
    }

    /// <summary>
    /// C3/C4/C8: walk the Razor-generated tree for every parent-to-child
    /// component attribute binding. Two matching emission forms:
    /// <list type="number">
    ///   <item><description>
    ///     <c>__builder.AddComponentParameter(seq, nameof(ChildType.PropName), expr)</c>
    ///     — arg2 is a <c>nameof(T.X)</c> invocation.
    ///   </description></item>
    ///   <item><description>
    ///     <c>__builder.AddAttribute(seq, "ParamName", expr)</c> — arg2 is a
    ///     plain string literal.
    ///   </description></item>
    /// </list>
    /// The enclosing <c>__builder.OpenComponent&lt;ChildType&gt;(seq)</c>
    /// sibling call supplies the <c>ChildComponentFullName</c>. A second
    /// pass groups attributes by the enclosing <c>OpenComponent</c> and
    /// retags the <c>{X, XChanged, XExpression}</c> trio / <c>Accessor</c>
    /// suffix form as <c>bind-value</c> / <c>bind-event</c> /
    /// <c>bind-get</c> / <c>bind-set</c>.
    /// </summary>
    private static void CollectComponentAttributeBindings(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<ComponentAttributeBindingRow>.Builder bindings)
    {
        // WHY: group the collected rows by their enclosing OpenComponent
        // span so the post-processing retag can scan siblings in O(k) per
        // group. InvocationExpressionSyntax is the stable key — each
        // OpenComponent call spans a unique offset in the tree.
        var perOpenGroups = new Dictionary<InvocationExpressionSyntax, List<AttributeBindingScratch>>();

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            var methodName = memberAccess.Name.Identifier.ValueText;
            if (methodName is not ("AddComponentParameter" or "AddAttribute"))
            {
                continue;
            }

            var args = invocation.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            try
            {
                if (!TryExtractParameterName(args[1].Expression, out var paramName))
                {
                    continue;
                }

                var openComponent = FindEnclosingOpenComponent(invocation);
                if (openComponent is null)
                {
                    continue;
                }

                if (!TryResolveChildComponentFullName(openComponent, semanticModel, out var childFqn))
                {
                    continue;
                }

                var parentFqn = ResolveEnclosingComponentFullName(invocation, semanticModel);
                if (parentFqn is null)
                {
                    continue;
                }

                var valueExpression = args[2].Expression;
                var valueExpressionText = valueExpression.ToString();

                string? valueSymbolFqn = null;
                try
                {
                    var info = semanticModel.GetSymbolInfo(valueExpression);
                    var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                    if (symbol is not null)
                    {
                        valueSymbolFqn = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    }
                }
                catch (Exception)
                {
                    // WHY: semantic model best-effort. Unresolvable expressions
                    // still yield a row — yellow > red — with a null symbol.
                }

                var initialKind = ClassifyInitialBindingKind(paramName, childFqn, semanticModel);

                var nameLocation = args[1].Expression.GetLocation().GetMappedLineSpan();
                string usageFile;
                int usageLine;
                int usageColumn;
                var resolved = true;
                string? reason = null;

                if (!string.IsNullOrEmpty(nameLocation.Path)
                    && IsRazorSourceMapping(nameLocation, invocation.SyntaxTree))
                {
                    usageFile = nameLocation.Path;
                    usageLine = nameLocation.StartLinePosition.Line + 1;
                    usageColumn = nameLocation.StartLinePosition.Character + 1;
                }
                else
                {
                    var fallback = invocation.GetLocation().GetMappedLineSpan();
                    if (!string.IsNullOrEmpty(fallback.Path)
                        && IsRazorSourceMapping(fallback, invocation.SyntaxTree))
                    {
                        usageFile = fallback.Path;
                        usageLine = fallback.StartLinePosition.Line + 1;
                        usageColumn = fallback.StartLinePosition.Character + 1;
                    }
                    else
                    {
                        usageFile = invocation.SyntaxTree.FilePath;
                        usageLine = 0;
                        usageColumn = 0;
                    }

                    resolved = false;
                    reason = "attribute binding not mapped to .razor source";
                }

                var scratch = new AttributeBindingScratch(
                    ParentComponentFullName: parentFqn,
                    ChildComponentFullName: childFqn,
                    ParameterName: paramName,
                    BindingKind: initialKind,
                    ValueExpression: valueExpressionText,
                    ValueSymbolFullName: valueSymbolFqn,
                    UsageFile: usageFile,
                    UsageLine: usageLine,
                    UsageColumn: usageColumn,
                    Resolved: resolved,
                    Reason: reason);

                if (!perOpenGroups.TryGetValue(openComponent, out var groupList))
                {
                    groupList = [];
                    perOpenGroups[openComponent] = groupList;
                }

                groupList.Add(scratch);
            }
            catch (Exception ex)
            {
                // WHY: per-invocation degradation — emit a yellow row citing
                // the generated tree file so the diagnostic is visible to
                // downstream tools. Never let a single malformed emission
                // abort the whole walker.
                var loc = invocation.GetLocation().GetMappedLineSpan();
                bindings.Add(new ComponentAttributeBindingRow(
                    ParentComponentFullName: string.Empty,
                    ChildComponentFullName: string.Empty,
                    ParameterName: string.Empty,
                    BindingKind: "parameter",
                    ValueExpression: string.Empty,
                    ValueSymbolFullName: null,
                    UsageFile: string.IsNullOrEmpty(loc.Path) ? invocation.SyntaxTree.FilePath : loc.Path,
                    UsageLine: loc.StartLinePosition.Line + 1,
                    UsageColumn: loc.StartLinePosition.Character + 1,
                    Resolved: false,
                    Reason: $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        foreach (var group in perOpenGroups.Values)
        {
            ApplyBindingRetagPass(group);
            foreach (var scratch in group)
            {
                bindings.Add(scratch.ToRow());
            }
        }
    }

    /// <summary>
    /// Post-processing retag pass: detects <c>{X, XChanged, XExpression}</c>
    /// trios and <c>{X}GetAccessor</c> / <c>{X}SetAccessor</c> /
    /// <c>{X}EventAccessor</c> suffix forms inside a single
    /// <c>OpenComponent</c> group, rewriting their initial <c>parameter</c>
    /// / <c>event-callback</c> classification to the appropriate
    /// <c>bind-*</c> variant.
    /// </summary>
    private static void ApplyBindingRetagPass(List<AttributeBindingScratch> group)
    {
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < group.Count; i++)
        {
            byName[group[i].ParameterName] = i;
        }

        for (var i = 0; i < group.Count; i++)
        {
            var scratch = group[i];
            var name = scratch.ParameterName;

            // WHY: suffix-based accessor form is emitted by the Blazor
            // @bind:get / :set / :event extended syntax. Detect first so it
            // wins over the generic trio pattern when both would match.
            if (name.EndsWith("GetAccessor", StringComparison.Ordinal))
            {
                group[i] = scratch with { BindingKind = "bind-get" };
                continue;
            }

            if (name.EndsWith("SetAccessor", StringComparison.Ordinal))
            {
                group[i] = scratch with { BindingKind = "bind-set" };
                continue;
            }

            if (name.EndsWith("EventAccessor", StringComparison.Ordinal))
            {
                group[i] = scratch with { BindingKind = "bind-event" };
                continue;
            }

            // WHY: trio pattern — a base name `X` has siblings `XChanged`
            // AND `XExpression` in the same OpenComponent block. Retag all
            // three at once; iterate only once per triplet by anchoring on
            // the base name.
            if (name.EndsWith("Changed", StringComparison.Ordinal)
                || name.EndsWith("Expression", StringComparison.Ordinal))
            {
                continue;
            }

            var changedKey = name + "Changed";
            var expressionKey = name + "Expression";
            if (byName.TryGetValue(changedKey, out var changedIdx)
                && byName.TryGetValue(expressionKey, out var expressionIdx))
            {
                group[i] = scratch with { BindingKind = "bind-value" };
                group[changedIdx] = group[changedIdx] with { BindingKind = "bind-event" };
                group[expressionIdx] = group[expressionIdx] with { BindingKind = "bind-get" };
            }
        }
    }

    /// <summary>
    /// Extracts the parameter name from an <c>AddComponentParameter</c> /
    /// <c>AddAttribute</c> arg2: either the string-literal form or a
    /// <c>nameof(T.Prop)</c> invocation whose first argument is a
    /// <see cref="MemberAccessExpressionSyntax"/>.
    /// </summary>
    private static bool TryExtractParameterName(ExpressionSyntax expression, out string parameterName)
    {
        parameterName = string.Empty;

        if (expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            parameterName = literal.Token.ValueText;
            return !string.IsNullOrEmpty(parameterName);
        }

        if (expression is InvocationExpressionSyntax nameofInvocation
            && nameofInvocation.Expression is IdentifierNameSyntax idName
            && string.Equals(idName.Identifier.ValueText, "nameof", StringComparison.Ordinal)
            && nameofInvocation.ArgumentList.Arguments.Count == 1)
        {
            var inner = nameofInvocation.ArgumentList.Arguments[0].Expression;
            switch (inner)
            {
                case MemberAccessExpressionSyntax memberAccess:
                    parameterName = memberAccess.Name.Identifier.ValueText;
                    return !string.IsNullOrEmpty(parameterName);

                case IdentifierNameSyntax bare:
                    parameterName = bare.Identifier.ValueText;
                    return !string.IsNullOrEmpty(parameterName);
            }
        }

        return false;
    }

    /// <summary>
    /// Walks upward from an <c>AddComponentParameter</c> / <c>AddAttribute</c>
    /// call to the nearest enclosing block, then scans preceding sibling
    /// statements for the matching <c>__builder.OpenComponent&lt;T&gt;(seq)</c>
    /// call. Matches on lexical-order precedence (last OpenComponent before
    /// the current invocation wins) — mirrors the Blazor generator's emission
    /// shape where the OpenComponent opens a sub-scope followed by a run of
    /// parameter / attribute calls and a terminating <c>CloseComponent</c>.
    /// </summary>
    private static InvocationExpressionSyntax? FindEnclosingOpenComponent(InvocationExpressionSyntax invocation)
    {
        var block = invocation.FirstAncestorOrSelf<BlockSyntax>();
        if (block is null)
        {
            return null;
        }

        InvocationExpressionSyntax? best = null;
        var invocationSpanStart = invocation.SpanStart;

        foreach (var candidate in block.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (candidate.SpanStart >= invocationSpanStart)
            {
                break;
            }

            if (!TryGetOpenComponentTypeArg(candidate, out _))
            {
                continue;
            }

            best = candidate;
        }

        return best;
    }

    /// <summary>
    /// Resolves the generic type argument of a matched <c>OpenComponent&lt;T&gt;</c>
    /// call to a fully qualified type name via the semantic model. Falls back
    /// to the syntactic short name when semantic resolution fails (yellow row).
    /// </summary>
    private static bool TryResolveChildComponentFullName(
        InvocationExpressionSyntax openComponent,
        SemanticModel semanticModel,
        out string childFullName)
    {
        childFullName = string.Empty;

        if (!TryGetOpenComponentTypeArg(openComponent, out var typeArg))
        {
            return false;
        }

        var info = semanticModel.GetSymbolInfo(typeArg);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is ITypeSymbol typeSymbol)
        {
            childFullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return true;
        }

        // WHY: fall back to the bare short name so the row still lands
        // yellow rather than being dropped — downstream tools can still
        // match by suffix when a sibling parse error broke resolution.
        childFullName = ExtractShortName(typeArg);
        return !string.IsNullOrEmpty(childFullName);
    }

    /// <summary>
    /// Initial classification of a binding before the post-processing retag
    /// pass: <c>event-callback</c> when the parameter name suffix is
    /// <c>Changed</c>, or when the resolved child property type is
    /// <c>EventCallback</c> / <c>EventCallback&lt;T&gt;</c>; <c>parameter</c>
    /// otherwise.
    /// </summary>
    private static string ClassifyInitialBindingKind(
        string parameterName,
        string childComponentFullName,
        SemanticModel semanticModel)
    {
        if (parameterName.EndsWith("Changed", StringComparison.Ordinal))
        {
            return "event-callback";
        }

        // WHY: look up the property on the child symbol so we can tag
        // EventCallback parameters even when their name does not end with
        // "Changed". Best-effort: any lookup failure falls through to the
        // default "parameter" kind.
        try
        {
            var childSymbol = semanticModel.Compilation.GetTypeByMetadataName(
                StripGlobalPrefix(childComponentFullName));
            if (childSymbol is null)
            {
                return "parameter";
            }

            for (var current = childSymbol; current is not null; current = current.BaseType)
            {
                foreach (var member in current.GetMembers(parameterName))
                {
                    if (member is IPropertySymbol property
                        && property.Type is INamedTypeSymbol named
                        && string.Equals(named.Name, "EventCallback", StringComparison.Ordinal))
                    {
                        return "event-callback";
                    }
                }
            }
        }
        catch (Exception)
        {
            // WHY: semantic lookup best-effort — fall through to parameter.
        }

        return "parameter";
    }

    private static string StripGlobalPrefix(string fullyQualifiedName)
    {
        const string GlobalPrefix = "global::";
        return fullyQualifiedName.StartsWith(GlobalPrefix, StringComparison.Ordinal)
            ? fullyQualifiedName[GlobalPrefix.Length..]
            : fullyQualifiedName;
    }

    /// <summary>
    /// Mutable scratch record the walker accumulates into per
    /// <c>OpenComponent</c> group before the retag pass rewrites
    /// <see cref="BindingKind"/> in-place. The final row shape is
    /// <see cref="ComponentAttributeBindingRow"/>.
    /// </summary>
    private sealed record AttributeBindingScratch(
        string ParentComponentFullName,
        string ChildComponentFullName,
        string ParameterName,
        string BindingKind,
        string ValueExpression,
        string? ValueSymbolFullName,
        string UsageFile,
        int UsageLine,
        int UsageColumn,
        bool Resolved,
        string? Reason)
    {
        public ComponentAttributeBindingRow ToRow() => new(
            ParentComponentFullName: ParentComponentFullName,
            ChildComponentFullName: ChildComponentFullName,
            ParameterName: ParameterName,
            BindingKind: BindingKind,
            ValueExpression: ValueExpression,
            ValueSymbolFullName: ValueSymbolFullName,
            UsageFile: UsageFile,
            UsageLine: UsageLine,
            UsageColumn: UsageColumn,
            Resolved: Resolved,
            Reason: Reason);
    }

    // WHY: lifecycle hook list per Phase 2 spec batch-02 contract. Methods
    // matching one of these names are routed into the LifecycleOverrides
    // bucket; everything else lands in Methods. Static so the array allocates
    // once at JIT time.
    private static readonly HashSet<string> LifecycleMethodNames = new(StringComparer.Ordinal)
    {
        "OnInitializedAsync",
        "OnInitialized",
        "OnParametersSetAsync",
        "OnParametersSet",
        "OnAfterRenderAsync",
        "OnAfterRender",
        "SetParametersAsync",
        "ShouldRender",
        "Dispose",
        "DisposeAsync",
    };

    private static void CollectPropertyMember(
        IPropertySymbol property,
        HashSet<string> seenPropertyNames,
        ImmutableArray<ComponentApiRow.ComponentParameterRow>.Builder parameters,
        ImmutableArray<ComponentApiRow.ComponentEventRow>.Builder events,
        ImmutableArray<ComponentApiRow.ComponentInjectRow>.Builder injects,
        ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow>.Builder cascadingParameters,
        ImmutableArray<ComponentFragmentRow>.Builder fragments,
        string componentFullName,
        string? declarationFile,
        ImmutableArray<CascadingValueConsumerRow>.Builder cascadingConsumers)
    {
        var hasParameter = false;
        var hasInject = false;
        var hasCascadingParameter = false;
        var hasEditorRequired = false;
        var hasSupplyFromQuery = false;
        var capturesUnmatchedValues = false;
        string? cascadeName = null;

        foreach (var attribute in property.GetAttributes())
        {
            if (IsAttribute(attribute.AttributeClass, "ParameterAttribute"))
            {
                hasParameter = true;
                // B4: [Parameter(CaptureUnmatchedValues = true)]
                foreach (var named in attribute.NamedArguments)
                {
                    if (string.Equals(named.Key, "CaptureUnmatchedValues", StringComparison.Ordinal)
                        && named.Value.Value is bool b
                        && b)
                    {
                        capturesUnmatchedValues = true;
                    }
                }
            }
            else if (IsAttribute(attribute.AttributeClass, "InjectAttribute"))
            {
                hasInject = true;
            }
            else if (IsAttribute(attribute.AttributeClass, "CascadingParameterAttribute"))
            {
                // B1: [CascadingParameter]
                hasCascadingParameter = true;
                foreach (var named in attribute.NamedArguments)
                {
                    if (string.Equals(named.Key, "Name", StringComparison.Ordinal)
                        && named.Value.Value is string s)
                    {
                        cascadeName = s;
                    }
                }
            }
            else if (IsAttribute(attribute.AttributeClass, "EditorRequiredAttribute"))
            {
                hasEditorRequired = true;
            }
            else if (IsAttribute(attribute.AttributeClass, "SupplyParameterFromQueryAttribute"))
            {
                hasSupplyFromQuery = true;
            }
        }

        if (!hasParameter && !hasInject && !hasCascadingParameter)
        {
            return;
        }

        if (!seenPropertyNames.Add(property.Name))
        {
            return;
        }

        var typeFqn = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (hasParameter)
        {
            var isEventCallback = IsEventCallbackType(property.Type);
            if (isEventCallback)
            {
                events.Add(new ComponentApiRow.ComponentEventRow(
                    Name: property.Name,
                    TypeFullName: typeFqn,
                    IsPlainEvent: false));
            }
            else if (IsRenderFragmentType(property.Type, out var isNonGeneric, out var contextTypeName))
            {
                // A1: [Parameter] RenderFragment / RenderFragment<T> → Fragments bucket.
                // Takes priority over the plain ComponentParameterRow branch — the slot
                // is not a scalar parameter from a query/binding perspective.
                fragments.Add(new ComponentFragmentRow(
                    SlotName: property.Name,
                    ComponentFullName: componentFullName,
                    IsNonGeneric: isNonGeneric,
                    ContextTypeName: contextTypeName,
                    DeclarationFile: declarationFile,
                    Resolved: true,
                    Reason: null));
            }
            else
            {
                parameters.Add(new ComponentApiRow.ComponentParameterRow(
                    Name: property.Name,
                    TypeFullName: typeFqn,
                    HasSetter: property.SetMethod is not null,
                    IsEventCallback: false,
                    IsEditorRequired: hasEditorRequired,
                    IsSupplyFromQuery: hasSupplyFromQuery,
                    CapturesUnmatchedValues: capturesUnmatchedValues));
            }
        }

        if (hasCascadingParameter)
        {
            var isNullable = property.Type.NullableAnnotation == NullableAnnotation.Annotated;
            cascadingParameters.Add(new ComponentApiRow.ComponentCascadingParameterRow(
                Name: property.Name,
                TypeFullName: typeFqn,
                CascadeName: cascadeName,
                IsNullable: isNullable));

            // WHY: parallel emission into the per-project consumer union —
            // feeds get_cascading_chain without forcing it to unpack each
            // ComponentApiRow's nested CascadingParameters bucket. The nested
            // bucket stays authoritative for get_component_api.
            cascadingConsumers.Add(new CascadingValueConsumerRow(
                ConsumerComponentFullName: componentFullName,
                PropertyName: property.Name,
                PropertyTypeFullName: typeFqn,
                CascadeName: cascadeName,
                IsNullable: isNullable));
        }

        if (hasInject)
        {
            injects.Add(new ComponentApiRow.ComponentInjectRow(
                ServiceFullName: typeFqn,
                PropertyName: property.Name));
        }
    }

    private static void CollectMethodMember(
        IMethodSymbol method,
        HashSet<string> seenMethodSignatures,
        ImmutableArray<ComponentApiRow.ComponentMethodRow>.Builder methods,
        ImmutableArray<ComponentApiRow.ComponentMethodRow>.Builder lifecycleOverrides)
    {
        // WHY: only ordinary, user-authored methods. Constructors, accessors,
        // and Roslyn-generated implicit methods are skipped — the field/event
        // accessor explosion would otherwise pollute the bucket. Razor
        // generator output is also marked IsImplicitlyDeclared.
        if (method.MethodKind != MethodKind.Ordinary)
        {
            return;
        }

        if (method.IsImplicitlyDeclared)
        {
            return;
        }

        if (method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
        {
            return;
        }

        // WHY: signature key includes parameter type FQNs so overloaded methods
        // (e.g. SetParametersAsync(...) on a base + override) are deduped per
        // signature, not per name.
        var paramTypeFqns = ImmutableArray.CreateBuilder<string>(method.Parameters.Length);
        foreach (var p in method.Parameters)
        {
            paramTypeFqns.Add(p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }

        var signatureKey = method.Name + "(" + string.Join(",", paramTypeFqns) + ")";
        if (!seenMethodSignatures.Add(signatureKey))
        {
            return;
        }

        var returnFqn = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var isLifecycle = LifecycleMethodNames.Contains(method.Name);
        var doc = TryParseDocComment(method);

        var row = new ComponentApiRow.ComponentMethodRow(
            Name: method.Name,
            ReturnTypeFullName: returnFqn,
            ParameterTypeFullNames: paramTypeFqns.MoveToImmutable(),
            IsLifecycle: isLifecycle,
            DocComment: doc);

        if (isLifecycle)
        {
            lifecycleOverrides.Add(row);
        }
        else
        {
            methods.Add(row);
        }
    }

    private static void CollectEventMember(
        IEventSymbol eventSymbol,
        HashSet<string> seenEventNames,
        ImmutableArray<ComponentApiRow.ComponentEventRow>.Builder events)
    {
        // B7: plain .NET event declarations — public only.
        if (eventSymbol.DeclaredAccessibility != Accessibility.Public)
        {
            return;
        }

        if (!seenEventNames.Add(eventSymbol.Name))
        {
            return;
        }

        events.Add(new ComponentApiRow.ComponentEventRow(
            Name: eventSymbol.Name,
            TypeFullName: eventSymbol.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsPlainEvent: true));
    }

    private static void CollectFieldMember(
        IFieldSymbol field,
        HashSet<string> seenFieldNames,
        ImmutableArray<ComponentApiRow.ComponentFieldRow>.Builder fields)
    {
        if (field.IsImplicitlyDeclared)
        {
            return;
        }

        // WHY: backing fields for auto-properties + event delegates surface
        // here as IsImplicitlyDeclared=false in some Roslyn versions. Filter
        // by AssociatedSymbol so we don't double-emit them.
        if (field.AssociatedSymbol is not null)
        {
            return;
        }

        if (field.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
        {
            return;
        }

        if (!seenFieldNames.Add(field.Name))
        {
            return;
        }

        fields.Add(new ComponentApiRow.ComponentFieldRow(
            Name: field.Name,
            TypeFullName: field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            DocComment: TryParseDocComment(field)));
    }

    private static ImmutableArray<ClassAttributeRow> CollectClassAttributes(INamedTypeSymbol symbol)
    {
        var builder = ImmutableArray.CreateBuilder<ClassAttributeRow>();
        foreach (var attribute in symbol.GetAttributes())
        {
            var attrClass = attribute.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            // WHY: skip Razor-generated framework attributes — RouteAttribute
            // is already surfaced via the page table; the rest are compiler
            // metadata noise. Anything else (Authorize, StreamRendering, user
            // attributes) is forwarded.
            var ns = attrClass.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            if (ns.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal)
                || ns.StartsWith("System.Diagnostics", StringComparison.Ordinal))
            {
                continue;
            }

            string? argumentsJson = null;
            if (attribute.ConstructorArguments.Length > 0)
            {
                try
                {
                    var values = new object?[attribute.ConstructorArguments.Length];
                    for (var i = 0; i < attribute.ConstructorArguments.Length; i++)
                    {
                        values[i] = attribute.ConstructorArguments[i].Value;
                    }

                    argumentsJson = JsonSerializer.Serialize(values, ClassAttributeJsonOptions);
                }
                catch (NotSupportedException)
                {
                    // WHY: TypedConstant.Value can be a Type / array tree that
                    // System.Text.Json refuses — yellow > red, drop the args
                    // payload but keep the attribute name.
                    argumentsJson = null;
                }
                catch (JsonException)
                {
                    argumentsJson = null;
                }
            }

            builder.Add(new ClassAttributeRow(
                AttributeName: attrClass.Name,
                ArgumentsJson: argumentsJson));
        }

        return builder.ToImmutable();
    }

    private static readonly JsonSerializerOptions ClassAttributeJsonOptions = new()
    {
        WriteIndented = false,
    };

    private static ImmutableArray<GenericConstraintRow> CollectGenericConstraints(INamedTypeSymbol symbol)
    {
        if (symbol.TypeParameters.Length == 0)
        {
            return ImmutableArray<GenericConstraintRow>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<GenericConstraintRow>(symbol.TypeParameters.Length);
        foreach (var tp in symbol.TypeParameters)
        {
            var constraintNames = ImmutableArray.CreateBuilder<string>(tp.ConstraintTypes.Length);
            foreach (var ct in tp.ConstraintTypes)
            {
                constraintNames.Add(ct.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }

            builder.Add(new GenericConstraintRow(
                TypeParameterName: tp.Name,
                ConstraintNames: constraintNames.MoveToImmutable(),
                HasNew: tp.HasConstructorConstraint,
                HasClass: tp.HasReferenceTypeConstraint,
                HasStruct: tp.HasValueTypeConstraint));
        }

        return builder.MoveToImmutable();
    }

    private static DocCommentRow? TryParseDocComment(ISymbol symbol)
    {
        // WHY: GetDocumentationCommentXml returns the wrapped <member>...</member>
        // payload (or empty when absent). Parse defensively — malformed XML on
        // any single member must NOT abort the walker.
        string xml;
        try
        {
            xml = symbol.GetDocumentationCommentXml() ?? string.Empty;
        }
        catch (Exception)
        {
            // WHY: Roslyn occasionally throws when the XML doc producer hits a
            // partial declaration with a stale source map — yellow > red.
            return null;
        }

        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        var root = doc.Root;
        if (root is null)
        {
            return null;
        }

        var summary = ReadElementText(root, "summary");
        var returns = ReadElementText(root, "returns");
        var remarks = ReadElementText(root, "remarks");

        var paramsBuilder = ImmutableArray.CreateBuilder<DocCommentParamRow>();
        foreach (var paramElement in root.Elements("param"))
        {
            var name = paramElement.Attribute("name")?.Value ?? string.Empty;
            var text = NormalizeWhitespace(paramElement.Value);
            paramsBuilder.Add(new DocCommentParamRow(name, text));
        }

        if (summary is null && returns is null && remarks is null && paramsBuilder.Count == 0)
        {
            return null;
        }

        return new DocCommentRow(
            Summary: summary,
            Returns: returns,
            Remarks: remarks,
            Params: paramsBuilder.ToImmutable());
    }

    private static string? ReadElementText(XElement root, string name)
    {
        var element = root.Element(name);
        if (element is null)
        {
            return null;
        }

        var text = NormalizeWhitespace(element.Value);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string NormalizeWhitespace(string raw)
    {
        // WHY: XML doc text is line-wrapped + indented; collapse runs of whitespace
        // (incl. newlines) to single spaces so the round-trip JSON shape stays compact.
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(raw.Length);
        var prevWasSpace = false;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevWasSpace)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevWasSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Tolerant attribute-class matcher. Returns <see langword="true"/> when
    /// <paramref name="attributeClass"/> is non-null and its simple name matches
    /// <paramref name="fqnSuffix"/> (e.g. <c>ParameterAttribute</c>). Accepts a
    /// suffix form as well (<c>Components.ParameterAttribute</c>) by checking
    /// the display string.
    /// </summary>
    private static bool IsAttribute(INamedTypeSymbol? attributeClass, string fqnSuffix)
    {
        if (attributeClass is null)
        {
            return false;
        }

        if (string.Equals(attributeClass.Name, fqnSuffix, StringComparison.Ordinal))
        {
            return true;
        }

        var fqn = attributeClass.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fqn.EndsWith(fqnSuffix, StringComparison.Ordinal);
    }

    private static bool IsEventCallbackType(ITypeSymbol type)
    {
        // WHY: covers both the non-generic EventCallback and the generic
        // EventCallback<T> — matching the fully qualified name prefix is
        // cheaper than a metadata lookup and tolerates the nested generic arg.
        var fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fqn.StartsWith("global::Microsoft.AspNetCore.Components.EventCallback", StringComparison.Ordinal)
            || fqn.StartsWith("Microsoft.AspNetCore.Components.EventCallback", StringComparison.Ordinal);
    }

    private static bool IsRenderFragmentType(
        ITypeSymbol type,
        out bool isNonGeneric,
        out string? contextTypeName)
    {
        // WHY: Match by fully qualified metadata name rather than display-string
        // prefix alone because `RenderFragment` and `RenderFragment<T>` collapse
        // to similar prefixes under SymbolDisplayFormat. Use INamedTypeSymbol's
        // Name/Arity to discriminate.
        isNonGeneric = false;
        contextTypeName = null;

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        if (!string.Equals(named.Name, "RenderFragment", StringComparison.Ordinal))
        {
            return false;
        }

        var ns = named.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (!string.Equals(ns, "Microsoft.AspNetCore.Components", StringComparison.Ordinal))
        {
            return false;
        }

        if (named.Arity == 0)
        {
            isNonGeneric = true;
            return true;
        }

        if (named.Arity == 1 && named.TypeArguments.Length == 1)
        {
            contextTypeName = named.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return true;
        }

        return false;
    }

    private static bool TryGetEventCallbackFactoryCreateHandlerArg(
        InvocationExpressionSyntax invocation,
        out ArgumentSyntax handlerArg)
    {
        // WHY: out param must be initialised on all return paths; the `true`
        // return contract guarantees callers only dereference handlerArg when
        // this method returned true, and every `return true` below assigns a
        // real value before the return.
        handlerArg = null!;

        // Match `<receiver>.Create(...)` or `<receiver>.Create<T>(...)` where the
        // receiver path ends with `EventCallback.Factory`. The generator emits
        // fully qualified `global::Microsoft.AspNetCore.Components.EventCallback.Factory.Create`
        // so a suffix match on the member-access chain is sufficient.
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        var methodName = memberAccess.Name switch
        {
            GenericNameSyntax g => g.Identifier.ValueText,
            IdentifierNameSyntax i => i.Identifier.ValueText,
            _ => null,
        };

        if (!string.Equals(methodName, "Create", StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsEventCallbackFactoryReceiver(memberAccess.Expression))
        {
            return false;
        }

        var args = invocation.ArgumentList.Arguments;
        if (args.Count < 2)
        {
            return false;
        }

        // WHY: signature is Create(object receiver, <handler>) — skip the first arg
        // unconditionally. It is almost always `this`, but we never inspect it.
        handlerArg = args[1];
        return true;
    }

    private static bool IsEventCallbackFactoryReceiver(ExpressionSyntax expression)
    {
        // WHY: match any expression whose right-most two name segments are
        // `EventCallback.Factory`. Covers `EventCallback.Factory`,
        // `Components.EventCallback.Factory`, and the fully qualified
        // `global::Microsoft.AspNetCore.Components.EventCallback.Factory`.
        if (expression is not MemberAccessExpressionSyntax outer)
        {
            return false;
        }

        if (outer.Name.Identifier.ValueText != "Factory")
        {
            return false;
        }

        return outer.Expression switch
        {
            MemberAccessExpressionSyntax inner => inner.Name.Identifier.ValueText == "EventCallback",
            IdentifierNameSyntax ident => ident.Identifier.ValueText == "EventCallback",
            _ => false,
        };
    }

    private static string ExtractHandlerShortName(ExpressionSyntax expression)
    {
        // WHY: the Razor generator usually emits the bare identifier of the
        // handler method (`HandleValueChanged`), but it may also emit a
        // member-access chain (`this.HandleValueChanged` or a qualified
        // base-class reference). Always return the right-most simple name.
        var current = expression;
        while (true)
        {
            switch (current)
            {
                case MemberAccessExpressionSyntax member:
                    current = member.Name;
                    continue;
                case MemberBindingExpressionSyntax binding:
                    current = binding.Name;
                    continue;
                case GenericNameSyntax generic:
                    return generic.Identifier.ValueText;
                case IdentifierNameSyntax identifier:
                    return identifier.Identifier.ValueText;
                default:
                    return current.ToString();
            }
        }
    }

    private static FileLinePositionSpan ResolveHandlerLocation(
        InvocationExpressionSyntax invocation,
        ArgumentSyntax handlerArg)
    {
        // 1. Try the handler argument expression itself — the handler identifier
        // is user-authored and typically mapped directly back to the .razor line
        // via the #line directive wrapping the attribute value.
        var mapped = handlerArg.Expression.GetLocation().GetMappedLineSpan();
        if (IsRazorSourceMapping(mapped, invocation.SyntaxTree))
        {
            return mapped;
        }

        // 2. Try the invocation as a whole (sometimes the generator wraps only
        // part of the expression in #line, leaving the call-site mapped).
        mapped = invocation.GetLocation().GetMappedLineSpan();
        if (IsRazorSourceMapping(mapped, invocation.SyntaxTree))
        {
            return mapped;
        }

        // 3. Walk enclosing statements like ResolveUsageLocation does — covers the
        // case where the Create call sits inside a synthesized `#line hidden` block
        // and the nearest mapped token is a sibling statement.
        var ancestor = invocation.FirstAncestorOrSelf<StatementSyntax>();
        while (ancestor is not null)
        {
            if (TryFirstRazorMapping(ancestor, invocation.SyntaxTree, out var stmtMapped))
            {
                return stmtMapped;
            }

            ancestor = ancestor.Parent?.FirstAncestorOrSelf<StatementSyntax>();
        }

        // 4. Last resort — return the (unmapped) invocation span; caller flags yellow.
        return invocation.GetLocation().GetMappedLineSpan();
    }

    private static string? ResolveEnclosingComponentShortName(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var classDecl = invocation.FirstAncestorOrSelf<ClassDeclarationSyntax>();
        if (classDecl is null)
        {
            return null;
        }

        if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
        {
            return classDecl.Identifier.ValueText;
        }

        return symbol.Name;
    }

    private static FileLinePositionSpan ResolveUsageLocation(
        InvocationExpressionSyntax openComponentCall,
        TypeSyntax typeArg)
    {
        // 1. Try the type argument — works only if the generator emitted the
        // type reference inside a #line region mapped to a .razor file (rare).
        var mapped = typeArg.GetLocation().GetMappedLineSpan();
        if (IsRazorSourceMapping(mapped, openComponentCall.SyntaxTree))
        {
            return mapped;
        }

        // 2. Walk forward through sibling statements in any ancestor block, taking
        // the first descendant that is remapped to a .razor source. The emitted
        // pattern is:
        //   __builder.OpenComponent<T>(seq);
        //   __builder.AddComponentParameter(seq, nameof(T.Prop), <user expr>);   <-- mapped
        // The first such mapping is the component tag's line in the source.
        var ancestor = openComponentCall.FirstAncestorOrSelf<StatementSyntax>();
        while (ancestor is not null)
        {
            if (ancestor.Parent is BlockSyntax block)
            {
                var startIndex = block.Statements.IndexOf(ancestor);
                if (startIndex >= 0)
                {
                    for (var i = startIndex + 1; i < block.Statements.Count; i++)
                    {
                        if (TryFirstRazorMapping(block.Statements[i], openComponentCall.SyntaxTree, out var siblingMapped))
                        {
                            return siblingMapped;
                        }
                    }
                }
            }

            ancestor = ancestor.Parent?.FirstAncestorOrSelf<StatementSyntax>();
        }

        // 3. Scan the whole enclosing block's descendants as a safety net.
        var containingBlock = openComponentCall.FirstAncestorOrSelf<BlockSyntax>();
        if (containingBlock is not null
            && TryFirstRazorMapping(containingBlock, openComponentCall.SyntaxTree, out var blockMapped))
        {
            return blockMapped;
        }

        // 4. Last resort — the raw invocation mapped location (points back at the
        // generated file itself, flagged as yellow by the caller).
        return openComponentCall.GetLocation().GetMappedLineSpan();
    }

    private static bool TryFirstRazorMapping(
        SyntaxNode node,
        SyntaxTree treeRoot,
        out FileLinePositionSpan mapped)
    {
        foreach (var descendant in node.DescendantNodesAndTokens())
        {
            var location = descendant.GetLocation();
            if (location is null)
            {
                continue;
            }

            var candidate = location.GetMappedLineSpan();
            if (IsRazorSourceMapping(candidate, treeRoot))
            {
                mapped = candidate;
                return true;
            }
        }

        mapped = default;
        return false;
    }

    /// <summary>
    /// C9 walker: collects <see cref="RenderModeRow"/> rows from two sources
    /// inside a single Razor-generated <see cref="SyntaxTree"/>.
    /// <list type="number">
    ///   <item><description>
    ///     <b>Class-level:</b> every <see cref="ClassDeclarationSyntax"/> in
    ///     the tree has its <see cref="INamedTypeSymbol.GetAttributes"/>
    ///     scanned for <c>RenderModeInteractiveServerAttribute</c> /
    ///     <c>RenderModeInteractiveWebAssemblyAttribute</c> /
    ///     <c>RenderModeInteractiveAutoAttribute</c>. Matched attributes emit
    ///     rows with <see cref="RenderModeRow.UsageFile"/>=<see langword="null"/>.
    ///     Dedupes across partial declarations via the shared
    ///     <paramref name="seenClassLevelFqns"/> set.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Per-usage override:</b> every <see cref="InvocationExpressionSyntax"/>
    ///     whose semantic target is
    ///     <c>Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder.AddComponentRenderMode</c>
    ///     is paired with its enclosing <c>OpenComponent&lt;T&gt;</c> call to
    ///     recover the target component FQN, then the mode-expression argument
    ///     is classified against the well-known set
    ///     (<c>new InteractiveServerRenderMode()</c> / <c>RenderMode.InteractiveServer</c>
    ///     and friends). Unrecognized expressions land as yellow rows with
    ///     <see cref="RenderModeRow.DeclaredMode"/>=<see langword="null"/> and
    ///     a <see cref="RenderModeRow.Reason"/> citing the expression text.
    ///   </description></item>
    /// </list>
    /// </summary>
    private static void CollectRenderModes(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<RenderModeRow>.Builder rows,
        HashSet<string> seenClassLevelFqns)
    {
        // WHY: class-level first — deterministic ordering makes the Tier 2
        // round-trip stable and lets the rule engine rely on class rows
        // appearing before per-usage rows for the same component in the
        // solution-wide union (not a hard requirement, but documented).
        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            {
                continue;
            }

            // WHY: render mode is a Blazor-component-only concept. Skip
            // anything that isn't a ComponentBase descendant so we don't
            // emit rows for helper classes that happen to carry an
            // arbitrary attribute with a matching suffix.
            if (!InheritsComponentBase(symbol))
            {
                continue;
            }

            var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!seenClassLevelFqns.Add(fullName))
            {
                continue;
            }

            foreach (var attribute in symbol.GetAttributes())
            {
                var attrClass = attribute.AttributeClass;
                if (attrClass is null)
                {
                    continue;
                }

                var mode = ClassifyRenderModeAttributeShortName(attrClass.Name);
                if (mode is null)
                {
                    continue;
                }

                rows.Add(new RenderModeRow(
                    ComponentFullName: fullName,
                    DeclaredMode: mode,
                    UsageFile: null,
                    UsageLine: 0,
                    UsageColumn: 0,
                    Resolved: true,
                    Reason: null));
            }
        }

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            if (!string.Equals(memberAccess.Name.Identifier.ValueText, "AddComponentRenderMode", StringComparison.Ordinal))
            {
                continue;
            }

            if (invocation.ArgumentList.Arguments.Count < 1)
            {
                continue;
            }

            // WHY: semantic verification — AddComponentRenderMode is a
            // RenderTreeBuilder instance method. Match on the declaring
            // type so user code defining a same-named helper does not
            // leak into the index.
            IMethodSymbol? methodSymbol = null;
            try
            {
                var info = semanticModel.GetSymbolInfo(invocation);
                methodSymbol = (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
            }
            catch (Exception)
            {
                // WHY: semantic lookup is best-effort — Roslyn may fail on broken siblings or stale snapshots;
                // skip this invocation rather than emit a spurious row. Static method cannot log.
                continue;
            }

            if (methodSymbol is null)
            {
                continue;
            }

            var containingType = methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!string.Equals(
                    containingType,
                    "global::Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder",
                    StringComparison.Ordinal))
            {
                continue;
            }

            var openComponent = FindEnclosingOpenComponent(invocation);
            if (openComponent is null)
            {
                continue;
            }

            if (!TryResolveChildComponentFullName(openComponent, semanticModel, out var childFqn))
            {
                continue;
            }

            var modeExpression = invocation.ArgumentList.Arguments[0].Expression;
            var (declaredMode, classifyReason) = ClassifyRenderModeExpression(modeExpression);

            var mapped = invocation.GetLocation().GetMappedLineSpan();
            string? usageFile;
            int usageLine;
            int usageColumn;
            var resolved = classifyReason is null;
            var reason = classifyReason;

            if (!string.IsNullOrEmpty(mapped.Path)
                && IsRazorSourceMapping(mapped, invocation.SyntaxTree))
            {
                usageFile = mapped.Path;
                usageLine = mapped.StartLinePosition.Line + 1;
                usageColumn = mapped.StartLinePosition.Character + 1;
            }
            else
            {
                // WHY: yellow — the AddComponentRenderMode emission was not
                // mapped back to a .razor source line. Fall back to the
                // generated tree file path so downstream callers still get
                // a citation they can inspect.
                usageFile = invocation.SyntaxTree.FilePath;
                usageLine = 0;
                usageColumn = 0;
                resolved = false;
                reason ??= "render mode override not mapped to .razor source";
            }

            rows.Add(new RenderModeRow(
                ComponentFullName: childFqn,
                DeclaredMode: declaredMode,
                UsageFile: usageFile,
                UsageLine: usageLine,
                UsageColumn: usageColumn,
                Resolved: resolved,
                Reason: reason));
        }
    }

    /// <summary>
    /// Maps a <c>[RenderMode*]</c> attribute class short-name to the
    /// three-valued mode vocabulary. Returns <see langword="null"/> for
    /// anything that is not a recognized built-in render-mode attribute.
    /// </summary>
    private static string? ClassifyRenderModeAttributeShortName(string shortName) => shortName switch
    {
        "RenderModeInteractiveServerAttribute" => "InteractiveServer",
        "RenderModeInteractiveWebAssemblyAttribute" => "InteractiveWebAssembly",
        "RenderModeInteractiveAutoAttribute" => "InteractiveAuto",
        _ => null,
    };

    /// <summary>
    /// Classifies the argument expression passed to
    /// <c>RenderTreeBuilder.AddComponentRenderMode(renderMode)</c>. Matches
    /// the two canonical shapes the Blazor compiler emits for
    /// <c>@rendermode="InteractiveServer"</c> markup:
    /// <list type="bullet">
    ///   <item><description><c>new InteractiveServerRenderMode()</c> / <c>new InteractiveWebAssemblyRenderMode()</c> / <c>new InteractiveAutoRenderMode()</c></description></item>
    ///   <item><description><c>RenderMode.InteractiveServer</c> / <c>RenderMode.InteractiveWebAssembly</c> / <c>RenderMode.InteractiveAuto</c> member accesses</description></item>
    /// </list>
    /// </summary>
    /// <returns>
    /// A tuple of (<c>DeclaredMode</c>, <c>Reason</c>). When the expression
    /// matches a well-known shape, <c>DeclaredMode</c> is the mode string and
    /// <c>Reason</c> is <see langword="null"/>. Otherwise <c>DeclaredMode</c>
    /// is <see langword="null"/> and <c>Reason</c> carries a description of
    /// the unrecognized expression so the caller can emit a yellow row.
    /// </returns>
    private static (string? DeclaredMode, string? Reason) ClassifyRenderModeExpression(ExpressionSyntax expression)
    {
        // Peel a single layer of parentheses so `(new InteractiveServerRenderMode())`
        // maps identically to the unwrapped form.
        var stripped = expression;
        while (stripped is ParenthesizedExpressionSyntax parenthesized)
        {
            stripped = parenthesized.Expression;
        }

        switch (stripped)
        {
            case ObjectCreationExpressionSyntax creation:
                {
                    var typeName = ExtractShortName(creation.Type);
                    var mode = typeName switch
                    {
                        "InteractiveServerRenderMode" => "InteractiveServer",
                        "InteractiveWebAssemblyRenderMode" => "InteractiveWebAssembly",
                        "InteractiveAutoRenderMode" => "InteractiveAuto",
                        _ => null,
                    };

                    // WHY: constructors with arguments (e.g.
                    // `new InteractiveServerRenderMode(prerender: false)`)
                    // still map to the same mode vocabulary — the args only
                    // control prerendering, not the mode identity.
                    return mode is not null
                        ? (mode, null)
                        : InferModeFromExpressionText(expression);
                }

            case MemberAccessExpressionSyntax member:
                {
                    var memberName = member.Name.Identifier.ValueText;
                    var mode = memberName switch
                    {
                        "InteractiveServer" => "InteractiveServer",
                        "InteractiveWebAssembly" => "InteractiveWebAssembly",
                        "InteractiveAuto" => "InteractiveAuto",
                        _ => null,
                    };

                    return mode is not null
                        ? (mode, null)
                        : InferModeFromExpressionText(expression);
                }

            default:
                return InferModeFromExpressionText(expression);
        }
    }

    /// <summary>
    /// Last-resort heuristic: scans the expression's text representation for
    /// a substring containing one of the three Interactive mode names. Custom
    /// factories, conditional expressions, and helper methods that embed the
    /// mode name in their text will match here. The result is marked
    /// <c>Resolved=true</c> with a reason tag so downstream consumers know
    /// the classification was inferred, not structurally verified.
    /// Completely unrecognizable expressions still fall to yellow.
    /// </summary>
    private static (string? DeclaredMode, string? Reason) InferModeFromExpressionText(ExpressionSyntax expression)
    {
        var text = expression.ToString();

        // WHY: check order is arbitrary — the three mode names are
        // mutually exclusive substrings ("InteractiveAuto" does not
        // contain "InteractiveServer" or "InteractiveWebAssembly").
        if (text.Contains("InteractiveServer", StringComparison.Ordinal))
        {
            return ("InteractiveServer", "inferred from expression text");
        }

        if (text.Contains("InteractiveWebAssembly", StringComparison.Ordinal))
        {
            return ("InteractiveWebAssembly", "inferred from expression text");
        }

        if (text.Contains("InteractiveAuto", StringComparison.Ordinal))
        {
            return ("InteractiveAuto", "inferred from expression text");
        }

        return (null, $"unrecognized render mode expression: {expression}");
    }

    /// <summary>
    /// Eliminates cross-project duplicate <see cref="RenderModeRow"/> entries
    /// that arise when a shared component appears in multiple project
    /// compilations. Per-tree dedup in <c>CollectRenderModes</c> handles
    /// intra-project duplicates; this pass catches cross-project ones at
    /// fold time using a composite key of all identity-bearing fields.
    /// </summary>
    internal static ImmutableArray<RenderModeRow> DeduplicateRenderModes(
        ImmutableArray<RenderModeRow>.Builder rows)
    {
        if (rows.Count == 0)
        {
            return ImmutableArray<RenderModeRow>.Empty;
        }

        var seen = new HashSet<(string ComponentFullName, string? DeclaredMode, string? UsageFile, int UsageLine, int UsageColumn)>();
        var deduped = ImmutableArray.CreateBuilder<RenderModeRow>(rows.Count);
        foreach (var row in rows)
        {
            var key = (row.ComponentFullName, row.DeclaredMode, row.UsageFile, row.UsageLine, row.UsageColumn);
            if (seen.Add(key))
            {
                deduped.Add(row);
            }
        }

        return deduped.ToImmutable();
    }

    /// <summary>
    /// C10 walker — NavLink usage sites. Scans a Razor-generated
    /// <see cref="SyntaxNode"/> for <c>OpenComponent&lt;NavLink&gt;(seq)</c>
    /// calls and pairs each with the sibling
    /// <c>AddAttribute(seq, "href", expr)</c> /
    /// <c>AddComponentParameter(seq, "Href", expr)</c> emission within the
    /// same enclosing block. String-literal hrefs land resolved; any other
    /// expression shape (interpolation, concatenation, member access) lands
    /// yellow with a <see cref="NavLinkUsageRow.Reason"/> citing the
    /// degradation. External URLs (<c>http://</c>, <c>https://</c>,
    /// <c>mailto:</c>, <c>#</c>, <c>javascript:</c>) and any href that does
    /// not start with <c>/</c> are filtered at walker time — dead-route
    /// classification only cares about in-app relative paths.
    /// </summary>
    private static void CollectNavLinkUsages(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<NavLinkUsageRow>.Builder rows)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!TryGetOpenComponentTypeArg(invocation, out var typeArg))
            {
                continue;
            }

            // WHY: short-name match first so non-NavLink OpenComponent calls
            // skip straight past without paying for semantic resolution.
            var shortName = ExtractShortName(typeArg);
            if (!string.Equals(shortName, "NavLink", StringComparison.Ordinal))
            {
                continue;
            }

            // WHY: semantic confirmation — ensures it's the Blazor Routing
            // NavLink, not a user-defined type that happens to share the name.
            // Best-effort: a failed lookup still emits a yellow row because
            // yellow > red.
            var typeInfo = semanticModel.GetSymbolInfo(typeArg);
            var typeSymbol = typeInfo.Symbol ?? typeInfo.CandidateSymbols.FirstOrDefault();
            if (typeSymbol is not null)
            {
                var containingNs = typeSymbol.ContainingNamespace?.ToDisplayString();
                if (containingNs is not null
                    && !containingNs.StartsWith("Microsoft.AspNetCore.Components", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            var (hrefExpression, hrefLiteral, hrefResolved) = ExtractNavLinkHref(invocation);
            if (hrefExpression is null)
            {
                // WHY: no href attribute emitted at all — e.g. a NavLink used
                // purely for its active-class side effect. Not a dead-route
                // candidate; skip.
                continue;
            }

            if (hrefResolved)
            {
                // WHY: filter external URLs and non-relative hrefs. Dead-route
                // classification only operates on in-app paths, and emitting
                // rows for external links wastes Tier 2 storage.
                if (!IsInAppHref(hrefLiteral))
                {
                    continue;
                }
            }

            var containingFqn = ResolveEnclosingComponentFullName(invocation, semanticModel) ?? string.Empty;

            var mapped = hrefExpression.GetLocation().GetMappedLineSpan();
            string usageFile;
            int usageLine;
            var resolved = hrefResolved;
            string? reason = hrefResolved ? null : "interpolated href";

            if (!string.IsNullOrEmpty(mapped.Path)
                && IsRazorSourceMapping(mapped, invocation.SyntaxTree))
            {
                usageFile = mapped.Path;
                usageLine = mapped.StartLinePosition.Line + 1;
            }
            else
            {
                var fallback = invocation.GetLocation().GetMappedLineSpan();
                if (!string.IsNullOrEmpty(fallback.Path)
                    && IsRazorSourceMapping(fallback, invocation.SyntaxTree))
                {
                    usageFile = fallback.Path;
                    usageLine = fallback.StartLinePosition.Line + 1;
                }
                else
                {
                    usageFile = invocation.SyntaxTree.FilePath;
                    usageLine = 0;
                    resolved = false;
                    reason ??= "nav-link usage not mapped to .razor source";
                }
            }

            // WHY: when the href is interpolated, capture the raw expression text
            // so downstream tools can display the expression shape even when the
            // literal value is unresolvable (gap #33).
            var rawExpression = !hrefResolved ? hrefExpression.ToString() : null;

            rows.Add(new NavLinkUsageRow(
                Href: hrefResolved ? hrefLiteral : string.Empty,
                ContainingComponentFullName: containingFqn,
                UsageFile: usageFile,
                UsageLine: usageLine,
                Resolved: resolved,
                Reason: reason,
                RawExpression: rawExpression));
        }
    }

    /// <summary>
    /// Walks sibling <c>AddAttribute</c> / <c>AddComponentParameter</c> calls
    /// inside the enclosing block of a <c>OpenComponent&lt;NavLink&gt;</c>
    /// invocation to locate the <c>href</c> argument. Returns the raw
    /// argument expression, the literal text (when the expression is a
    /// string literal), and whether the literal-form match succeeded.
    /// </summary>
    private static (ExpressionSyntax? Expression, string Literal, bool Resolved) ExtractNavLinkHref(
        InvocationExpressionSyntax openInvocation)
    {
        var block = openInvocation.FirstAncestorOrSelf<BlockSyntax>();
        if (block is null)
        {
            return (null, string.Empty, false);
        }

        var openStart = openInvocation.SpanStart;

        foreach (var sibling in block.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (sibling.SpanStart <= openStart)
            {
                continue;
            }

            if (sibling.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            var methodName = memberAccess.Name.Identifier.ValueText;
            if (methodName is not ("AddAttribute" or "AddComponentParameter"))
            {
                continue;
            }

            var args = sibling.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            if (!TryExtractParameterName(args[1].Expression, out var paramName))
            {
                continue;
            }

            if (!string.Equals(paramName, "Href", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var valueExpression = args[2].Expression;
            if (valueExpression is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                return (valueExpression, literal.Token.ValueText, true);
            }

            return (valueExpression, string.Empty, false);
        }

        return (null, string.Empty, false);
    }

    /// <summary>
    /// C10 walker — <c>NavigationManager.NavigateTo(...)</c> invocations in
    /// hand-authored C# code. Scans a non-generated
    /// <see cref="SyntaxNode"/> for every <see cref="InvocationExpressionSyntax"/>
    /// whose target method is <c>NavigateTo</c> and whose receiver type
    /// resolves semantically to <c>NavigationManager</c> (or a subclass).
    /// String-literal first arguments land resolved; interpolation /
    /// concatenation / computed values land yellow so dead-route
    /// classification can treat them as a coverage gap.
    /// </summary>
    private static void CollectNavigateToCalls(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<NavigateToCallRow>.Builder rows)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string methodName;
            ExpressionSyntax? receiver;
            switch (invocation.Expression)
            {
                case MemberAccessExpressionSyntax memberAccess
                    when memberAccess.Name is IdentifierNameSyntax:
                    methodName = memberAccess.Name.Identifier.ValueText;
                    receiver = memberAccess.Expression;
                    break;
                default:
                    continue;
            }

            if (!string.Equals(methodName, "NavigateTo", StringComparison.Ordinal))
            {
                continue;
            }

            // WHY: receiver type must be NavigationManager (or derived). When
            // the receiver type resolves, we check it directly. When it does NOT
            // resolve (extension methods, using-static, unresolved `this`), we
            // fall back to the method symbol's ContainingType — if that FQN
            // contains "NavigationManager", accept the call. This catches
            // `this.NavigateTo(...)`, extension-method patterns, and `using
            // static` imports where the receiver itself doesn't resolve but the
            // method symbol does.
            var receiverType = semanticModel.GetTypeInfo(receiver!).Type;
            if (receiverType is not null)
            {
                if (!IsNavigationManager(receiverType))
                {
                    continue;
                }
            }
            else
            {
                var methodInfo = semanticModel.GetSymbolInfo(invocation);
                var methodSymbol = methodInfo.Symbol ?? methodInfo.CandidateSymbols.FirstOrDefault();
                if (methodSymbol?.ContainingType is not { } containingType
                    || !IsNavigationManager(containingType))
                {
                    continue;
                }
            }

            if (invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            var firstArg = invocation.ArgumentList.Arguments[0].Expression;
            string targetPath;
            bool resolved;
            string? reason;

            if (firstArg is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                targetPath = literal.Token.ValueText;
                resolved = true;
                reason = null;
            }
            else
            {
                targetPath = string.Empty;
                resolved = false;
                reason = "non-literal NavigateTo argument";
            }

            var containingSymbolFqn = ResolveEnclosingSymbolFullName(invocation, semanticModel);

            var mapped = invocation.GetLocation().GetMappedLineSpan();
            var usageFile = string.IsNullOrEmpty(mapped.Path)
                ? invocation.SyntaxTree.FilePath
                : mapped.Path;
            var usageLine = mapped.StartLinePosition.Line + 1;

            rows.Add(new NavigateToCallRow(
                TargetPath: targetPath,
                ContainingSymbolFullName: containingSymbolFqn,
                UsageFile: usageFile,
                UsageLine: usageLine,
                Resolved: resolved,
                Reason: reason));
        }
    }

    /// <summary>
    /// Walks the base-type chain of the supplied <see cref="ITypeSymbol"/>
    /// to find <c>Microsoft.AspNetCore.Components.NavigationManager</c>.
    /// Used by <see cref="CollectNavigateToCalls"/> to confirm that a
    /// <c>NavigateTo</c> invocation targets the Blazor router — not a
    /// user-defined type that happens to share the method name.
    /// </summary>
    private static bool IsNavigationManager(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.Name, "NavigationManager", StringComparison.Ordinal)
                && current.ContainingNamespace is { } ns
                && string.Equals(
                    ns.ToDisplayString(),
                    "Microsoft.AspNetCore.Components",
                    StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the enclosing method / property / type declaration symbol
    /// to a fully qualified name for
    /// <see cref="NavigateToCallRow.ContainingSymbolFullName"/>. Falls
    /// through to the enclosing type's FQN when no member declaration is
    /// found (e.g. top-level statements) and to <see cref="string.Empty"/>
    /// when nothing resolves.
    /// </summary>
    private static string ResolveEnclosingSymbolFullName(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var memberDecl = invocation.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        if (memberDecl is not null
            && semanticModel.GetDeclaredSymbol(memberDecl) is { } memberSymbol)
        {
            return memberSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        var typeDecl = invocation.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (typeDecl is not null
            && semanticModel.GetDeclaredSymbol(typeDecl) is { } typeSymbol)
        {
            return typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return string.Empty;
    }

    /// <summary>
    /// C10 walker — raw HTML <c>&lt;a href="..."&gt;</c> anchor usage sites.
    /// Scans a Razor-generated <see cref="SyntaxNode"/> for every
    /// <c>OpenElement(seq, "a")</c> invocation and pairs it with the first
    /// sibling <c>AddAttribute(seq, "href", literal)</c> call inside the
    /// enclosing block. Only in-app hrefs (starting with <c>/</c>) are
    /// retained — external URLs and fragment links are filtered at walker
    /// time.
    /// </summary>
    private static void CollectAnchorHrefs(
        SyntaxNode root,
        SemanticModel semanticModel,
        ImmutableArray<AnchorHrefRow>.Builder rows)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            if (!string.Equals(memberAccess.Name.Identifier.ValueText, "OpenElement", StringComparison.Ordinal))
            {
                continue;
            }

            var openArgs = invocation.ArgumentList.Arguments;
            if (openArgs.Count < 2)
            {
                continue;
            }

            // Second arg must be the string literal "a".
            if (openArgs[1].Expression is not LiteralExpressionSyntax tagLiteral
                || !tagLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                continue;
            }

            if (!string.Equals(tagLiteral.Token.ValueText, "a", StringComparison.Ordinal))
            {
                continue;
            }

            var hrefMatch = ExtractAnchorHref(invocation);
            if (hrefMatch is null)
            {
                continue;
            }

            var (hrefExpression, hrefLiteral) = hrefMatch.Value;
            if (!IsInAppHref(hrefLiteral))
            {
                continue;
            }

            var containingFqn = ResolveEnclosingComponentFullName(invocation, semanticModel) ?? string.Empty;

            var mapped = hrefExpression.GetLocation().GetMappedLineSpan();
            string usageFile;
            int usageLine;
            if (!string.IsNullOrEmpty(mapped.Path)
                && IsRazorSourceMapping(mapped, invocation.SyntaxTree))
            {
                usageFile = mapped.Path;
                usageLine = mapped.StartLinePosition.Line + 1;
            }
            else
            {
                usageFile = invocation.SyntaxTree.FilePath;
                usageLine = 0;
            }

            rows.Add(new AnchorHrefRow(
                Href: hrefLiteral,
                ContainingComponentFullName: containingFqn,
                UsageFile: usageFile,
                UsageLine: usageLine));
        }

        // WHY: secondary pass — component-level Href/To params (MudLink,
        // RadzenLink, etc.). An OpenComponent<T> call with a sibling
        // AddComponentParameter(seq, "Href"/"To", literal) that starts with
        // "/" is functionally an in-app navigation link.
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!TryGetOpenComponentTypeArg(invocation, out _))
            {
                continue;
            }

            var componentHref = ExtractComponentHrefOrTo(invocation);
            if (componentHref is null)
            {
                continue;
            }

            var (hrefExpr, literal) = componentHref.Value;
            if (!IsInAppHref(literal))
            {
                continue;
            }

            var containingFqn = ResolveEnclosingComponentFullName(invocation, semanticModel) ?? string.Empty;

            var mapped = hrefExpr.GetLocation().GetMappedLineSpan();
            string usageFile;
            int usageLine;
            if (!string.IsNullOrEmpty(mapped.Path)
                && IsRazorSourceMapping(mapped, invocation.SyntaxTree))
            {
                usageFile = mapped.Path;
                usageLine = mapped.StartLinePosition.Line + 1;
            }
            else
            {
                usageFile = invocation.SyntaxTree.FilePath;
                usageLine = 0;
            }

            rows.Add(new AnchorHrefRow(
                Href: literal,
                ContainingComponentFullName: containingFqn,
                UsageFile: usageFile,
                UsageLine: usageLine));
        }
    }

    /// <summary>
    /// Walks sibling <c>AddComponentParameter</c> calls following an
    /// <c>OpenComponent&lt;T&gt;</c> invocation to find <c>"Href"</c> or
    /// <c>"To"</c> parameter assignments with string-literal values. Covers
    /// third-party link components (MudLink, RadzenLink, etc.) that use
    /// component parameters rather than HTML <c>href</c> attributes.
    /// </summary>
    private static (ExpressionSyntax Expression, string Literal)? ExtractComponentHrefOrTo(
        InvocationExpressionSyntax openInvocation)
    {
        var block = openInvocation.FirstAncestorOrSelf<BlockSyntax>();
        if (block is null)
        {
            return null;
        }

        var openStart = openInvocation.SpanStart;

        foreach (var sibling in block.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (sibling.SpanStart <= openStart)
            {
                continue;
            }

            if (sibling.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            var methodName = memberAccess.Name.Identifier.ValueText;

            // WHY: stop at CloseComponent — next component's params are out of scope.
            if (string.Equals(methodName, "CloseComponent", StringComparison.Ordinal))
            {
                return null;
            }

            if (methodName is not ("AddComponentParameter" or "AddAttribute"))
            {
                continue;
            }

            var args = sibling.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            if (!TryExtractParameterName(args[1].Expression, out var paramName))
            {
                continue;
            }

            if (!string.Equals(paramName, "Href", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(paramName, "To", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (args[2].Expression is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                return (literal, literal.Token.ValueText);
            }

            return null;
        }

        return null;
    }

    /// <summary>
    /// Walks sibling <c>AddAttribute</c> calls following an
    /// <c>OpenElement(seq, "a")</c> invocation within the enclosing block
    /// for the <c>href</c> attribute. Returns the argument expression plus
    /// literal text only when the href is a single string literal.
    /// </summary>
    private static (ExpressionSyntax Expression, string Literal)? ExtractAnchorHref(
        InvocationExpressionSyntax openInvocation)
    {
        var block = openInvocation.FirstAncestorOrSelf<BlockSyntax>();
        if (block is null)
        {
            return null;
        }

        var openStart = openInvocation.SpanStart;

        foreach (var sibling in block.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (sibling.SpanStart <= openStart)
            {
                continue;
            }

            if (sibling.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            // WHY: stop walking at the next CloseElement — the tag is closed
            // and any later AddAttribute belongs to a sibling element.
            if (string.Equals(memberAccess.Name.Identifier.ValueText, "CloseElement", StringComparison.Ordinal))
            {
                return null;
            }

            if (!string.Equals(memberAccess.Name.Identifier.ValueText, "AddAttribute", StringComparison.Ordinal))
            {
                continue;
            }

            var args = sibling.ArgumentList.Arguments;
            if (args.Count < 3)
            {
                continue;
            }

            if (args[1].Expression is not LiteralExpressionSyntax nameLiteral
                || !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                continue;
            }

            if (!string.Equals(nameLiteral.Token.ValueText, "href", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (args[2].Expression is LiteralExpressionSyntax valueLiteral
                && valueLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                return (valueLiteral, valueLiteral.Token.ValueText);
            }

            return null;
        }

        return null;
    }

    /// <summary>
    /// Classifies an href string as an in-app relative path. External URLs
    /// (<c>http://</c>, <c>https://</c>, <c>mailto:</c>, <c>tel:</c>),
    /// in-page fragments (<c>#</c>), and inline script (<c>javascript:</c>)
    /// are excluded from nav / anchor row emission.
    /// </summary>
    private static bool IsInAppHref(string href)
    {
        if (string.IsNullOrEmpty(href))
        {
            return false;
        }

        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        return href.StartsWith("/", StringComparison.Ordinal);
    }

    private static bool IsRazorSourceMapping(FileLinePositionSpan mapped, SyntaxTree treeRoot)
    {
        if (string.IsNullOrEmpty(mapped.Path))
        {
            return false;
        }

        // WHY: absent a #line directive the mapping just echoes the generated tree's path.
        // Only a mapping whose path differs from the tree's path AND ends with .razor is
        // a real user-source location.
        if (string.Equals(mapped.Path, treeRoot.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return mapped.Path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
            || mapped.Path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetOpenComponentTypeArg(
        InvocationExpressionSyntax invocation,
        out TypeSyntax typeArg)
    {
        typeArg = null!;

        // __builder.OpenComponent<T>(seq) — expression is a MemberAccess whose Name is a GenericName "OpenComponent".
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        if (memberAccess.Name is not GenericNameSyntax genericName)
        {
            return false;
        }

        if (!string.Equals(genericName.Identifier.ValueText, "OpenComponent", StringComparison.Ordinal))
        {
            return false;
        }

        var args = genericName.TypeArgumentList.Arguments;
        if (args.Count != 1)
        {
            return false;
        }

        typeArg = args[0];
        return true;
    }

    private static string ExtractShortName(TypeSyntax typeSyntax)
    {
        // WHY: the generated code emits `global::Full.Ns.Name` as a QualifiedNameSyntax chain.
        // Walk to the right-most SimpleName — that's the component short name.
        var current = typeSyntax;
        while (true)
        {
            switch (current)
            {
                case QualifiedNameSyntax qualified:
                    current = qualified.Right;
                    continue;
                case AliasQualifiedNameSyntax aliased:
                    current = aliased.Name;
                    continue;
                case GenericNameSyntax generic:
                    return generic.Identifier.ValueText;
                case IdentifierNameSyntax identifier:
                    return identifier.Identifier.ValueText;
                default:
                    return current.ToString();
            }
        }
    }
}
