namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// One Blazor component usage site: an <c>OpenComponent&lt;T&gt;</c> invocation
/// resolved back to the <c>.razor</c> source that declared it.
/// </summary>
/// <param name="ComponentName">Short name of the used component (e.g. <c>WidgetExample</c>).</param>
/// <param name="ComponentFullName">Fully qualified type name of the component, or <c>null</c> when semantic resolution fails.</param>
/// <param name="File">Absolute path to the <c>.razor</c> (or code-behind) source file that contains the usage.</param>
/// <param name="Line">1-based line number of the usage inside <see cref="File"/>.</param>
/// <param name="Column">1-based column number of the usage inside <see cref="File"/>.</param>
/// <param name="Resolved">
/// <see langword="true"/> when semantic resolution yielded a component type;
/// <see langword="false"/> when the row is a best-effort syntactic recovery (yellow-state).
/// </param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record ComponentUsageRow(
    string ComponentName,
    string? ComponentFullName,
    string File,
    int Line,
    int Column,
    bool Resolved,
    string? Reason);
