using System.ComponentModel;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Cascading-value classification tools. Queries the in-memory index for
/// <see cref="CascadingValueConsumerRow"/> / <see cref="CascadingValueProviderRow"/>
/// rows, then classifies each consumer property against the in-solution
/// provider set and the curated <see cref="FrameworkCascadeRegistry"/>.
/// All tool methods wrap their body in try/catch — exceptions never cross
/// the MCP boundary.
/// </summary>
[McpServerToolType]
public sealed class CascadeTools
{
    // WHY: keep the BFS hop ceiling low-ish — practical render-trees rarely
    // exceed single-digit depth and the cascade BFS is purely diagnostic.
    // Clamping guarantees O(n) rather than an accidental O(depth²) explosion
    // when ComponentUsages contains cycles (cycle guard also applies).
    private const int MaxBfsDepth = 32;

    private const string ConfidenceDirect = "direct";
    private const string ConfidenceTransitive = "transitive";
    private const string ConfidenceFramework = "framework";
    private const string ConfidenceUnknown = "unknown";

    private const string INotifyPropertyChangedFqn = "global::System.ComponentModel.INotifyPropertyChanged";

    // WHY: without a live semantic model we cannot walk interface hierarchies.
    // This static set covers the most common assignability pairs where an
    // INotifyPropertyChanged provider/consumer can pair with a concrete type
    // or vice-versa. Heuristic ceiling: types implementing INPC through a
    // custom intermediate interface (e.g. IMyViewModel : INPC) will NOT be
    // detected — that requires Roslyn symbol resolution at index time.
    private static readonly HashSet<string> KnownInpcAssignableFqns = new(StringComparer.Ordinal)
    {
        INotifyPropertyChangedFqn,
        "System.ComponentModel.INotifyPropertyChanged",
        "INotifyPropertyChanged",
    };

    // WHY: EditContext short-name aliases appear in Blazor codebases without
    // the full namespace prefix. A static set lets us catch both forms.
    private static readonly HashSet<string> KnownEditContextFqns = new(StringComparer.Ordinal)
    {
        "global::Microsoft.AspNetCore.Components.Forms.EditContext",
        "Microsoft.AspNetCore.Components.Forms.EditContext",
        "EditContext",
    };

    private const string FrameworkAssemblyPrefix = "global::Microsoft.AspNetCore.Components.";

    private readonly IndexService _indexService;
    private readonly ILogger<CascadeTools> _logger;

