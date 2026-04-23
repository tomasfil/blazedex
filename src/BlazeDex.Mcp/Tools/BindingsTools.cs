using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Event-handler binding query tools. Every <see cref="McpServerToolAttribute"/>
/// method MUST wrap its body in a try/catch and return a structured error row
/// rather than throwing across the MCP boundary.
/// </summary>
[McpServerToolType]
public sealed class BindingsTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;

    private readonly IndexService _indexService;
    private readonly ILogger<BindingsTools> _logger;

    public BindingsTools(IndexService indexService, ILogger<BindingsTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "find_handler_bindings")]
    [Description(
        "Find every .razor markup site that wires a code-behind handler to an " +
        "EventCallback. Resolves EventCallback.Factory.Create(this, Handler) " +
        "invocations from the Razor source generator and maps them back to the " +
        "source .razor line via #line directives. Matches by short name " +
        "(case-insensitive) or by fully qualified method name suffix — e.g. " +
        "\"HandleValueChanged\" or \"WidgetExampleBase.HandleValueChanged\".")]
    public async Task<FindHandlerBindingsResponse> FindHandlerBindingsAsync(
        [Description("Handler short name (e.g. \"HandleValueChanged\") or fully qualified method name suffix.")]
        string methodQn,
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
            if (string.IsNullOrWhiteSpace(methodQn))
            {
                return new FindHandlerBindingsResponse(
                    Query: methodQn ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<HandlerBindingRow>(),
                    Error: "method_qn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = Match(snapshot, methodQn);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindHandlerBindingsResponse(
                Query: methodQn,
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
            _logger.LogError(ex, "find_handler_bindings failed for {MethodQn}", methodQn);
            return new FindHandlerBindingsResponse(
                Query: methodQn ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<HandlerBindingRow>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<HandlerBindingRow> Match(IndexSnapshot snapshot, string query)
    {
        // WHY: mirrors ComponentTools.Match — short-name case-insensitive equality
        // OR FQN case-insensitive suffix. Keeps callers free to paste either the
        // bare method name or a `Type.Method` qualifier without extra plumbing.
        var trimmed = query.Trim();
        var result = new List<HandlerBindingRow>();
        foreach (var row in snapshot.HandlerBindings)
        {
            if (string.Equals(row.HandlerName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(row);
                continue;
            }

            if (row.HandlerFullName is { } full
                && full.EndsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(row);
            }
        }

        return result;
    }
}
