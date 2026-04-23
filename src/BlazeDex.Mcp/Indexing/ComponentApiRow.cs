using System.Collections.Immutable;

namespace BlazeDex.Mcp.Indexing;

/// <summary>
/// The public API surface of a single Blazor component — its
/// <c>[Parameter]</c> properties, <c>EventCallback</c> events,
/// <c>[Inject]</c> dependencies, and (Phase 2) cascading parameters,
/// methods, fields, plain .NET events, class attributes, generic
/// constraints, and XML doc comment, all collected from the declaring
/// type in a single Roslyn pass.
/// </summary>
/// <param name="ComponentName">Short name of the component type (e.g. <c>WidgetExample</c>).</param>
/// <param name="ComponentFullName">Fully qualified type name of the component.</param>
/// <param name="File">Absolute path to the declaring <c>.razor</c> source file.</param>
/// <param name="Parameters">All <c>[Parameter]</c> properties exposed by the component.</param>
/// <param name="Events">All <c>EventCallback</c> / <c>EventCallback&lt;T&gt;</c> properties + plain .NET events exposed by the component (distinguished by <see cref="ComponentEventRow.IsPlainEvent"/>).</param>
/// <param name="Injects">All <c>[Inject]</c> service dependencies the component requires.</param>
/// <param name="Resolved">
/// <see langword="true"/> when semantic resolution yielded the component type;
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
/// <see langword="null"/> when the component has no scoped stylesheet.
/// </param>
/// <param name="CascadingParameters">All <c>[CascadingParameter]</c> properties exposed by the component (B1 walker).</param>
/// <param name="Methods">Public/protected non-lifecycle methods declared on the component (B6 walker).</param>
/// <param name="LifecycleOverrides">Lifecycle method overrides (e.g. <c>OnInitializedAsync</c>) declared on the component (B6 walker).</param>
/// <param name="Fields">Public/protected fields declared on the component (B6 walker).</param>
/// <param name="ClassAttributes">Type-level attributes applied to the component (B9 walker).</param>
/// <param name="GenericConstraints">Generic constraint clauses on the component's type parameters (B10 walker).</param>
/// <param name="DocComment">Parsed XML doc-comment block attached to the component type, or <see langword="null"/> when absent (B8 walker).</param>
/// <param name="Fragments">
/// All <c>RenderFragment</c> / <c>RenderFragment&lt;T&gt;</c> slots declared on the
/// component (B5/A1 walker). <c>[Parameter]</c> properties whose type is a
/// <c>RenderFragment</c> variant are routed here instead of landing in
/// <see cref="Parameters"/>.
/// </param>
public sealed record ComponentApiRow(
    string ComponentName,
    string ComponentFullName,
    string File,
    ImmutableArray<ComponentApiRow.ComponentParameterRow> Parameters,
    ImmutableArray<ComponentApiRow.ComponentEventRow> Events,
    ImmutableArray<ComponentApiRow.ComponentInjectRow> Injects,
    bool Resolved,
    string? Reason,
    string? CodeBehindFile,
    string? StylesheetFile,
    ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow> CascadingParameters,
    ImmutableArray<ComponentApiRow.ComponentMethodRow> Methods,
    ImmutableArray<ComponentApiRow.ComponentMethodRow> LifecycleOverrides,
    ImmutableArray<ComponentApiRow.ComponentFieldRow> Fields,
    ImmutableArray<ClassAttributeRow> ClassAttributes,
    ImmutableArray<GenericConstraintRow> GenericConstraints,
    DocCommentRow? DocComment,
    ImmutableArray<ComponentFragmentRow> Fragments)
{
    /// <summary>
    /// One <c>[Parameter]</c> property on a Blazor component.
    /// </summary>
    /// <param name="Name">Property name as written on the component type.</param>
    /// <param name="TypeFullName">Fully qualified type name of the property.</param>
    /// <param name="HasSetter"><see langword="true"/> when the property exposes a setter (required for parameter binding).</param>
    /// <param name="IsEventCallback"><see langword="true"/> when the property's type is <c>EventCallback</c> or <c>EventCallback&lt;T&gt;</c>.</param>
    /// <param name="IsEditorRequired"><see langword="true"/> when <c>[EditorRequired]</c> is applied alongside <c>[Parameter]</c> (B2).</param>
    /// <param name="IsSupplyFromQuery"><see langword="true"/> when <c>[SupplyParameterFromQuery]</c> is applied (B3).</param>
    /// <param name="CapturesUnmatchedValues"><see langword="true"/> when <c>[Parameter(CaptureUnmatchedValues = true)]</c> is set (B4).</param>
    public sealed record ComponentParameterRow(
        string Name,
        string TypeFullName,
        bool HasSetter,
        bool IsEventCallback,
        bool IsEditorRequired,
        bool IsSupplyFromQuery,
        bool CapturesUnmatchedValues);

    /// <summary>
    /// One event-shaped member exposed by a Blazor component — either a
    /// Razor <c>EventCallback</c> property or a plain .NET <c>event</c>
    /// declaration. The two are merged into a single bucket and
    /// distinguished via <see cref="IsPlainEvent"/>.
    /// </summary>
    /// <param name="Name">Event (or property) name as written on the component type.</param>
    /// <param name="TypeFullName">Fully qualified type name of the event callback or event handler.</param>
    /// <param name="IsPlainEvent">
    /// <see langword="true"/> when the row originates from <c>IEventSymbol</c>
    /// (a plain .NET <c>event</c> declaration, B7); <see langword="false"/>
    /// for the existing <c>EventCallback</c> property branch.
    /// </param>
    public sealed record ComponentEventRow(
        string Name,
        string TypeFullName,
        bool IsPlainEvent);

    /// <summary>
    /// One <c>[Inject]</c> service dependency on a Blazor component.
    /// </summary>
    /// <param name="ServiceFullName">Fully qualified type name of the injected service.</param>
    /// <param name="PropertyName">Property name that receives the injected instance.</param>
    public sealed record ComponentInjectRow(
        string ServiceFullName,
        string PropertyName);

    /// <summary>
    /// One <c>[CascadingParameter]</c> property on a Blazor component (B1 walker).
    /// Doubles as the consumer-side feed for the Batch 04 cascading-value chain.
    /// </summary>
    /// <param name="Name">Property name as written on the component type.</param>
    /// <param name="TypeFullName">Fully qualified type name of the property.</param>
    /// <param name="CascadeName">Value of the <c>Name</c> named argument on <c>[CascadingParameter]</c>, or <see langword="null"/> when absent.</param>
    /// <param name="IsNullable"><see langword="true"/> when the property type is annotated nullable.</param>
    public sealed record ComponentCascadingParameterRow(
        string Name,
        string TypeFullName,
        string? CascadeName,
        bool IsNullable);

    /// <summary>
    /// One method declared on a Blazor component (B6 walker). Lifecycle
    /// overrides (e.g. <c>OnInitializedAsync</c>) and ordinary
    /// public/protected methods share this shape but live in distinct
    /// buckets on <see cref="ComponentApiRow"/>.
    /// </summary>
    /// <param name="Name">Method name as written on the component type.</param>
    /// <param name="ReturnTypeFullName">Fully qualified return type name.</param>
    /// <param name="ParameterTypeFullNames">Fully qualified parameter type names in declaration order.</param>
    /// <param name="IsLifecycle"><see langword="true"/> when the method overrides a Blazor lifecycle hook.</param>
    /// <param name="DocComment">Parsed XML doc-comment block attached to the method, or <see langword="null"/> when absent.</param>
    public sealed record ComponentMethodRow(
        string Name,
        string ReturnTypeFullName,
        ImmutableArray<string> ParameterTypeFullNames,
        bool IsLifecycle,
        DocCommentRow? DocComment);

    /// <summary>
    /// One field declared on a Blazor component (B6 walker). Only
    /// public/protected fields are surfaced — private/internal state stays
    /// hidden.
    /// </summary>
    /// <param name="Name">Field name as written on the component type.</param>
    /// <param name="TypeFullName">Fully qualified type name of the field.</param>
    /// <param name="DocComment">Parsed XML doc-comment block attached to the field, or <see langword="null"/> when absent.</param>
    public sealed record ComponentFieldRow(
        string Name,
        string TypeFullName,
        DocCommentRow? DocComment);
}