    public CascadeTools(IndexService indexService, ILogger<CascadeTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "get_cascading_chain")]
    [Description(
        "Classify every [CascadingParameter] on a component against the " +
        "in-solution <CascadingValue> provider set and the curated framework " +
        "cascade registry. Each consumer receives a confidence label: " +
        "'direct' (parent supplies the cascade), 'transitive' (an ancestor " +
        "supplies it via BFS over ComponentUsages, hop count > 1), " +
        "'framework' (no in-solution provider but the value type matches a " +
        "curated framework source), or 'unknown' (no match). Named-cascade " +
        "collisions in the ancestor chain surface as a diagnostic reason. " +
        "Consumers whose declared property type is INotifyPropertyChanged " +
        "AND whose matched provider has IsFixed=true emit " +
        "IsFixedMismatchWarning=true. Pure in-memory query over the index.")]
    public async Task<CascadingChainResponse> GetCascadingChainAsync(
        [Description("Fully qualified type name (or short name) of the consumer component.")]
        string componentQn,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(componentQn))
            {
                return new CascadingChainResponse(
                    ComponentQn: componentQn ?? string.Empty,
                    Rows: Array.Empty<CascadingChainRow>(),
                    Error: "componentQn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

            var resolvedFqn = ResolveConsumerFqn(snapshot, componentQn);
            if (resolvedFqn is null)
            {
                return new CascadingChainResponse(
                    ComponentQn: componentQn,
                    Rows: Array.Empty<CascadingChainRow>(),
                    Error: $"no cascading consumer rows match '{componentQn}'");
            }

            var parentsByChild = BuildChildToParentAdjacency(snapshot);
            var rows = new List<CascadingChainRow>();
            foreach (var consumer in snapshot.CascadingConsumers)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!string.Equals(consumer.ConsumerComponentFullName, resolvedFqn, StringComparison.Ordinal))
                {
                    continue;
                }

                rows.Add(ClassifyConsumer(snapshot, consumer, parentsByChild));
            }

            return new CascadingChainResponse(
                ComponentQn: resolvedFqn,
                Rows: rows,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "get_cascading_chain failed for {ComponentQn}", componentQn);
            return new CascadingChainResponse(
                ComponentQn: componentQn ?? string.Empty,
                Rows: Array.Empty<CascadingChainRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? ResolveConsumerFqn(IndexSnapshot snapshot, string query)
    {
        var trimmed = query.Trim();

        foreach (var consumer in snapshot.CascadingConsumers)
        {
            if (string.Equals(consumer.ConsumerComponentFullName, trimmed, StringComparison.Ordinal))
            {
                return consumer.ConsumerComponentFullName;
            }
        }

        foreach (var consumer in snapshot.CascadingConsumers)
        {
            if (consumer.ConsumerComponentFullName.EndsWith(trimmed, StringComparison.Ordinal))
            {
                return consumer.ConsumerComponentFullName;
            }
        }

        // Short-name fallback — extract the last `.`-segment of each consumer
        // FQN and compare case-insensitively.
        foreach (var consumer in snapshot.CascadingConsumers)
        {
            var shortName = ExtractShortName(consumer.ConsumerComponentFullName);
            if (string.Equals(shortName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return consumer.ConsumerComponentFullName;
            }
        }

        return null;
    }

    private static CascadingChainRow ClassifyConsumer(
        IndexSnapshot snapshot,
        CascadingValueConsumerRow consumer,
        Dictionary<string, HashSet<string>> parentsByChild)
    {
        // 1. In-solution provider type match (+ name if consumer is named).
        var provider = FindInSolutionProvider(snapshot, consumer);
        if (provider is not null)
        {
            // 2. BFS hop count from consumer component up to provider ancestor.
            var hopCount = ComputeHopCount(parentsByChild, consumer.ConsumerComponentFullName, provider.ProviderComponentFullName);
            var confidence = hopCount == 1 ? ConfidenceDirect : ConfidenceTransitive;

            var collisionReason = DetectNamedCollision(snapshot, consumer, provider, parentsByChild);
            var isFixedMismatch = provider.IsFixed && IsInpcLike(consumer.PropertyTypeFullName);

            return new CascadingChainRow(
                ConsumerFullName: consumer.ConsumerComponentFullName,
                PropertyName: consumer.PropertyName,
                ValueTypeFullName: consumer.PropertyTypeFullName,
                CascadeName: consumer.CascadeName,
                Confidence: confidence,
                TransitiveHopCount: hopCount,
                AncestorFullName: provider.ProviderComponentFullName,
                AncestorFile: provider.ProviderFile,
                AncestorLine: provider.ProviderLine,
                IsFixed: provider.IsFixed,
                IsFixedMismatchWarning: isFixedMismatch,
                Resolved: true,
                Reason: collisionReason);
        }

        // 3. No in-solution provider → framework registry exact match.
        if (FrameworkCascadeRegistry.TryGetProvider(consumer.PropertyTypeFullName, out var frameworkEntry))
        {
            return new CascadingChainRow(
                ConsumerFullName: consumer.ConsumerComponentFullName,
                PropertyName: consumer.PropertyName,
                ValueTypeFullName: consumer.PropertyTypeFullName,
                CascadeName: consumer.CascadeName,
                Confidence: ConfidenceFramework,
                TransitiveHopCount: 0,
                AncestorFullName: frameworkEntry.ProviderFqn,
                AncestorFile: null,
                AncestorLine: 0,
                IsFixed: frameworkEntry.IsFixed,
                IsFixedMismatchWarning: false,
                Resolved: true,
                Reason: null);
        }

        // 4. Fallback — prefix match on the framework assembly root. We do
        // not have the containing assembly identity at POCO level, so we
        // check the value type FQN's namespace prefix as a best-effort.
        if (consumer.PropertyTypeFullName.StartsWith(FrameworkAssemblyPrefix, StringComparison.Ordinal))
        {
            return new CascadingChainRow(
                ConsumerFullName: consumer.ConsumerComponentFullName,
                PropertyName: consumer.PropertyName,
                ValueTypeFullName: consumer.PropertyTypeFullName,
                CascadeName: consumer.CascadeName,
                Confidence: ConfidenceFramework,
                TransitiveHopCount: 0,
                AncestorFullName: null,
                AncestorFile: null,
                AncestorLine: 0,
                IsFixed: false,
                IsFixedMismatchWarning: false,
                Resolved: true,
                Reason: "framework assembly prefix match — no curated registry entry");
        }

        // 5. Unknown.
        return new CascadingChainRow(
            ConsumerFullName: consumer.ConsumerComponentFullName,
            PropertyName: consumer.PropertyName,
            ValueTypeFullName: consumer.PropertyTypeFullName,
            CascadeName: consumer.CascadeName,
            Confidence: ConfidenceUnknown,
            TransitiveHopCount: 0,
            AncestorFullName: null,
            AncestorFile: null,
            AncestorLine: 0,
            IsFixed: false,
            IsFixedMismatchWarning: false,
            Resolved: false,
            Reason: "no in-solution provider and no framework registry match");
    }

    private static CascadingValueProviderRow? FindInSolutionProvider(
        IndexSnapshot snapshot,
        CascadingValueConsumerRow consumer)
    {
        // Exact value type match first, with optional cascade-name discriminator.
        foreach (var provider in snapshot.CascadingProviders)
        {
            if (!ValueTypeMatches(provider.ValueTypeFullName, consumer.PropertyTypeFullName))
            {
                continue;
            }

            if (consumer.CascadeName is null)
            {
                return provider;
            }

            if (string.Equals(provider.CascadeName, consumer.CascadeName, StringComparison.Ordinal))
            {
                return provider;
            }
        }

        return null;
    }

    private static bool ValueTypeMatches(string? providerType, string consumerType)
    {
        if (string.IsNullOrEmpty(providerType))
        {
            return false;
        }

        if (string.Equals(providerType, consumerType, StringComparison.Ordinal))
        {
            return true;
        }

        // Generic unification: strip trailing `<…>` arity if the two forms
        // differ only in type-argument specialization. Examples:
        //   provider  = global::Foo.Ctx<global::Bar.Baz>
        //   consumer  = global::Foo.Ctx<global::Bar.Baz>       → exact hit
        //   provider  = global::Foo.Ctx`1                      → strip to Foo.Ctx
        //   consumer  = global::Foo.Ctx<global::Bar.Baz>       → strip to Foo.Ctx
        var providerStem = StripGenericSuffix(providerType);
        var consumerStem = StripGenericSuffix(consumerType);
        return string.Equals(providerStem, consumerStem, StringComparison.Ordinal);
    }

    /// <summary>
    /// Strip ALL generic type arguments recursively, returning the bare type
    /// name. A brace-depth counter handles nested generics like
    /// <c>CascadingValue&lt;IFoo&lt;Bar&gt;&gt;</c> — the previous
    /// implementation only removed the outermost <c>&lt;...&gt;</c> and left
    /// inner arguments in the result, causing false-negative matches.
    /// </summary>
    internal static string StripGenericSuffix(string typeFqn)
    {
        // Fast path — no generics at all.
        if (typeFqn.IndexOf('<', StringComparison.Ordinal) < 0)
        {
            return typeFqn;
        }

        // WHY: char-walk with brace-balance counter strips every nested
        // <...> segment in a single O(n) pass.
        var depth = 0;
        var builder = new System.Text.StringBuilder(typeFqn.Length);
        foreach (var ch in typeFqn)
        {
            if (ch == '<')
            {
                depth++;
                continue;
            }

            if (ch == '>')
            {
                depth--;
                continue;
            }

            if (depth == 0)
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static int ComputeHopCount(
        Dictionary<string, HashSet<string>> parentsByChild,
        string consumerFqn,
        string providerFqn)
    {
        if (string.Equals(consumerFqn, providerFqn, StringComparison.Ordinal))
        {
            // Self-cascade — same component provides and consumes. Treat as
            // direct (hop count 1) so the row still classifies cleanly.
            return 1;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { consumerFqn };
        var frontier = new Queue<(string Fqn, int Depth)>();
        frontier.Enqueue((consumerFqn, 0));

        while (frontier.Count > 0)
        {
            var (current, depth) = frontier.Dequeue();
            if (depth >= MaxBfsDepth)
            {
                continue;
            }

            if (!parentsByChild.TryGetValue(current, out var parents))
            {
                continue;
            }

            foreach (var parent in parents)
            {
                if (!visited.Add(parent))
                {
                    continue;
                }

                var nextDepth = depth + 1;
                if (string.Equals(parent, providerFqn, StringComparison.Ordinal))
                {
                    return nextDepth;
                }

                frontier.Enqueue((parent, nextDepth));
            }
        }

        // WHY: provider was matched by type but is not an ancestor of the
        // consumer in the static usage graph. Return 1 (treat as direct) with
        // the understanding that the static graph may miss DynamicComponent
        // / imperative factory callsites. The collision reason (if any) will
        // surface the ambiguity upstream.
        return 1;
    }

    private static Dictionary<string, HashSet<string>> BuildChildToParentAdjacency(IndexSnapshot snapshot)
    {
        // Build a file → owning component FQN map from the component API
        // rows, then invert the usages list: each usage row's File identifies
        // the owning parent component via fileToOwner, and usage.ComponentFullName
        // is the child.
        var fileToOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var api in snapshot.ComponentApis)
        {
            if (string.IsNullOrEmpty(api.File))
            {
                continue;
            }

            // First-writer-wins — rare but possible for partial-class files.
            if (!fileToOwner.ContainsKey(api.File))
            {
                fileToOwner[api.File] = api.ComponentFullName;
            }
        }

        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var usage in snapshot.ComponentUsages)
        {
            if (string.IsNullOrEmpty(usage.ComponentFullName))
            {
                continue;
            }

            if (!fileToOwner.TryGetValue(usage.File, out var parentFqn))
            {
                continue;
            }

            if (!adjacency.TryGetValue(usage.ComponentFullName, out var parents))
            {
                parents = new HashSet<string>(StringComparer.Ordinal);
                adjacency[usage.ComponentFullName] = parents;
            }

            parents.Add(parentFqn);
        }

        return adjacency;
    }

    private static string? DetectNamedCollision(
        IndexSnapshot snapshot,
        CascadingValueConsumerRow consumer,
        CascadingValueProviderRow matchedProvider,
        Dictionary<string, HashSet<string>> parentsByChild)
    {
        if (matchedProvider.CascadeName is null)
        {
            return null;
        }

        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Queue<(string Fqn, int Depth)>();
        frontier.Enqueue((consumer.ConsumerComponentFullName, 0));

        while (frontier.Count > 0)
        {
            var (current, depth) = frontier.Dequeue();
            if (depth >= MaxBfsDepth)
            {
                continue;
            }

            if (!parentsByChild.TryGetValue(current, out var parents))
            {
                continue;
            }

            foreach (var parent in parents)
            {
                if (!ancestors.Add(parent))
                {
                    continue;
                }

                frontier.Enqueue((parent, depth + 1));
            }
        }

        foreach (var provider in snapshot.CascadingProviders)
        {
            if (ReferenceEquals(provider, matchedProvider))
            {
                continue;
            }

            if (!string.Equals(provider.CascadeName, matchedProvider.CascadeName, StringComparison.Ordinal))
            {
                continue;
            }

            if (ancestors.Contains(provider.ProviderComponentFullName))
            {
                return $"named collision with {provider.ProviderComponentFullName}";
            }
        }

        return null;
    }

    /// <summary>
    /// Heuristic INPC-assignability check. Returns <c>true</c> when
    /// <paramref name="propertyTypeFqn"/> is a known INotifyPropertyChanged
    /// FQN/short-name, OR when its short name matches a known interface entry
    /// (covers concrete types whose short name happens to collide — acceptable
    /// false-positive rate for a string-only heuristic).
    /// <para>
    /// Ceiling: custom intermediate interfaces (IMyViewModel : INPC) and
    /// concrete types that implement INPC but have unrelated names are NOT
    /// detected. Full coverage requires Roslyn symbol resolution at index time.
    /// </para>
    /// </summary>
    internal static bool IsInpcLike(string propertyTypeFqn)
    {
        if (KnownInpcAssignableFqns.Contains(propertyTypeFqn))
        {
            return true;
        }

        // Short-name fallback: if the consumer's short type name matches a
        // known INPC interface short name, treat as assignable.
        var shortName = ExtractShortName(propertyTypeFqn);
        if (KnownInpcAssignableFqns.Contains(shortName))
        {
            return true;
        }

        // EditContext ↔ EditContext aliasing — same value semantics as INPC
        // for the IsFixed mismatch warning (EditContext is mutable).
        if (KnownEditContextFqns.Contains(propertyTypeFqn) ||
            KnownEditContextFqns.Contains(shortName))
        {
            return true;
        }

        return false;
    }

    private static string ExtractShortName(string fqn)
    {
        if (string.IsNullOrEmpty(fqn))
        {
            return string.Empty;
        }

        var stem = fqn;
        var genericStart = stem.IndexOf('<', StringComparison.Ordinal);
        var scanEnd = genericStart >= 0 ? genericStart : stem.Length;
        var lastDot = stem.LastIndexOf('.', scanEnd - 1);
        return lastDot >= 0 ? stem[(lastDot + 1)..] : stem;
    }
}

/// <summary>
/// Top-level response envelope for <c>get_cascading_chain</c>.
/// </summary>
/// <param name="ComponentQn">Echoed query parameter (resolved FQN when the lookup succeeded).</param>
/// <param name="Rows">Classified cascading-chain rows — one per <c>[CascadingParameter]</c> property on the target component.</param>
/// <param name="Error">Populated when the tool failed entirely.</param>
public sealed record CascadingChainResponse(
    string ComponentQn,
    IReadOnlyList<CascadingChainRow> Rows,
    string? Error);
