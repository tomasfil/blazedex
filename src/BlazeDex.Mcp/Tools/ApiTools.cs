using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Blazor component API inspection tool — returns the <c>[Parameter]</c>,
/// <c>EventCallback</c>, and <c>[Inject]</c> surface of a single component.
/// </summary>
/// <remarks>
/// Every <see cref="McpServerToolAttribute"/> method MUST wrap its body in a
/// try/catch and return a structured error response rather than throwing
/// across the MCP boundary (CLAUDE.md tool-boundary rule).
/// </remarks>
[McpServerToolType]
public sealed class ApiTools
{
    private readonly IndexService _indexService;
    private readonly ILogger<ApiTools> _logger;

    public ApiTools(IndexService indexService, ILogger<ApiTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "get_component_api")]
    [Description(
        "Return the public API surface of a single Blazor component — every [Parameter] " +
        "property, every EventCallback/EventCallback<T> event, and every [Inject] service " +
        "dependency. Matches by component short name (case-insensitive) or fully qualified " +
        "type name suffix. When multiple components match the short name, the exact-name " +
        "match wins and any other matches are returned in the 'alternates' field.")]
    public async Task<GetComponentApiResponse> GetComponentApiAsync(
        [Description("Component short name (e.g. \"WidgetExample\") or fully qualified type name suffix.")]
        string componentQn,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(componentQn))
            {
                return new GetComponentApiResponse(
                    Query: componentQn ?? string.Empty,
                    Row: null,
                    Alternates: Array.Empty<string>(),
                    Error: "componentQn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = Match(snapshot, componentQn);

            if (matches.Count == 0)
            {
                return new GetComponentApiResponse(
                    Query: componentQn,
                    Row: null,
                    Alternates: Array.Empty<string>(),
                    Error: $"no component matches '{componentQn}'.");
            }

            var primary = matches[0];
            var alternates = new List<string>(matches.Count - 1);
            for (var i = 1; i < matches.Count; i++)
            {
                alternates.Add(matches[i].ComponentFullName);
            }

            if (alternates.Count > 0)
            {
                // WHY: surface ambiguity in-band so the caller knows there were
                // sibling matches without failing the call — yellow > red.
                var ambiguityReason =
                    $"ambiguous query '{componentQn}' — {matches.Count} components matched; returning '{primary.ComponentFullName}'";
                primary = primary with
                {
                    Reason = primary.Reason is null
                        ? ambiguityReason
                        : $"{primary.Reason}; {ambiguityReason}",
                };
            }

            return new GetComponentApiResponse(
                Query: componentQn,
                Row: primary,
                Alternates: alternates,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "get_component_api failed for {ComponentQn}", componentQn);
            return new GetComponentApiResponse(
                Query: componentQn ?? string.Empty,
                Row: null,
                Alternates: Array.Empty<string>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns every <see cref="ComponentApiRow"/> whose short name equals
    /// <paramref name="query"/> (case-insensitive) or whose fully qualified
    /// name ends with <paramref name="query"/>. Exact short-name matches are
    /// ordered first so ambiguity disambiguation can prefer the obvious pick.
    /// </summary>
    private static List<ComponentApiRow> Match(IndexSnapshot snapshot, string query)
    {
        var trimmed = query.Trim();
        var exact = new List<ComponentApiRow>();
        var suffix = new List<ComponentApiRow>();

        foreach (var row in snapshot.ComponentApis)
        {
            if (string.Equals(row.ComponentName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                exact.Add(row);
                continue;
            }

            if (row.ComponentFullName.EndsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                suffix.Add(row);
            }
        }

        if (exact.Count > 0)
        {
            exact.AddRange(suffix);
            return exact;
        }

        return suffix;
    }
}
