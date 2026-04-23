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
/// Attribute-binding query tools (C3, C4, C8) built on top of the
/// <see cref="IndexSnapshot.AttributeBindings"/> array populated by the
/// Batch 05 walker. Every <see cref="McpServerToolAttribute"/> method MUST
/// wrap its body in a try/catch and return a structured error row rather
/// than throwing across the MCP boundary — the MCP SDK hides raw exception
/// detail from callers, so yellow-state rows + an <c>Error</c> field beat a
/// generic failure.
/// </summary>
[McpServerToolType]
public sealed class BindingTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;
    private const int MaxExamplesPerGroup = 3;
    private const string GroupByComponent = "component";
    private const string GroupByType = "type";

    private readonly IndexService _indexService;
    private readonly ILogger<BindingTools> _logger;

    public BindingTools(IndexService indexService, ILogger<BindingTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "find_binding_targets")]
    [Description(
        "Find every @bind / @bind-{Param} site whose resolved value expression " +
        "points at the given property. Filters IndexSnapshot.AttributeBindings " +
        "to the four @bind variants (bind-value, bind-event, bind-get, bind-set) " +
        "and matches ValueSymbolFullName case-insensitively against the supplied " +
        "fully qualified property name. Coverage ceiling: interpolated @bind " +
        "expressions (e.g. @bind=\"@(Model.Foo)\") where the inner expression " +
        "cannot be resolved semantically return rows with resolved=false and a " +
        "reason — never silently dropped.")]
    public async Task<FindBindingTargetsResponse> FindBindingTargetsAsync(
        [Description("Fully qualified property name to match against ValueSymbolFullName, e.g. \"Acme.Models.User.Name\".")]
        string propertyQn,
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
            if (string.IsNullOrWhiteSpace(propertyQn))
            {
                return new FindBindingTargetsResponse(
                    Query: propertyQn ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<BindingTargetResult>(),
                    Error: "property_qn parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = MatchBindingTargets(snapshot, propertyQn.Trim());
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindBindingTargetsResponse(
                Query: propertyQn,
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
            _logger.LogError(ex, "find_binding_targets failed for {PropertyQn}", propertyQn);
            return new FindBindingTargetsResponse(
                Query: propertyQn ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<BindingTargetResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_parameter_passers")]
    [Description(
        "Find every parent component that passes a given parameter to the " +
        "specified child component. Filters IndexSnapshot.AttributeBindings " +
        "where ChildComponentFullName suffix-matches componentQn and " +
        "ParameterName equals parameterName (case-sensitive on the parameter " +
        "name, case-insensitive suffix on the component FQN so callers may " +
        "pass the short name). Anchor case: " +
        "find_parameter_passers(\"FloatingInputText\", \"Label\") resolves at " +
        "least one call site in the indexed solution. Unresolved rows are " +
        "surfaced with resolved=false + reason.")]
    public async Task<FindParameterPassersResponse> FindParameterPassersAsync(
        [Description("Child component fully qualified name or short-name suffix, e.g. \"FloatingInputText\".")]
        string componentQn,
        [Description("Parameter name on the child component, e.g. \"Label\". Matched case-sensitive.")]
        string parameterName,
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
            if (string.IsNullOrWhiteSpace(componentQn))
            {
                return new FindParameterPassersResponse(
                    ComponentQuery: componentQn ?? string.Empty,
                    ParameterName: parameterName ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<ParameterPasserResult>(),
                    Error: "component_qn parameter is required.");
            }

            if (string.IsNullOrWhiteSpace(parameterName))
            {
                return new FindParameterPassersResponse(
                    ComponentQuery: componentQn,
                    ParameterName: parameterName ?? string.Empty,
                    Total: 0,
                    Offset: effectiveOffset,
                    Limit: effectiveLimit,
                    Rows: Array.Empty<ParameterPasserResult>(),
                    Error: "parameter_name parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var matches = MatchParameterPassers(snapshot, componentQn.Trim(), parameterName);
            var page = matches
                .Skip(effectiveOffset)
                .Take(effectiveLimit)
                .ToList();

            return new FindParameterPassersResponse(
                ComponentQuery: componentQn,
                ParameterName: parameterName,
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
            _logger.LogError(
                ex,
                "find_parameter_passers failed for {ComponentQn}.{ParameterName}",
                componentQn,
                parameterName);
            return new FindParameterPassersResponse(
                ComponentQuery: componentQn ?? string.Empty,
                ParameterName: parameterName ?? string.Empty,
                Total: 0,
                Offset: effectiveOffset,
                Limit: effectiveLimit,
                Rows: Array.Empty<ParameterPasserResult>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool(Name = "find_bind_inventory")]
    [Description(
        "Inventory every @bind site in the solution, grouped either by " +
        "(child component + parameter) when groupBy=\"component\" or by " +
        "bound value symbol when groupBy=\"type\". Filters " +
        "IndexSnapshot.AttributeBindings to rows whose BindingKind starts " +
        "with \"bind-\". Each group carries callSiteCount plus up to 3 " +
        "example sites. Rows with a null grouping key (type mode with " +
        "unresolved ValueSymbolFullName) are skipped rather than folded " +
        "into an empty-string bucket. Coverage ceiling: interpolated @bind " +
        "expressions may collapse into the unresolved bucket even when the " +
        "binding kind is known.")]
    public async Task<FindBindInventoryResponse> FindBindInventoryAsync(
        CancellationToken cancellationToken,
        [Description("Grouping key — \"component\" groups by (child component, parameter), \"type\" groups by bound value symbol. Defaults to \"component\".")]
        string groupBy = GroupByComponent)
    {
        try
        {
            var mode = NormalizeGroupBy(groupBy);
            if (mode is null)
            {
                return new FindBindInventoryResponse(
                    GroupBy: groupBy ?? string.Empty,
                    Total: 0,
                    Rows: Array.Empty<BindInventoryGroup>(),
                    Error: $"group_by must be one of \"{GroupByComponent}\" or \"{GroupByType}\".");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var groups = BuildInventory(snapshot, mode);

            return new FindBindInventoryResponse(
                GroupBy: mode,
                Total: groups.Count,
                Rows: groups,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "find_bind_inventory failed for group_by={GroupBy}", groupBy);
            return new FindBindInventoryResponse(
                GroupBy: groupBy ?? string.Empty,
                Total: 0,
                Rows: Array.Empty<BindInventoryGroup>(),
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<BindingTargetResult> MatchBindingTargets(IndexSnapshot snapshot, string propertyQn)
    {
        var result = new List<BindingTargetResult>();
        foreach (var row in snapshot.AttributeBindings)
        {
            if (!IsBindKind(row.BindingKind))
            {
                continue;
            }

            if (row.ValueSymbolFullName is null)
            {
                continue;
            }

            if (!string.Equals(row.ValueSymbolFullName, propertyQn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(new BindingTargetResult(
                ParentFqn: row.ParentComponentFullName,
                ChildFqn: row.ChildComponentFullName,
                ParameterName: row.ParameterName,
                BindingKind: row.BindingKind,
                ValueExpression: row.ValueExpression,
                ValueSymbolFullName: row.ValueSymbolFullName,
                UsageFile: row.UsageFile,
                UsageLine: row.UsageLine,
                Resolved: row.Resolved,
                Reason: row.Reason));
        }

        return result;
    }

    private static List<ParameterPasserResult> MatchParameterPassers(
        IndexSnapshot snapshot,
        string componentQuery,
        string parameterName)
    {
        var result = new List<ParameterPasserResult>();
        foreach (var row in snapshot.AttributeBindings)
        {
            // WHY: parameter name is identifier-sensitive (C# is case-sensitive)
            // so equality must be ordinal; component FQN is matched as an
            // OrdinalIgnoreCase suffix so the caller may pass either the short
            // name ("FloatingInputText") or the full qualifier.
            if (!string.Equals(row.ParameterName, parameterName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!row.ChildComponentFullName.EndsWith(componentQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(new ParameterPasserResult(
                ParentFqn: row.ParentComponentFullName,
                ChildFqn: row.ChildComponentFullName,
                ValueExpression: row.ValueExpression,
                ValueSymbolFullName: row.ValueSymbolFullName,
                UsageFile: row.UsageFile,
                UsageLine: row.UsageLine,
                Resolved: row.Resolved,
                Reason: row.Reason));
        }

        return result;
    }

    private static List<BindInventoryGroup> BuildInventory(IndexSnapshot snapshot, string mode)
    {
        var buckets = new Dictionary<string, InventoryBucket>(StringComparer.Ordinal);

        foreach (var row in snapshot.AttributeBindings)
        {
            if (!IsBindKind(row.BindingKind))
            {
                continue;
            }

            var key = BuildGroupKey(row, mode);
            if (key is null)
            {
                continue;
            }

            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new InventoryBucket(
                    ChildFqn: row.ChildComponentFullName,
                    ParameterName: row.ParameterName,
                    ValueSymbolFullName: row.ValueSymbolFullName,
                    Examples: new List<BindInventoryExample>(MaxExamplesPerGroup));
                buckets.Add(key, bucket);
            }

            bucket.CallSiteCount++;
            if (bucket.Examples.Count < MaxExamplesPerGroup)
            {
                bucket.Examples.Add(new BindInventoryExample(
                    ParentFqn: row.ParentComponentFullName,
                    UsageFile: row.UsageFile,
                    UsageLine: row.UsageLine));
            }
        }

        var result = new List<BindInventoryGroup>(buckets.Count);
        foreach (var bucket in buckets.Values)
        {
            result.Add(new BindInventoryGroup(
                ChildComponentFullName: string.Equals(mode, GroupByComponent, StringComparison.Ordinal) ? bucket.ChildFqn : null,
                ParameterName: string.Equals(mode, GroupByComponent, StringComparison.Ordinal) ? bucket.ParameterName : null,
                ValueSymbolFullName: string.Equals(mode, GroupByType, StringComparison.Ordinal) ? bucket.ValueSymbolFullName : null,
                CallSiteCount: bucket.CallSiteCount,
                Examples: bucket.Examples));
        }

        return result;
    }

    private static string? BuildGroupKey(ComponentAttributeBindingRow row, string mode)
    {
        if (string.Equals(mode, GroupByComponent, StringComparison.Ordinal))
        {
            // WHY: the ChildComponentFullName is always set by the walker; the
            // parameter name is also always present. Neither is nullable, so a
            // null key here would mean the walker produced a malformed row.
            return row.ChildComponentFullName + "\u0000" + row.ParameterName;
        }

        // groupBy == "type" — skip rows whose value expression never resolved
        // into a symbol, mirroring the contract ("skip null group keys").
        return row.ValueSymbolFullName;
    }

    private static bool IsBindKind(string bindingKind) =>
        bindingKind.StartsWith("bind-", StringComparison.Ordinal);

    private static string? NormalizeGroupBy(string? groupBy)
    {
        if (string.IsNullOrWhiteSpace(groupBy))
        {
            return GroupByComponent;
        }

        var trimmed = groupBy.Trim();
        if (string.Equals(trimmed, GroupByComponent, StringComparison.OrdinalIgnoreCase))
        {
            return GroupByComponent;
        }

        if (string.Equals(trimmed, GroupByType, StringComparison.OrdinalIgnoreCase))
        {
            return GroupByType;
        }

        return null;
    }

    private sealed class InventoryBucket
    {
        public InventoryBucket(
            string ChildFqn,
            string ParameterName,
            string? ValueSymbolFullName,
            List<BindInventoryExample> Examples)
        {
            this.ChildFqn = ChildFqn;
            this.ParameterName = ParameterName;
            this.ValueSymbolFullName = ValueSymbolFullName;
            this.Examples = Examples;
        }

        public string ChildFqn { get; }
        public string ParameterName { get; }
        public string? ValueSymbolFullName { get; }
        public int CallSiteCount { get; set; }
        public List<BindInventoryExample> Examples { get; }
    }
}

/// <summary>
/// Structured response shape for <c>find_binding_targets</c>.
/// </summary>
public sealed record FindBindingTargetsResponse(
    string Query,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<BindingTargetResult> Rows,
    string? Error);

/// <summary>
/// One match row returned by <c>find_binding_targets</c>.
/// </summary>
public sealed record BindingTargetResult(
    string ParentFqn,
    string ChildFqn,
    string ParameterName,
    string BindingKind,
    string ValueExpression,
    string? ValueSymbolFullName,
    string UsageFile,
    int UsageLine,
    bool Resolved,
    string? Reason);

/// <summary>
/// Structured response shape for <c>find_parameter_passers</c>.
/// </summary>
public sealed record FindParameterPassersResponse(
    string ComponentQuery,
    string ParameterName,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<ParameterPasserResult> Rows,
    string? Error);

/// <summary>
/// One match row returned by <c>find_parameter_passers</c>.
/// </summary>
public sealed record ParameterPasserResult(
    string ParentFqn,
    string ChildFqn,
    string ValueExpression,
    string? ValueSymbolFullName,
    string UsageFile,
    int UsageLine,
    bool Resolved,
    string? Reason);

/// <summary>
/// Structured response shape for <c>find_bind_inventory</c>.
/// </summary>
public sealed record FindBindInventoryResponse(
    string GroupBy,
    int Total,
    IReadOnlyList<BindInventoryGroup> Rows,
    string? Error);

/// <summary>
/// One aggregated @bind group returned by <c>find_bind_inventory</c>.
/// </summary>
/// <param name="ChildComponentFullName">Populated when grouped by <c>component</c>.</param>
/// <param name="ParameterName">Populated when grouped by <c>component</c>.</param>
/// <param name="ValueSymbolFullName">Populated when grouped by <c>type</c>.</param>
/// <param name="CallSiteCount">Total number of @bind rows that fell into this group.</param>
/// <param name="Examples">Up to three representative call sites, in walker order.</param>
public sealed record BindInventoryGroup(
    string? ChildComponentFullName,
    string? ParameterName,
    string? ValueSymbolFullName,
    int CallSiteCount,
    IReadOnlyList<BindInventoryExample> Examples);

/// <summary>
/// One representative call site inside a <see cref="BindInventoryGroup"/>.
/// </summary>
public sealed record BindInventoryExample(
    string ParentFqn,
    string UsageFile,
    int UsageLine);
