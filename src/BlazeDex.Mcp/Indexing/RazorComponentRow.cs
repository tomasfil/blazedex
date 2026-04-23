namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// One Blazor component declared in the project — a <c>.razor</c> file whose
/// compilation produces a <c>ComponentBase</c>-derived type.
/// </summary>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="ComponentName">Short name of the component type (e.g. <c>WidgetExample</c>).</param>
/// <param name="ComponentFullName">Fully qualified type name of the component, or <c>null</c> when semantic resolution fails.</param>
/// <param name="IsPage"><see langword="true"/> when the component carries a <c>@page</c> route directive.</param>
/// <param name="Resolved">
/// <see langword="true"/> when semantic resolution yielded a component type;
/// <see langword="false"/> when the row is a best-effort syntactic recovery (yellow-state).
/// </param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
/// <param name="CodeBehindFile">
/// Absolute path to the sibling <c>.razor.cs</c> code-behind partial when it exists on disk;
/// <see langword="null"/> when the component has no separate code-behind file. Detected via a
/// direct <see cref="System.IO.File.Exists(string)"/> probe on the <c>Foo.razor</c> +
/// <c>.cs</c> sibling — never by walking the filesystem.
/// </param>
/// <param name="StylesheetFile">
/// Absolute path to the sibling <c>.razor.css</c> scoped stylesheet when it exists on disk;
/// <see langword="null"/> when the component has no scoped stylesheet. Detected via a direct
/// <see cref="System.IO.File.Exists(string)"/> probe on the <c>Foo.razor</c> + <c>.css</c>
/// sibling.
/// </param>
/// <param name="Accessibility">
/// Lowercase accessibility of the component type — <c>"public"</c>, <c>"internal"</c>,
/// <c>"private"</c>, <c>"protected"</c>, <c>"protectedandinternal"</c>, or
/// <c>"protectedorinternal"</c> — derived from
/// <see cref="Microsoft.CodeAnalysis.INamedTypeSymbol.DeclaredAccessibility"/>. Yellow
/// orphan rows default to <c>"internal"</c> (the Razor generator's default emitted
/// accessibility when no <c>@attribute</c> override is present) because no type symbol
/// was produced to inspect. Consumed by <c>find_unused_components</c>
/// (<c>includePublic=false</c>) to exclude public API surface that external callers
/// may be using.
/// </param>
public sealed record RazorComponentRow(
    string File,
    string ComponentName,
    string? ComponentFullName,
    bool IsPage,
    bool Resolved,
    string? Reason,
    string? CodeBehindFile,
    string? StylesheetFile,
    string Accessibility);
