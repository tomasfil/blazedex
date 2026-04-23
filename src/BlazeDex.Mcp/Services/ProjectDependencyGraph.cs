using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Immutable project dependency graph keyed on the absolute, case-normalized
/// <c>.csproj</c> path. Stores forward edges (<c>A → B</c> means "A references B")
/// and reverse edges (<c>B → A</c>) as adjacency sets so both directions are
/// O(1) lookups.
/// </summary>
/// <remarks>
/// <para>
/// Built from Roslyn <see cref="Project.ProjectReferences"/> at workspace load
/// time, but stores only normalized path strings — NO Roslyn types escape into
/// the snapshot. This is a precondition for the Step 4 task 07 SQLite
/// <c>project_dep</c> table (rows serialize directly) and for the future
/// partial-rebuild optimisation (task 04 deferred decision).
/// </para>
/// <para>
/// Step 4 task 04 consumes only <see cref="GetReverseClosure(IEnumerable{string})"/>
/// to log the drift scope; drift itself still triggers a full solution rebuild
/// per the locked decision in <c>task-04-reverse-dep-invalidation.md</c>.
/// </para>
/// </remarks>
public sealed class ProjectDependencyGraph
{
    private readonly ImmutableDictionary<string, ImmutableHashSet<string>> _forward;
    private readonly ImmutableDictionary<string, ImmutableHashSet<string>> _reverse;

    private ProjectDependencyGraph(
        ImmutableDictionary<string, ImmutableHashSet<string>> forward,
        ImmutableDictionary<string, ImmutableHashSet<string>> reverse)
    {
        _forward = forward;
        _reverse = reverse;
    }

