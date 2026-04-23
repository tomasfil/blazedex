using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Discovery-oriented Blazor tools — pure enumeration over the in-memory
/// index. Every <see cref="McpServerToolAttribute"/> method MUST wrap its
/// body in a try/catch and return a structured error row rather than
/// throwing across the MCP boundary.
/// </summary>
[McpServerToolType]
public sealed class DiscoveryTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;
    private const int DefaultFindComponentLimit = 10;
    private const int MaxFindComponentNameLength = 1024;
    private const double ExactMatchScore = 1.0;
    private const double FuzzyBaseScore = 0.5;

    private readonly IndexService _indexService;
    private readonly ILogger<DiscoveryTools> _logger;

    public DiscoveryTools(IndexService indexService, ILogger<DiscoveryTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "list_razor_components")]
    [Description(
        "Enumerate every Blazor component (.razor file) known to the loaded project. " +
        "Returns one row per component type with file path, short name, fully qualified " +
        "name, and an is_page flag derived from @page / [Route] presence. Optional glob " +
        "filters by file path using * and ? wildcards (** for any path segment).")]
    public async Task<ListRazorComponentsResponse> ListRazorComponentsAsync(
        CancellationToken cancellationToken,
        [Description("Optional file-path glob. Supports '*', '?', and '**'. Matched case-insensitively against the absolute .razor file path.")]
        string? glob = null,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matcher = BuildMatcher(glob);
            var matches = Filter(snapshot, matcher);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new ListRazorComponentsResponse(
                Glob: glob,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "list_razor_components failed for glob={Glob}", glob);
            return new ListRazorComponentsResponse(
                Glob: glob,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<RazorComponentRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "list_pages")]
    [Description(
        "Enumerate every routable Blazor page in the loaded project — one row per " +
        "@page / [RouteAttribute] template. Components with multiple @page directives " +
        "yield multiple rows. Rows that cannot be literal-extracted are returned with " +
        "resolved=false and a reason (never silently dropped). Optional glob filters " +
        "by file path using * and ? wildcards (** for any path segment).")]
    public async Task<ListPagesResponse> ListPagesAsync(
        CancellationToken cancellationToken,
        [Description("Optional file-path glob. Supports '*', '?', and '**'. Matched case-insensitively against the absolute .razor file path.")]
        string? glob = null,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matcher = BuildMatcher(glob);
            var matches = FilterPages(snapshot, matcher);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new ListPagesResponse(
                Glob: glob,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "list_pages failed for glob={Glob}", glob);
            return new ListPagesResponse(
                Glob: glob,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<RazorPageRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_component")]
    [Description(
        "Find a Blazor component by short name. Supports exact-match, case-insensitive " +
        "substring prefix match, and (optionally) fuzzy Levenshtein match with a radius " +
        "of max(2, name.Length/4). Returns rows ordered by descending score: exact " +
        "matches score 1.0; fuzzy matches score 0.5 + (1 - distance/radius) * 0.5. Use " +
        "this when you know the component's rough name but not its full type or file " +
        "path — e.g. \"which file defines WidgetExmple?\" (typo intentional).")]
    public async Task<FindComponentResponse> FindComponentAsync(
        [Description("Component short name to search for. Matched case-insensitively against RazorComponentRow.ComponentName.")]
        string name,
        CancellationToken cancellationToken,
        [Description("Enable Levenshtein fuzzy match with radius = max(2, name.Length/4). Defaults to true.")]
        bool fuzzy = true,
        [Description("Maximum number of rows to return. Defaults to 10, capped at 500.")]
        int limit = DefaultFindComponentLimit)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);

        try
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new FindComponentResponse(
                    Query: name ?? string.Empty,
                    Total: 0,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<FindComponentResult>(),
                    Error: "name parameter is required.");
            }

            // WHY: cap runaway input before it reaches the Levenshtein DP table —
            // the quadratic matrix would be ~1 MB per character squared.
            if (name.Length > MaxFindComponentNameLength)
            {
                return new FindComponentResponse(
                    Query: name,
                    Total: 0,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<FindComponentResult>(),
                    Error: $"name exceeds maximum length of {MaxFindComponentNameLength}.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = MatchComponentsByName(snapshot, name.Trim(), fuzzy)
                .Take(effectiveLimit)
                .ToList();

            return new FindComponentResponse(
                Query: name,
                Total: matches.Count,
                Limit: effectiveLimit,
                Rows: matches,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_component failed for name={Name}", name);
            return new FindComponentResponse(
                Query: name ?? string.Empty,
                Total: 0,
                Limit: effectiveLimit,
                Rows: Array.Empty<FindComponentResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_components_injecting")]
    [Description(
        "Find every component that declares a [Inject] dependency on the given service " +
        "type. Matches by fully qualified service type name against ComponentApiRow.Injects. " +
        "Trailing '?' on the query is stripped so nullable annotations do not defeat the " +
        "match. Useful when tracing which views depend on a service you're about to rename, " +
        "relocate, or remove.")]
    public async Task<FindComponentsInjectingResponse> FindComponentsInjectingAsync(
        [Description("Fully qualified service type name (e.g. \"Acme.Services.IUserService\"). Trailing '?' is stripped before matching.")]
        string serviceQn,
        CancellationToken cancellationToken,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            if (string.IsNullOrWhiteSpace(serviceQn))
            {
                return new FindComponentsInjectingResponse(
                    Query: serviceQn ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<InjectingComponentResult>(),
                    Error: "service_qn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var normalized = StripNullableAnnotation(serviceQn.Trim());
            var matches = MatchInjectingComponents(snapshot, normalized);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindComponentsInjectingResponse(
                Query: serviceQn,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_components_injecting failed for {ServiceQn}", serviceQn);
            return new FindComponentsInjectingResponse(
                Query: serviceQn ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<InjectingComponentResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_route_definitions")]
    [Description(
        "Find the @page declaration(s) for a route template or component. The query is " +
        "matched two ways: (a) against the normalized route template (type constraints " +
        "stripped, lowercased, slashes collapsed), and (b) as a case-insensitive suffix " +
        "of ComponentFullName. Useful when you have a URL in hand and need the file, or " +
        "when you know the component name and want the route.")]
    public async Task<FindRouteDefinitionsResponse> FindRouteDefinitionsAsync(
        [Description("A route template (e.g. \"/users/{id}\") or a component name / FQN suffix (e.g. \"UserDetailsPage\").")]
        string templateOrComponent,
        CancellationToken cancellationToken,
        [Description("Optional maximum number of rows to return. Defaults to 50, capped at 500.")]
        int limit = DefaultLimit,
        [Description("Optional zero-based row offset for pagination. Defaults to 0.")]
        int offset = 0)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxLimit);
        var effectiveOffset = Math.Max(offset, 0);

        try
        {
            if (string.IsNullOrWhiteSpace(templateOrComponent))
            {
                return new FindRouteDefinitionsResponse(
                    Query: templateOrComponent ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<RouteDefinitionResult>(),
                    Error: "template_or_component parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = MatchRouteDefinitions(snapshot, templateOrComponent.Trim());
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindRouteDefinitionsResponse(
                Query: templateOrComponent,
                Total: matches.Count,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: page,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_route_definitions failed for {Query}", templateOrComponent);
            return new FindRouteDefinitionsResponse(
                Query: templateOrComponent ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<RouteDefinitionResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<FindComponentResult> MatchComponentsByName(
        IndexSnapshot snapshot,
        string query,
        bool fuzzy)
    {
        var result = new List<FindComponentResult>();
        var radius = Math.Max(2, query.Length / 4);
        var seenFqns = new HashSet<string>(StringComparer.Ordinal);

        foreach (var component in snapshot.RazorComponents)
        {
            var shortName = component.ComponentName;
            if (string.IsNullOrEmpty(shortName))
            {
                continue;
            }

            double score;
            if (string.Equals(shortName, query, StringComparison.OrdinalIgnoreCase))
            {
                score = ExactMatchScore;
            }
            else if (shortName.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                || shortName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                // WHY: substring / prefix matches score between the fuzzy floor and
                // exact so they rank above genuine fuzzy hits but below perfect
                // matches. A short-name length ratio is a cheap proxy for "how much
                // of the name did the query cover".
                var ratio = (double)query.Length / Math.Max(shortName.Length, query.Length);
                score = FuzzyBaseScore + ratio * 0.4;
            }
            else if (fuzzy)
            {
                var distance = LevenshteinDistance(shortName, query);
                if (distance > radius)
                {
                    continue;
                }

                score = FuzzyBaseScore + (1.0 - (double)distance / radius) * (FuzzyBaseScore - 0.01);
            }
            else
            {
                continue;
            }

            var fqnKey = component.ComponentFullName ?? $"{component.File}:{shortName}";
            if (!seenFqns.Add(fqnKey))
            {
                continue;
            }

            result.Add(new FindComponentResult(
                ComponentFullName: component.ComponentFullName ?? shortName,
                File: component.File,
                Score: score));
        }

        result.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return result;
    }

    private static List<InjectingComponentResult> MatchInjectingComponents(
        IndexSnapshot snapshot,
        string normalizedQuery)
    {
        var result = new List<InjectingComponentResult>();
        foreach (var api in snapshot.ComponentApis)
        {
            if (api.Injects.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var inject in api.Injects)
            {
                var serviceName = StripNullableAnnotation(inject.ServiceFullName);
                if (!string.Equals(serviceName, normalizedQuery, StringComparison.Ordinal))
                {
                    continue;
                }

                result.Add(new InjectingComponentResult(
                    ComponentFullName: api.ComponentFullName,
                    File: api.File,
                    InjectName: inject.PropertyName));
            }
        }

        return result;
    }

    private static List<RouteDefinitionResult> MatchRouteDefinitions(IndexSnapshot snapshot, string query)
    {
        var result = new List<RouteDefinitionResult>();
        var normalizedQuery = RouteNormalization.Normalize(query);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var page in snapshot.RazorPages)
        {
            var normalizedRoute = RouteNormalization.Normalize(page.RouteTemplate);
            var routeMatch = normalizedQuery.Length > 0
                && string.Equals(normalizedRoute, normalizedQuery, StringComparison.Ordinal);

            var componentMatch = page.ComponentFullName is { } fqn
                && fqn.EndsWith(query, StringComparison.OrdinalIgnoreCase);

            if (!routeMatch && !componentMatch)
            {
                continue;
            }

            // WHY: each (component, route) pair should surface at most once — a
            // component with two @page directives that both normalize to the same
            // route would otherwise double-report.
            var key = (page.ComponentFullName ?? page.ComponentName) + "|" + normalizedRoute;
            if (!seen.Add(key))
            {
                continue;
            }

            result.Add(new RouteDefinitionResult(
                ComponentFullName: page.ComponentFullName ?? page.ComponentName,
                RouteTemplate: page.RouteTemplate,
                File: page.File,
                Line: page.DeclLine));
        }

        return result;
    }

    private static string StripNullableAnnotation(string typeName)
    {
        if (typeName.Length > 0 && typeName[^1] == '?')
        {
            return typeName[..^1];
        }

        return typeName;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0)
        {
            return b.Length;
        }

        if (b.Length == 0)
        {
            return a.Length;
        }

        // WHY: case-insensitive distance — the short-name namespace of Blazor
        // components is effectively PascalCase and human memory is not case-
        // reliable. Working in lowercase keeps the DP simple.
        var s = a.ToLowerInvariant();
        var t = b.ToLowerInvariant();

        var previous = new int[t.Length + 1];
        var current = new int[t.Length + 1];

        for (var j = 0; j <= t.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= s.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= t.Length; j++)
            {
                var cost = s[i - 1] == t[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[t.Length];
    }

    private static List<RazorComponentRow> Filter(IndexSnapshot snapshot, Regex? matcher)
    {
        var result = new List<RazorComponentRow>(snapshot.RazorComponents.Length);
        foreach (var row in snapshot.RazorComponents)
        {
            if (matcher is not null && !matcher.IsMatch(NormalizePath(row.File)))
            {
                continue;
            }

            result.Add(row);
        }

        return result;
    }

    private static List<RazorPageRow> FilterPages(IndexSnapshot snapshot, Regex? matcher)
    {
        var result = new List<RazorPageRow>(snapshot.RazorPages.Length);
        foreach (var row in snapshot.RazorPages)
        {
            if (matcher is not null && !matcher.IsMatch(NormalizePath(row.File)))
            {
                continue;
            }

            result.Add(row);
        }

        return result;
    }

    /// <summary>
    /// Compiles a minimal wildcard glob into a case-insensitive regex.
    /// Supported tokens: <c>*</c> (any run of characters except path separator),
    /// <c>**</c> (any run of characters including path separators), and <c>?</c>
    /// (single character). Path separators are normalized to forward slashes
    /// before matching, so callers may write either <c>/</c> or <c>\</c>.
    /// </summary>
    /// <returns><see langword="null"/> when <paramref name="glob"/> is null/empty (match-all).</returns>
    private static Regex? BuildMatcher(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob))
        {
            return null;
        }

        var normalized = NormalizePath(glob);
        var pattern = GlobToRegex(normalized);
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string NormalizePath(string value) =>
        value.Replace('\\', '/');

    private static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2 + 4);

        // WHY: anchor the pattern unless the caller already asked for a prefix
        // wildcard. Unanchored regex against absolute paths is almost always
        // a foot-gun — "WidgetExample" would match every directory in the
        // tree containing the substring.
        sb.Append('^');

        // WHY: when the glob lacks any slash, callers almost certainly mean
        // "match by file name" — fold in an implicit "**/" prefix so
        // `list_razor_components("WidgetExample.razor")` just works.
        if (!glob.Contains('/'))
        {
            sb.Append(".*");
        }

        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        sb.Append(".*");
                        i++;
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '.':
                case '(':
                case ')':
                case '+':
                case '|':
                case '^':
                case '$':
                case '{':
                case '}':
                case '[':
                case ']':
                case '\\':
                    sb.Append('\\').Append(c);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}

/// <summary>
/// Structured response shape for <c>find_component</c>.
/// </summary>
public sealed record FindComponentResponse(
    string Query,
    int Total,
    int Limit,
    IReadOnlyList<FindComponentResult> Rows,
    string? Error);

/// <summary>
/// One match returned by <c>find_component</c>.
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name, or the short name when the component is yellow (unresolved).</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="Score">Match score — 1.0 for exact, ~0.5–0.9 for prefix/substring, 0.5–&lt;exact for fuzzy.</param>
public sealed record FindComponentResult(
    string ComponentFullName,
    string File,
    double Score);

/// <summary>
/// Structured response shape for <c>find_components_injecting</c>.
/// </summary>
public sealed record FindComponentsInjectingResponse(
    string Query,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<InjectingComponentResult> Rows,
    string? Error);

/// <summary>
/// One match returned by <c>find_components_injecting</c>.
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name of the component that declares the <c>[Inject]</c>.</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="InjectName">Property name on the component that receives the injected instance.</param>
public sealed record InjectingComponentResult(
    string ComponentFullName,
    string File,
    string InjectName);

/// <summary>
/// Structured response shape for <c>find_route_definitions</c>.
/// </summary>
public sealed record FindRouteDefinitionsResponse(
    string Query,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<RouteDefinitionResult> Rows,
    string? Error);

/// <summary>
/// One match returned by <c>find_route_definitions</c>.
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name of the page component, or the short name when unresolved.</param>
/// <param name="RouteTemplate">Raw <c>@page</c> template as written in source (pre-normalization).</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="Line">1-based line number of the <c>@page</c> directive, or <c>0</c> when no source mapping is available.</param>
public sealed record RouteDefinitionResult(
    string ComponentFullName,
    string RouteTemplate,
    string File,
    int Line);
