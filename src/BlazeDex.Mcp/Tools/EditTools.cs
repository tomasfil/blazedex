using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BlazeDex.Mcp.Tools;

/// <summary>
/// Blazor component edit tools. The only Phase 2 edit tool is
/// <c>add_parameter</c>, which inserts a new <c>[Parameter]</c> property
/// into a component's code-behind partial (preferred) or into the
/// component's <c>@code { }</c> block (fallback).
/// </summary>
/// <remarks>
/// <para>
/// Dry-run by default (<c>apply=false</c>). On <c>apply=true</c> the write
/// is staged to a temporary file in the same directory as the target and
/// then promoted via <see cref="File.Move(string, string, bool)"/> so the
/// visible write is atomic on NTFS.
/// </para>
/// <para>
/// Every method wraps its body in try/catch and returns a structured
/// error response rather than throwing across the MCP boundary
/// (CLAUDE.md tool-boundary rule).
/// </para>
/// </remarks>
[McpServerToolType]
public sealed class EditTools
{
    // WHY: primitive + commonly-injected service types that are known to resolve
    // without needing to re-run Roslyn. Types outside this set are not rejected —
    // they pass through with a warning and may still fail at compile time.
    private static readonly HashSet<string> KnownPrimitiveTypes = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "char", "decimal", "double", "float",
        "int", "uint", "long", "ulong", "short", "ushort", "object", "string",
        "System.Boolean", "System.Byte", "System.SByte", "System.Char",
        "System.Decimal", "System.Double", "System.Single", "System.Int32",
        "System.UInt32", "System.Int64", "System.UInt64", "System.Int16",
        "System.UInt16", "System.Object", "System.String",
        "System.DateTime", "System.DateTimeOffset", "System.TimeSpan",
        "System.Guid", "System.Uri",
        // WHY: common Blazor framework types that always resolve
        "RenderFragment", "Microsoft.AspNetCore.Components.RenderFragment",
        "ElementReference", "Microsoft.AspNetCore.Components.ElementReference",
        "MarkupString", "Microsoft.AspNetCore.Components.MarkupString",
        "ComponentBase", "Microsoft.AspNetCore.Components.ComponentBase",
    };

    // WHY: per-file semaphore prevents concurrent apply calls from clobbering
    // each other when targeting the same file (Gap #38).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly IndexService _indexService;
    private readonly ILogger<EditTools> _logger;

    public EditTools(IndexService indexService, ILogger<EditTools> logger)
    {
        _indexService = indexService;
        _logger = logger;
    }

    [McpServerTool(Name = "add_parameter")]
    [Description(
        "Insert a new [Parameter] property into a Blazor component. Dry-run by " +
        "default (apply=false) — returns the unified diff without writing. Pass " +
        "apply=true to perform an atomic temp-file-then-rename write. Target " +
        "selection prefers the sibling .razor.cs code-behind; if absent, the " +
        "tool inserts into the component's @code { } block inside the .razor " +
        "file. Validation gates: (a) component must resolve, (b) target file " +
        "must parse without C# errors, (c) parameter name must not already " +
        "exist, (d) simple primitive/known type sanity (complex types may only " +
        "fail at compile time — warned but not refused), (e) target file must " +
        "have no unsaved edits relative to the freshness snapshot. On " +
        "successful apply the Tier 1 cache is invalidated so the next tool " +
        "call re-indexes.")]
    public async Task<AddParameterResponse> AddParameterAsync(
        [Description("Component short name (e.g. \"WidgetExample\") or fully qualified type name suffix.")]
        string componentQn,
        [Description("Parameter property name (PascalCase).")]
        string paramName,
        [Description("Parameter C# type (e.g. \"string\", \"int?\", \"EventCallback<bool>\").")]
        string paramType,
        [Description("Optional default value expression (e.g. \"\\\"hello\\\"\", \"0\"). Omit for no initializer.")]
        string? defaultValue,
        [Description("When true, writes the change to disk atomically; otherwise returns the dry-run diff only.")]
        bool apply,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(componentQn))
            {
                return Failure("componentQn parameter is required.");
            }

            if (string.IsNullOrWhiteSpace(paramName))
            {
                return Failure("paramName parameter is required.");
            }

            if (string.IsNullOrWhiteSpace(paramType))
            {
                return Failure("paramType parameter is required.");
            }

            var snapshot = await _indexService.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var component = ResolveComponent(snapshot, componentQn);
            if (component is null)
            {
                return Failure("component not found");
            }

            if (component.Parameters.Any(p => string.Equals(p.Name, paramName, StringComparison.Ordinal)))
            {
                return Failure($"parameter '{paramName}' already exists on '{component.ComponentFullName}'");
            }

            var warnings = new List<string>();
            if (!IsKnownResolvableType(paramType, component, snapshot))
            {
                warnings.Add(
                    $"type '{paramType}' could not be statically verified; it may still fail at compile time");
            }

            var (targetFile, targetKind) = SelectTargetFile(component);
            if (targetFile is null)
            {
                return Failure(
                    "no writable target file — neither a .razor.cs code-behind nor an @code { } block was found");
            }

            if (!File.Exists(targetFile))
            {
                return Failure($"target file does not exist: {targetFile}");
            }

            var preStat = Stat(targetFile);
            var originalText = await File.ReadAllTextAsync(targetFile, cancellationToken).ConfigureAwait(false);

            if (targetKind == TargetKind.CodeBehind)
            {
                var parseError = TryGetParseError(originalText, targetFile);
                if (parseError is not null)
                {
                    return Failure($"target file has C# parse errors: {parseError}");
                }
            }

            var (newText, placementReason) = targetKind switch
            {
                TargetKind.CodeBehind => InsertIntoCodeBehind(originalText, paramName, paramType, defaultValue),
                TargetKind.RazorCodeBlock => InsertIntoRazorCodeBlock(originalText, paramName, paramType, defaultValue),
                _ => (null, "unsupported target kind"),
            };

            if (newText is null)
            {
                return Failure($"placement failed: {placementReason}");
            }

            if (placementReason is { Length: > 0 })
            {
                warnings.Add(placementReason);
            }

            var diff = BuildUnifiedDiff(targetFile, originalText, newText);

            if (!apply)
            {
                return new AddParameterResponse(
                    Success: true,
                    Diff: diff,
                    TargetFile: targetFile,
                    Warnings: warnings,
                    Applied: false,
                    Error: null);
            }

            // WHY: per-file semaphore prevents concurrent apply calls from
            // racing on stat-check + write + move for the same target file.
            var normalizedPath = Path.GetFullPath(targetFile);
            var fileLock = _fileLocks.GetOrAdd(normalizedPath, _ => new SemaphoreSlim(1, 1));
            await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var postStat = Stat(targetFile);
                if (!preStat.Equals(postStat))
                {
                    return Failure(
                        "file has unsaved changes — on-disk state drifted between read and apply; retry");
                }

                var projectPath = FindProjectPathForComponent(snapshot, component);
                WriteAtomic(targetFile, newText);

                if (projectPath is not null)
                {
                    await _indexService
                        .InvalidateProjectAsync(projectPath, cancellationToken)
                        .ConfigureAwait(false);
                }

                return new AddParameterResponse(
                    Success: true,
                    Diff: diff,
                    TargetFile: targetFile,
                    Warnings: warnings,
                    Applied: true,
                    Error: null);
            }
            finally
            {
                fileLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "add_parameter failed for {ComponentQn}.{ParamName}", componentQn, paramName);
            return Failure($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static AddParameterResponse Failure(string error) =>
        new(
            Success: false,
            Diff: null,
            TargetFile: null,
            Warnings: Array.Empty<string>(),
            Applied: false,
            Error: error);

    internal static ComponentApiRow? ResolveComponent(IndexSnapshot snapshot, string query)
    {
        var trimmed = query.Trim();
        ComponentApiRow? exact = null;
        ComponentApiRow? suffix = null;

        foreach (var row in snapshot.ComponentApis)
        {
            if (string.Equals(row.ComponentName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                exact ??= row;
                continue;
            }

            if (row.ComponentFullName.EndsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                suffix ??= row;
            }
        }

        return exact ?? suffix;
    }

    internal static bool IsKnownResolvableType(
        string paramType,
        ComponentApiRow component,
        IndexSnapshot? snapshot = null)
    {
        var trimmed = paramType.Trim().TrimEnd('?').Trim();

        // WHY: strip generic arity (e.g. "RenderFragment<TItem>") so the base
        // name is matched against known types.
        var genericOpen = trimmed.IndexOf('<');
        var baseName = genericOpen >= 0 ? trimmed.Substring(0, genericOpen) : trimmed;

        if (KnownPrimitiveTypes.Contains(baseName))
        {
            return true;
        }

        if (baseName.StartsWith("EventCallback", StringComparison.Ordinal))
        {
            return true;
        }

        if (baseName.StartsWith("RenderFragment", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var inject in component.Injects)
        {
            if (string.Equals(inject.ServiceFullName, trimmed, StringComparison.Ordinal)
                || inject.ServiceFullName.EndsWith("." + trimmed, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // WHY: match against known component FQNs so component types used as
        // parameter types (e.g. a parent component passing itself) pass the
        // gate without a warning.
        if (snapshot is not null)
        {
            foreach (var rc in snapshot.RazorComponents)
            {
                if (rc.ComponentFullName is not null
                    && (string.Equals(rc.ComponentName, baseName, StringComparison.OrdinalIgnoreCase)
                        || rc.ComponentFullName.EndsWith("." + baseName, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (string? Path, TargetKind Kind) SelectTargetFile(ComponentApiRow component)
    {
        if (!string.IsNullOrWhiteSpace(component.CodeBehindFile) && File.Exists(component.CodeBehindFile))
        {
            return (component.CodeBehindFile, TargetKind.CodeBehind);
        }

        if (!string.IsNullOrWhiteSpace(component.File) && File.Exists(component.File))
        {
            return (component.File, TargetKind.RazorCodeBlock);
        }

        return (null, TargetKind.None);
    }

    private static string? FindProjectPathForComponent(IndexSnapshot snapshot, ComponentApiRow component)
    {
        foreach (var project in snapshot.ProjectSnapshots.Values)
        {
            foreach (var api in project.ComponentApis)
            {
                if (string.Equals(api.ComponentFullName, component.ComponentFullName, StringComparison.Ordinal))
                {
                    return project.ProjectPath;
                }
            }
        }

        return null;
    }

    private static string? TryGetParseError(string source, string path)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        foreach (var diag in tree.GetDiagnostics())
        {
            if (diag.Severity == DiagnosticSeverity.Error)
            {
                var mapped = diag.Location.GetMappedLineSpan();
                return $"{diag.Id} at line {mapped.StartLinePosition.Line + 1}: {diag.GetMessage()}";
            }
        }

        return null;
    }

    /// <summary>
    /// Wraps the @code block body in a synthetic class and parses it to detect
    /// C# syntax errors. Returns the first error diagnostic message, or
    /// <see langword="null"/> when the block body parses clean.
    /// </summary>
    private static string? TryGetCodeBlockParseError(string blockBody)
    {
        const string syntheticHead = "class __SyntheticGate {\n";
        const string syntheticTail = "\n}";
        var wrapped = syntheticHead + blockBody + syntheticTail;

        var tree = CSharpSyntaxTree.ParseText(wrapped);
        foreach (var diag in tree.GetDiagnostics())
        {
            if (diag.Severity == DiagnosticSeverity.Error)
            {
                // WHY: adjust reported line back into the block body by subtracting
                // the synthetic wrapper's contribution (1 line for the class header).
                var lineSpan = diag.Location.GetMappedLineSpan();
                var adjustedLine = Math.Max(1, lineSpan.StartLinePosition.Line);
                return $"{diag.Id} at @code line {adjustedLine}: {diag.GetMessage()}";
            }
        }

        return null;
    }

    private static (string? NewText, string Reason) InsertIntoCodeBehind(
        string source,
        string paramName,
        string paramType,
        string? defaultValue)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetRoot();

        // WHY: walk the syntax tree to find the last property whose attribute
        // list contains [Parameter]. We rely on token text matching rather
        // than semantic resolution because the tool runs without a compilation.
        SyntaxNode? lastParameterProperty = null;
        foreach (var prop in root.DescendantNodes())
        {
            if (prop is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax propertyDecl)
            {
                continue;
            }

            if (HasParameterAttribute(propertyDecl))
            {
                lastParameterProperty = propertyDecl;
            }
        }

        if (lastParameterProperty is null)
        {
            return (null, "no existing [Parameter] property found in code-behind — cannot infer placement");
        }

        var indentation = InferIndentationFromNode(source, lastParameterProperty);
        var block = BuildParameterBlock(paramName, paramType, defaultValue, indentation);
        var span = lastParameterProperty.FullSpan;

        // WHY: FullSpan includes the trailing trivia (newline) of the property,
        // so inserting block+newline directly after it lands the new property
        // on its own line with matching indentation.
        var insertPos = span.End;
        var newText = source.Insert(insertPos, block);
        return (newText, string.Empty);
    }

    private static (string? NewText, string Reason) InsertIntoRazorCodeBlock(
        string source,
        string paramName,
        string paramType,
        string? defaultValue)
    {
        var codeBlockStart = FindAtCodeBlockBodyStart(source);
        if (codeBlockStart < 0)
        {
            return (null, "no @code { } block found in .razor source");
        }

        var codeBlockEnd = FindMatchingCloseBrace(source, codeBlockStart);
        if (codeBlockEnd < 0)
        {
            return (null, "@code { } block has unbalanced braces");
        }

        var blockBody = source.Substring(codeBlockStart + 1, codeBlockEnd - codeBlockStart - 1);

        var codeBlockParseError = TryGetCodeBlockParseError(blockBody);
        if (codeBlockParseError is not null)
        {
            return (null, $"parse errors in @code block: {codeBlockParseError}");
        }
        var offsetOfLastParam = FindLastParameterAttributePropertyEnd(blockBody);
        var indentation = offsetOfLastParam >= 0
            ? InferIndentationFromOffset(blockBody, offsetOfLastParam)
            : "    ";

        var block = BuildParameterBlock(paramName, paramType, defaultValue, indentation);

        int absoluteInsertPos;
        string reason;
        if (offsetOfLastParam >= 0)
        {
            absoluteInsertPos = codeBlockStart + 1 + offsetOfLastParam;
            reason = string.Empty;
        }
        else
        {
            absoluteInsertPos = codeBlockStart + 1;
            reason = "no existing [Parameter] property in @code block — inserted at top of block";
        }

        var newText = source.Insert(absoluteInsertPos, block);
        return (newText, reason);
    }

    private static bool HasParameterAttribute(Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property)
    {
        foreach (var list in property.AttributeLists)
        {
            foreach (var attr in list.Attributes)
            {
                var name = attr.Name.ToString();
                if (string.Equals(name, "Parameter", StringComparison.Ordinal)
                    || name.EndsWith(".Parameter", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string InferIndentationFromNode(string source, SyntaxNode node)
    {
        var span = node.FullSpan;
        return InferIndentationFromOffset(source, span.Start);
    }

    private static string InferIndentationFromOffset(string source, int offset)
    {
        // WHY: walk backwards from offset to the start of the logical line,
        // then forwards collecting whitespace. Matches tab/space character
        // and width of the existing block.
        var lineStart = offset;
        while (lineStart > 0 && source[lineStart - 1] != '\n')
        {
            lineStart--;
        }

        var end = lineStart;
        while (end < source.Length && (source[end] == ' ' || source[end] == '\t'))
        {
            end++;
        }

        return source.Substring(lineStart, end - lineStart);
    }

    private static string BuildParameterBlock(
        string paramName,
        string paramType,
        string? defaultValue,
        string indentation)
    {
        var sb = new StringBuilder();
        sb.Append(Environment.NewLine);
        sb.Append(indentation).Append("[Parameter]").Append(Environment.NewLine);
        sb.Append(indentation).Append("public ").Append(paramType.Trim()).Append(' ').Append(paramName.Trim());
        sb.Append(" { get; set; }");
        if (!string.IsNullOrWhiteSpace(defaultValue))
        {
            sb.Append(" = ").Append(defaultValue).Append(';');
        }

        sb.Append(Environment.NewLine);
        return sb.ToString();
    }

    private static int FindAtCodeBlockBodyStart(string source)
    {
        // WHY: .razor source is not a Roslyn SyntaxTree; scan text for "@code"
        // followed by an optional whitespace run and then '{'. To avoid misfires
        // on @code inside Razor comments (@* *@) or HTML <code> tags, we build a
        // working copy with those regions replaced by spaces. The indices stay
        // valid because replacement preserves length.
        var sanitized = SanitizeForAtCodeScan(source);

        var index = 0;
        while (index < sanitized.Length)
        {
            var at = sanitized.IndexOf("@code", index, StringComparison.Ordinal);
            if (at < 0)
            {
                return -1;
            }

            var cursor = at + "@code".Length;
            while (cursor < sanitized.Length && (sanitized[cursor] == ' ' || sanitized[cursor] == '\t' || sanitized[cursor] == '\r' || sanitized[cursor] == '\n'))
            {
                cursor++;
            }

            if (cursor < sanitized.Length && sanitized[cursor] == '{')
            {
                return cursor;
            }

            index = at + 1;
        }

        return -1;
    }

    /// <summary>
    /// Returns a copy of <paramref name="source"/> with Razor comment blocks
    /// (<c>@* ... *@</c>) and HTML <c>&lt;code&gt;...&lt;/code&gt;</c> tag
    /// content replaced by spaces. The replacement preserves string length so
    /// index arithmetic against the original stays correct.
    /// </summary>
    private static string SanitizeForAtCodeScan(string source)
    {
        var chars = source.ToCharArray();

        // WHY: replace Razor comment interiors with spaces first
        var commentStart = 0;
        while (commentStart < chars.Length - 1)
        {
            var idx = source.IndexOf("@*", commentStart, StringComparison.Ordinal);
            if (idx < 0)
            {
                break;
            }

            var endIdx = source.IndexOf("*@", idx + 2, StringComparison.Ordinal);
            if (endIdx < 0)
            {
                // WHY: unclosed Razor comment — blank from @* to end of file
                BlankRange(chars, idx, chars.Length);
                break;
            }

            BlankRange(chars, idx, endIdx + 2);
            commentStart = endIdx + 2;
        }

        // WHY: replace HTML <code>...</code> tag content with spaces
        var codeTagStart = 0;
        while (codeTagStart < chars.Length)
        {
            var openTag = IndexOfCaseInsensitive(chars, "<code", codeTagStart);
            if (openTag < 0)
            {
                break;
            }

            // WHY: find the closing '>' of the <code...> open tag
            var openTagEnd = Array.IndexOf(chars, '>', openTag + 5);
            if (openTagEnd < 0)
            {
                break;
            }

            var closeTag = IndexOfCaseInsensitive(chars, "</code>", openTagEnd + 1);
            if (closeTag < 0)
            {
                break;
            }

            // WHY: blank from '<code' through '</code>' inclusive
            BlankRange(chars, openTag, closeTag + "</code>".Length);
            codeTagStart = closeTag + "</code>".Length;
        }

        return new string(chars);
    }

    private static void BlankRange(char[] chars, int start, int end)
    {
        for (var i = start; i < end && i < chars.Length; i++)
        {
            chars[i] = ' ';
        }
    }

    private static int IndexOfCaseInsensitive(char[] chars, string needle, int startIndex)
    {
        var needleLength = needle.Length;
        var limit = chars.Length - needleLength;
        for (var i = startIndex; i <= limit; i++)
        {
            var match = true;
            for (var j = 0; j < needleLength; j++)
            {
                if (char.ToLowerInvariant(chars[i + j]) != char.ToLowerInvariant(needle[j]))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindMatchingCloseBrace(string source, int openBraceIndex)
    {
        var depth = 0;
        for (var i = openBraceIndex; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static int FindLastParameterAttributePropertyEnd(string blockBody)
    {
        // WHY: the @code block body is C#; wrap it in a synthetic class and parse
        // so we can reuse the same property-detection path as the code-behind.
        // The wrapper offset is constant, so offsets map back cleanly.
        const string wrapperHead = "class __Probe {";
        const string wrapperTail = "}";
        var wrapped = wrapperHead + blockBody + wrapperTail;
        var tree = CSharpSyntaxTree.ParseText(wrapped);
        var root = tree.GetRoot();

        Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax? lastParam = null;
        foreach (var node in root.DescendantNodes())
        {
            if (node is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax prop
                && HasParameterAttribute(prop))
            {
                lastParam = prop;
            }
        }

        if (lastParam is null)
        {
            return -1;
        }

        var wrappedEnd = lastParam.FullSpan.End;
        var bodyEnd = wrappedEnd - wrapperHead.Length;
        if (bodyEnd < 0 || bodyEnd > blockBody.Length)
        {
            return -1;
        }

        return bodyEnd;
    }

    private const int DiffContextLines = 3;

    internal static string BuildUnifiedDiff(string path, string original, string modified)
    {
        var originalLines = SplitLines(original);
        var modifiedLines = SplitLines(modified);

        var lcs = ComputeLcs(originalLines, modifiedLines);
        var hunks = BuildHunks(originalLines, modifiedLines, lcs);

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(path).Append(Environment.NewLine);
        sb.Append("+++ b/").Append(path).Append(Environment.NewLine);

        foreach (var hunk in hunks)
        {
            sb.Append("@@ -").Append(hunk.OrigStart + 1).Append(',').Append(hunk.OrigCount)
              .Append(" +").Append(hunk.ModStart + 1).Append(',').Append(hunk.ModCount)
              .Append(" @@").Append(Environment.NewLine);

            foreach (var (prefix, line) in hunk.Lines)
            {
                sb.Append(prefix).Append(line).Append(Environment.NewLine);
            }
        }

        return sb.ToString();
    }

    internal static string[] SplitLines(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = StripTrailingCarriageReturn(lines[i]);
        }

        return lines;
    }

    /// <summary>
    /// Computes the longest common subsequence table between two line arrays.
    /// Returns a 2D table where <c>table[i,j]</c> holds the LCS length of
    /// <c>a[0..i-1]</c> and <c>b[0..j-1]</c>.
    /// </summary>
    internal static int[,] ComputeLcs(string[] a, string[] b)
    {
        var m = a.Length;
        var n = b.Length;
        var table = new int[m + 1, n + 1];

        for (var i = 1; i <= m; i++)
        {
            for (var j = 1; j <= n; j++)
            {
                if (string.Equals(a[i - 1], b[j - 1], StringComparison.Ordinal))
                {
                    table[i, j] = table[i - 1, j - 1] + 1;
                }
                else
                {
                    table[i, j] = Math.Max(table[i - 1, j], table[i, j - 1]);
                }
            }
        }

        return table;
    }

    /// <summary>
    /// Walks the LCS table to identify change regions and emits context-aware
    /// unified diff hunks with <see cref="DiffContextLines"/> lines of context.
    /// </summary>
    internal static List<DiffHunk> BuildHunks(string[] orig, string[] mod, int[,] lcs)
    {
        // WHY: collect raw diff operations by backtracking the LCS table, then
        // group into context-aware hunks.
        var ops = new List<(DiffOp Op, int OrigIdx, int ModIdx)>();
        var i = orig.Length;
        var j = mod.Length;

        while (i > 0 || j > 0)
        {
            if (i > 0 && j > 0 && string.Equals(orig[i - 1], mod[j - 1], StringComparison.Ordinal))
            {
                ops.Add((DiffOp.Equal, i - 1, j - 1));
                i--;
                j--;
            }
            else if (j > 0 && (i == 0 || lcs[i, j - 1] >= lcs[i - 1, j]))
            {
                ops.Add((DiffOp.Add, -1, j - 1));
                j--;
            }
            else
            {
                ops.Add((DiffOp.Remove, i - 1, -1));
                i--;
            }
        }

        ops.Reverse();

        // WHY: identify contiguous change regions (non-Equal runs) and build
        // hunks with surrounding context lines.
        var changeRegions = new List<(int Start, int End)>();
        var regionStart = -1;
        for (var idx = 0; idx < ops.Count; idx++)
        {
            if (ops[idx].Op != DiffOp.Equal)
            {
                if (regionStart < 0)
                {
                    regionStart = idx;
                }
            }
            else if (regionStart >= 0)
            {
                changeRegions.Add((regionStart, idx - 1));
                regionStart = -1;
            }
        }

        if (regionStart >= 0)
        {
            changeRegions.Add((regionStart, ops.Count - 1));
        }

        if (changeRegions.Count == 0)
        {
            return [];
        }

        // WHY: merge overlapping context windows into single hunks
        var mergedRegions = new List<(int Start, int End)>();
        var (curStart, curEnd) = changeRegions[0];
        curStart = Math.Max(0, curStart - DiffContextLines);
        curEnd = Math.Min(ops.Count - 1, curEnd + DiffContextLines);

        for (var r = 1; r < changeRegions.Count; r++)
        {
            var nextStart = Math.Max(0, changeRegions[r].Start - DiffContextLines);
            var nextEnd = Math.Min(ops.Count - 1, changeRegions[r].End + DiffContextLines);

            if (nextStart <= curEnd + 1)
            {
                curEnd = nextEnd;
            }
            else
            {
                mergedRegions.Add((curStart, curEnd));
                curStart = nextStart;
                curEnd = nextEnd;
            }
        }

        mergedRegions.Add((curStart, curEnd));

        var hunks = new List<DiffHunk>(mergedRegions.Count);
        foreach (var (mStart, mEnd) in mergedRegions)
        {
            var lines = new List<(char Prefix, string Line)>();
            var origLineStart = -1;
            var modLineStart = -1;
            var origCount = 0;
            var modCount = 0;

            for (var idx = mStart; idx <= mEnd; idx++)
            {
                var (op, oi, mi) = ops[idx];
                switch (op)
                {
                    case DiffOp.Equal:
                        if (origLineStart < 0)
                        {
                            origLineStart = oi;
                        }

                        if (modLineStart < 0)
                        {
                            modLineStart = mi;
                        }

                        lines.Add((' ', orig[oi]));
                        origCount++;
                        modCount++;
                        break;

                    case DiffOp.Remove:
                        if (origLineStart < 0)
                        {
                            origLineStart = oi;
                        }

                        lines.Add(('-', orig[oi]));
                        origCount++;
                        break;

                    case DiffOp.Add:
                        if (modLineStart < 0)
                        {
                            modLineStart = mi;
                        }

                        lines.Add(('+', mod[mi]));
                        modCount++;
                        break;
                }
            }

            hunks.Add(new DiffHunk(
                Math.Max(0, origLineStart),
                origCount,
                Math.Max(0, modLineStart),
                modCount,
                lines));
        }

        return hunks;
    }

    internal enum DiffOp
    {
        Equal,
        Add,
        Remove,
    }

    internal sealed record DiffHunk(
        int OrigStart,
        int OrigCount,
        int ModStart,
        int ModCount,
        List<(char Prefix, string Line)> Lines);

    internal static string StripTrailingCarriageReturn(string line) =>
        line.EndsWith('\r') ? line.Substring(0, line.Length - 1) : line;

    private static FileStat Stat(string path)
    {
        var info = new FileInfo(path);
        return new FileStat(info.LastWriteTimeUtc, info.Length);
    }

    private static void WriteAtomic(string targetPath, string content)
    {
        // WHY: targetPath validated as existing file path — GetDirectoryName returns null only for root paths
        var directory = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(
            directory,
            "." + Path.GetFileName(targetPath) + ".blazedex-" + Guid.NewGuid().ToString("N") + ".tmp");

        File.WriteAllText(tempPath, content);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private enum TargetKind
    {
        None,
        CodeBehind,
        RazorCodeBlock,
    }

    private readonly record struct FileStat(DateTime LastWriteTimeUtc, long Length);
}

/// <summary>
/// Structured response shape for <c>add_parameter</c>.
/// </summary>
/// <param name="Success"><see langword="true"/> when the tool produced a valid dry-run diff or successfully applied it.</param>
/// <param name="Diff">Unified diff of the proposed edit, or <see langword="null"/> on failure.</param>
/// <param name="TargetFile">Absolute path to the file that was (or would be) edited, or <see langword="null"/> on failure.</param>
/// <param name="Warnings">Non-fatal warnings surfaced during placement or type checking.</param>
/// <param name="Applied"><see langword="true"/> when the edit was actually written to disk.</param>
/// <param name="Error">Reason for failure when <see cref="Success"/> is <see langword="false"/>.</param>
public sealed record AddParameterResponse(
    bool Success,
    string? Diff,
    string? TargetFile,
    IReadOnlyList<string> Warnings,
    bool Applied,
    string? Error);
