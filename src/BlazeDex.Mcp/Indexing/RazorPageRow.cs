namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// One routable Blazor page — a <c>.razor</c> component declared with a
/// <c>@page</c> directive that contributes a route template.
/// </summary>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="ComponentName">Short name of the page component type.</param>
/// <param name="ComponentFullName">Fully qualified type name of the page component, or <c>null</c> when semantic resolution fails.</param>
/// <param name="RouteTemplate">The literal route template as written in the <c>@page</c> directive (e.g. <c>/permissions/{id:guid}</c>).</param>
/// <param name="DeclLine">1-based line number of the <c>@page</c> directive inside <see cref="File"/>; <c>0</c> when the position was not recovered from the generated source mapping.</param>
/// <param name="Resolved">
/// <see langword="true"/> when semantic resolution yielded a component type;
/// <see langword="false"/> when the row is a best-effort syntactic recovery (yellow-state).
/// </param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record RazorPageRow(
    string File,
    string ComponentName,
    string? ComponentFullName,
    string RouteTemplate,
    int DeclLine,
    bool Resolved,
    string? Reason);
