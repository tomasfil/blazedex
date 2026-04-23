namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// One event-handler binding inside a <c>.razor</c> file — a
/// <c>@onclick="Handler"</c> / <c>@bind-Value</c> / callback site resolved
/// back to the method that implements it.
/// </summary>
/// <param name="File">Absolute path to the <c>.razor</c> source that contains the binding.</param>
/// <param name="Line">1-based line number of the binding inside <see cref="File"/>.</param>
/// <param name="Column">1-based column number of the binding inside <see cref="File"/>.</param>
/// <param name="HandlerName">Short name of the handler method (e.g. <c>HandleValueChanged</c>).</param>
/// <param name="HandlerFullName">Fully qualified name of the handler method, or <c>null</c> when semantic resolution fails.</param>
/// <param name="ContainingComponentName">Short name of the component that owns the binding site.</param>
/// <param name="Resolved">
/// <see langword="true"/> when semantic resolution yielded a handler method;
/// <see langword="false"/> when the row is a best-effort syntactic recovery (yellow-state).
/// </param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record HandlerBindingRow(
    string File,
    int Line,
    int Column,
    string HandlerName,
    string? HandlerFullName,
    string ContainingComponentName,
    bool Resolved,
    string? Reason);