    /// <summary>
    /// Empty graph — used for single-project fallback mode where there is
    /// nothing to reference transitively.
    /// </summary>
    public static ProjectDependencyGraph Empty { get; } = new(
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty
            .WithComparers(StringComparer.OrdinalIgnoreCase),
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty
            .WithComparers(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Every project path known to the graph (all keys of the forward map).
    /// </summary>
    public IEnumerable<string> ProjectPaths => _forward.Keys;

    /// <summary>
    /// Builds the graph from a set of <see cref="LoadedProject"/>s. The
    /// caller (typically <see cref="ProjectIndexer"/>) must pass the same
    /// set of projects that contributed to the <c>IndexSnapshot</c> so
    /// every key is resolvable.
    /// </summary>
    /// <remarks>
    /// Roslyn's <see cref="Project.ProjectReferences"/> is keyed by
    /// <see cref="ProjectId"/>; we resolve each id back to its
    /// <see cref="Project.FilePath"/> via the owning <see cref="Solution"/>
    /// and normalize via <see cref="Path.GetFullPath(string)"/> so the
    /// identity matches <see cref="ProjectSnapshot.ProjectPath"/>.
    /// </remarks>
    public static ProjectDependencyGraph Build(IReadOnlyList<LoadedProject> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);

        if (projects.Count == 0)
        {
            return Empty;
        }

        var forwardBuilder = ImmutableDictionary.CreateBuilder<string, ImmutableHashSet<string>>(
            StringComparer.OrdinalIgnoreCase);
        var reverseBuilder = ImmutableDictionary.CreateBuilder<string, ImmutableHashSet<string>>(
            StringComparer.OrdinalIgnoreCase);

        // WHY: seed both maps with an empty set for every known project so
        // callers can iterate ProjectPaths or call GetReverseClosure for a
        // leaf project without a null check.
        var knownKeys = new Dictionary<ProjectId, string>();
        foreach (var loaded in projects)
        {
            var filePath = loaded.Project.FilePath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                continue;
            }

            var key = Normalize(filePath);
            knownKeys[loaded.Project.Id] = key;

            if (!forwardBuilder.ContainsKey(key))
            {
                forwardBuilder[key] = ImmutableHashSet<string>.Empty
                    .WithComparer(StringComparer.OrdinalIgnoreCase);
            }

            if (!reverseBuilder.ContainsKey(key))
            {
                reverseBuilder[key] = ImmutableHashSet<string>.Empty
                    .WithComparer(StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (var loaded in projects)
        {
            var sourcePath = loaded.Project.FilePath;
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            var sourceKey = Normalize(sourcePath);
            var solution = loaded.Project.Solution;

            foreach (var reference in loaded.Project.ProjectReferences)
            {
                // WHY: resolve the reference's ProjectId back to a csproj
                // path. Out-of-graph references (e.g. projects filtered out
                // by the Razor-SDK two-stage filter) are ignored — the dep
                // graph covers only projects we actually indexed.
                if (!knownKeys.TryGetValue(reference.ProjectId, out var targetKey))
                {
                    var targetProject = solution.GetProject(reference.ProjectId);
                    var targetPath = targetProject?.FilePath;
                    if (string.IsNullOrWhiteSpace(targetPath))
                    {
                        continue;
                    }

                    targetKey = Normalize(targetPath);
                    if (!forwardBuilder.ContainsKey(targetKey))
                    {
                        continue;
                    }
                }

                forwardBuilder[sourceKey] = forwardBuilder[sourceKey].Add(targetKey);
                reverseBuilder[targetKey] = reverseBuilder[targetKey].Add(sourceKey);
            }
        }

        return new ProjectDependencyGraph(
            forwardBuilder.ToImmutable(),
            reverseBuilder.ToImmutable());
    }

    /// <summary>
    /// Returns the transitive set of projects that directly or indirectly
    /// reference any of the supplied drifted paths, PLUS the drifted paths
    /// themselves. Unknown paths are tolerated — they return as a singleton
    /// so callers never lose a drift signal just because a project was
    /// filtered out of the indexed set.
    /// </summary>
    /// <remarks>
    /// Key property: if <c>A → B</c> (A references B) and B drifted, A must
    /// rebuild too because A's compilation pulls metadata from B. The
    /// closure walks reverse edges only.
    /// </remarks>
    public IReadOnlySet<string> GetReverseClosure(IEnumerable<string> driftedPaths)
    {
        ArgumentNullException.ThrowIfNull(driftedPaths);

        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (var path in driftedPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var key = Normalize(path);
            if (closure.Add(key))
            {
                queue.Enqueue(key);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!_reverse.TryGetValue(current, out var dependents))
            {
                continue;
            }

            foreach (var dependent in dependents)
            {
                if (closure.Add(dependent))
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        return closure;
    }

    /// <summary>
    /// Returns the transitive set of projects that a given project directly
    /// or indirectly depends on, PLUS the project itself. Walks forward
    /// edges only. Provided as the symmetric helper to
    /// <see cref="GetReverseClosure(IEnumerable{string})"/>; not required by
    /// the Step 4 drift flow but retained for future consumers (e.g. a
    /// "rebuild only this project's compile closure" partial-rebuild step).
    /// </summary>
    public IReadOnlySet<string> GetForwardClosure(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);

        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        var seed = Normalize(projectPath);
        closure.Add(seed);
        queue.Enqueue(seed);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!_forward.TryGetValue(current, out var dependencies))
            {
                continue;
            }

            foreach (var dependency in dependencies)
            {
                if (closure.Add(dependency))
                {
                    queue.Enqueue(dependency);
                }
            }
        }

        return closure;
    }

    /// <summary>
    /// Direct forward dependencies of <paramref name="projectPath"/> — the
    /// projects it references directly, without transitive walk. Returns
    /// empty for unknown keys.
    /// </summary>
    public IReadOnlySet<string> GetDirectDependencies(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        var key = Normalize(projectPath);
        return _forward.TryGetValue(key, out var set)
            ? set
            : ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Direct reverse dependencies of <paramref name="projectPath"/> — the
    /// projects that reference it directly, without transitive walk. Returns
    /// empty for unknown keys.
    /// </summary>
    public IReadOnlySet<string> GetDirectDependents(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        var key = Normalize(projectPath);
        return _reverse.TryGetValue(key, out var set)
            ? set
            : ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
    }

    private static string Normalize(string projectPath) => Path.GetFullPath(projectPath);
}
