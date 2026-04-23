using System.Collections.Immutable;

namespace BlazeDex.Mcp.Indexing;

// Phase 2 POCO stubs — spec §New POCOs, Batch 01 task 01.3.
// Fields will be populated by subsequent batches as each tracker lands.
// Each record is declared `sealed record` with an empty primary constructor
// purely as a forward-reference placeholder; zero behaviour, zero state.

/// <summary>
/// One <c>RenderFragment</c> slot declared on a Blazor component (A1 walker).
/// Emitted from the <see cref="Microsoft.CodeAnalysis.IPropertySymbol"/> branch
/// in <c>CollectComponentApis</c> whenever a <c>[Parameter]</c> property's type
/// is <c>RenderFragment</c> or <c>RenderFragment&lt;T&gt;</c> — these properties
/// are routed here instead of landing in the plain parameter bucket.
/// </summary>
/// <param name="SlotName">Name of the slot property as written on the component (e.g. <c>ChildContent</c>, <c>Header</c>).</param>
/// <param name="ComponentFullName">Fully qualified type name of the declaring component.</param>
/// <param name="IsNonGeneric"><see langword="true"/> when the slot type is the bare <c>RenderFragment</c> (no type argument); <see langword="false"/> for <c>RenderFragment&lt;T&gt;</c>.</param>
/// <param name="ContextTypeName">
/// Fully qualified context type for the generic <c>RenderFragment&lt;T&gt;</c>
/// form; <see langword="null"/> when <see cref="IsNonGeneric"/> is <see langword="true"/>.
/// </param>
/// <param name="DeclarationFile">Absolute path to the declaring <c>.razor</c> source file, or <see langword="null"/> when the mapping could not be recovered.</param>
/// <param name="Resolved"><see langword="true"/> when the walker resolved the slot semantically; <see langword="false"/> for yellow-state rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record ComponentFragmentRow(
    string SlotName,
    string ComponentFullName,
    bool IsNonGeneric,
    string? ContextTypeName,
    string? DeclarationFile,
    bool Resolved,
    string? Reason);

/// <summary>
/// One <c>RenderFragment</c> usage site (A2 walker). Emitted when a parent
/// component supplies child content for a declared slot via the Razor
/// generator's <c>AddAttribute</c> / <c>AddComponentParameter</c> emission
/// forms. The discriminator is a third-argument <c>CastExpressionSyntax</c>
/// whose target type text contains <c>"RenderFragment"</c>.
/// </summary>
/// <param name="ParentComponentFullName">Fully qualified type name of the parent component supplying the fragment.</param>
/// <param name="SlotName">Name of the slot the fragment is supplied for (string literal arg2).</param>
/// <param name="IsNonGeneric"><see langword="true"/> when the cast target is the bare <c>RenderFragment</c>; <see langword="false"/> for <c>RenderFragment&lt;T&gt;</c>.</param>
/// <param name="ContextTypeName">Fully qualified <c>T</c> for <c>RenderFragment&lt;T&gt;</c>; <see langword="null"/> for the non-generic form.</param>
/// <param name="ContextParameterName">
/// Name of the outer lambda parameter (e.g. <c>context</c>) for the generic
/// form's <c>(context) =&gt; (__builder2) =&gt; {...}</c> shape; empty string
/// for the non-generic form.
/// </param>
/// <param name="UsageFile">Absolute path to the <c>.razor</c> source file that contains the usage.</param>
/// <param name="UsageLine">1-based line number of the usage inside <see cref="UsageFile"/>.</param>
/// <param name="UsageColumn">1-based column number of the usage inside <see cref="UsageFile"/>.</param>
/// <param name="Resolved"><see langword="true"/> when semantic resolution yielded both the slot name and location; <see langword="false"/> for yellow-state rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record RenderFragmentUsageRow(
    string ParentComponentFullName,
    string SlotName,
    bool IsNonGeneric,
    string? ContextTypeName,
    string ContextParameterName,
    string UsageFile,
    int UsageLine,
    int UsageColumn,
    bool Resolved,
    string? Reason);

/// <summary>
/// One <c>&lt;CascadingValue&gt;</c> provider site (A4 walker). Emitted whenever
/// the Razor generator opens a <c>CascadingValue&lt;TValue&gt;</c> component —
/// either via the direct <c>__builder.OpenComponent&lt;CascadingValue&lt;TValue&gt;&gt;(seq)</c>
/// form or the <c>TypeInference.CreateCascadingValue_N(...)</c> helper form.
/// Sibling <c>AddComponentParameter</c> calls on the same component builder
/// contribute the <c>Value</c>, <c>IsFixed</c>, and <c>Name</c> arguments.
/// </summary>
/// <param name="ProviderComponentFullName">Fully qualified type name of the component whose render tree emits the <c>CascadingValue</c> block.</param>
/// <param name="ProviderFile">Absolute path to the <c>.razor</c> source file that contains the provider site.</param>
/// <param name="ProviderLine">1-based line number of the provider site inside <see cref="ProviderFile"/>.</param>
/// <param name="ValueTypeFullName">Fully qualified name of <c>TValue</c> — <see langword="null"/> when semantic resolution could not recover it.</param>
/// <param name="CascadeName">String literal supplied to the <c>Name</c> attribute (the named-cascade key); <see langword="null"/> for unnamed cascades.</param>
/// <param name="IsFixed"><see langword="true"/> when the provider set <c>IsFixed</c> to <c>true</c>; <see langword="false"/> by default.</param>
/// <param name="Resolved"><see langword="true"/> when the walker resolved the provider site semantically; <see langword="false"/> for yellow-state rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record CascadingValueProviderRow(
    string ProviderComponentFullName,
    string ProviderFile,
    int ProviderLine,
    string? ValueTypeFullName,
    string? CascadeName,
    bool IsFixed,
    bool Resolved,
    string? Reason);

/// <summary>
/// One <c>[CascadingParameter]</c> consumer declaration — a property on a
/// component that receives a cascaded value. Emitted from the B1 branch of
/// <c>CollectPropertyMember</c> in parallel with the existing nested
/// <see cref="ComponentApiRow.ComponentCascadingParameterRow"/> bucket so
/// <c>get_cascading_chain</c> can query consumers without unpacking each
/// component API row.
/// </summary>
/// <param name="ConsumerComponentFullName">Fully qualified type name of the component that declares the property.</param>
/// <param name="PropertyName">Name of the consumer property.</param>
/// <param name="PropertyTypeFullName">Fully qualified name of the property type.</param>
/// <param name="CascadeName">Value of <c>[CascadingParameter(Name = "…")]</c> when present; <see langword="null"/> for unnamed cascades.</param>
/// <param name="IsNullable"><see langword="true"/> when the declared type is a nullable reference (or nullable value) type.</param>
public sealed record CascadingValueConsumerRow(
    string ConsumerComponentFullName,
    string PropertyName,
    string PropertyTypeFullName,
    string? CascadeName,
    bool IsNullable);

/// <summary>
/// One computed provider-to-consumer hop in a cascading value chain — the
/// row shape returned by <c>get_cascading_chain</c> after classifying a
/// consumer property against the in-solution provider set and the curated
/// framework cascade registry.
/// </summary>
/// <param name="ConsumerFullName">Fully qualified name of the consumer component.</param>
/// <param name="PropertyName">Name of the consumer property receiving the cascade.</param>
/// <param name="ValueTypeFullName">Fully qualified name of the cascaded value type.</param>
/// <param name="CascadeName">Named cascade key when the consumer specified one; <see langword="null"/> otherwise.</param>
/// <param name="Confidence">Classification label: <c>"direct"</c>, <c>"transitive"</c>, <c>"framework"</c>, or <c>"unknown"</c>.</param>
/// <param name="TransitiveHopCount">Hop count for <c>transitive</c> classifications; <c>1</c> for <c>direct</c>; <c>0</c> otherwise.</param>
/// <param name="AncestorFullName">Fully qualified name of the provider ancestor when resolvable in-solution; <see langword="null"/> for framework / unknown rows.</param>
/// <param name="AncestorFile">Absolute path of the <c>.razor</c> file that contains the provider site; <see langword="null"/> when no in-solution provider was matched.</param>
/// <param name="AncestorLine">1-based line number of the provider site; <c>0</c> when unknown.</param>
/// <param name="IsFixed">Mirrors the matched provider's <c>IsFixed</c> flag; <see langword="false"/> when unknown.</param>
/// <param name="IsFixedMismatchWarning"><see langword="true"/> when the consumer property type is <c>INotifyPropertyChanged</c> but the provider is <c>IsFixed=true</c>.</param>
/// <param name="Resolved"><see langword="true"/> when the walker classified the cascade; <see langword="false"/> for yellow rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/>, or when a named collision is flagged — explains the degradation or diagnostic.</param>
public sealed record CascadingChainRow(
    string ConsumerFullName,
    string PropertyName,
    string ValueTypeFullName,
    string? CascadeName,
    string Confidence,
    int TransitiveHopCount,
    string? AncestorFullName,
    string? AncestorFile,
    int AncestorLine,
    bool IsFixed,
    bool IsFixedMismatchWarning,
    bool Resolved,
    string? Reason);

/// <summary>
/// One parent-to-child component attribute binding — a single
/// <c>Name="value"</c> site resolved (or not) against the parent's
/// emitted <c>AddComponentParameter</c> / <c>AddAttribute</c> sibling
/// call inside the child's <c>OpenComponent</c> block. Emitted by the
/// attribute-binding walker (tasks C3, C4, C8). Captures both the plain
/// parameter form and the <c>@bind</c> expansion triples that Blazor
/// emits as <c>{Value, ValueChanged, ValueExpression}</c> or the
/// <c>{X}GetAccessor / {X}SetAccessor / {X}EventAccessor</c> suffix form.
/// </summary>
/// <param name="ParentComponentFullName">Fully qualified type name of the parent component whose render tree emits the binding.</param>
/// <param name="ChildComponentFullName">Fully qualified type name of the child component receiving the parameter.</param>
/// <param name="ParameterName">Name of the parameter on the child (extracted from <c>nameof(T.Prop)</c> or the string-literal form).</param>
/// <param name="BindingKind">
/// Classification of the binding: <c>"parameter"</c> for a plain one-way
/// parameter, <c>"event-callback"</c> when the target is an
/// <c>EventCallback</c> / <c>EventCallback&lt;T&gt;</c>, or one of
/// <c>"bind-value"</c>, <c>"bind-event"</c>, <c>"bind-get"</c>,
/// <c>"bind-set"</c> after post-processing retag from a detected
/// <c>@bind</c> trio / <c>{X}GetAccessor</c> accessor suffix.
/// </param>
/// <param name="ValueExpression">Raw text of the arg3 expression as written in the generated tree — never null.</param>
/// <param name="ValueSymbolFullName">
/// Fully qualified symbol name of <see cref="ValueExpression"/> when
/// <see cref="Microsoft.CodeAnalysis.SemanticModel.GetSymbolInfo"/> resolved
/// it; <see langword="null"/> when the expression is unresolvable (literal,
/// complex expression, parse error).
/// </param>
/// <param name="UsageFile">Absolute path to the <c>.razor</c> source file that contains the usage site.</param>
/// <param name="UsageLine">1-based line number of the usage inside <see cref="UsageFile"/>; <c>0</c> when no source mapping was recoverable.</param>
/// <param name="UsageColumn">1-based column number of the usage inside <see cref="UsageFile"/>; <c>0</c> when no source mapping was recoverable.</param>
/// <param name="Resolved"><see langword="true"/> when the walker resolved the child component + parameter name semantically; <see langword="false"/> for yellow-state rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record ComponentAttributeBindingRow(
    string ParentComponentFullName,
    string ChildComponentFullName,
    string ParameterName,
    string BindingKind,
    string ValueExpression,
    string? ValueSymbolFullName,
    string UsageFile,
    int UsageLine,
    int UsageColumn,
    bool Resolved,
    string? Reason);

/// <summary>
/// One Blazor render-mode site (C9 walker). Captured from two sources:
/// <list type="number">
///   <item><description>
///     <b>Class-level:</b> a <c>[RenderModeInteractiveServer]</c> /
///     <c>[RenderModeInteractiveWebAssembly]</c> /
///     <c>[RenderModeInteractiveAuto]</c> attribute applied to a component
///     type, collected from <see cref="Microsoft.CodeAnalysis.INamedTypeSymbol.GetAttributes"/>.
///     Emitted with <see cref="UsageFile"/>=<see langword="null"/>,
///     <see cref="UsageLine"/>/<see cref="UsageColumn"/>=<c>0</c> — the
///     attribute has no <c>.razor.g.cs</c> callsite location.
///   </description></item>
///   <item><description>
///     <b>Per-usage override:</b> a
///     <c>&lt;Foo @rendermode="InteractiveServer"&gt;</c> markup expression,
///     compiled by the Razor generator into a sibling
///     <c>RenderTreeBuilder.AddComponentRenderMode(modeExpr)</c> call inside
///     the enclosing <c>OpenComponent&lt;Foo&gt;</c> block. Emitted with the
///     parent component's render-tree emission file + line mapped via
///     <see cref="Microsoft.CodeAnalysis.Location.GetMappedLineSpan"/>.
///     The <see cref="ComponentFullName"/> is the target of the enclosing
///     <c>OpenComponent&lt;T&gt;</c> call — NOT the emitting parent.
///   </description></item>
/// </list>
/// </summary>
/// <param name="ComponentFullName">Fully qualified type name of the component whose render mode is being declared or overridden.</param>
/// <param name="DeclaredMode">
/// Render-mode vocabulary: <c>"InteractiveServer"</c> |
/// <c>"InteractiveWebAssembly"</c> | <c>"InteractiveAuto"</c> |
/// <see langword="null"/> (SSR/inherit, or an unrecognized expression that
/// the walker could not classify — <see cref="Resolved"/> flags which).
/// </param>
/// <param name="UsageFile">
/// Absolute path to the <c>.razor</c> source file that contains the
/// per-usage <c>@rendermode</c> override; <see langword="null"/> for
/// class-level declarations (which have no callsite location).
/// </param>
/// <param name="UsageLine">1-based line number of the usage inside <see cref="UsageFile"/>; <c>0</c> for class-level rows or unmapped per-usage rows.</param>
/// <param name="UsageColumn">1-based column number of the usage inside <see cref="UsageFile"/>; <c>0</c> for class-level rows or unmapped per-usage rows.</param>
/// <param name="Resolved"><see langword="true"/> when the walker resolved the mode to a known vocabulary member; <see langword="false"/> for yellow-state rows (unrecognized expression, unmapped generator span, etc.).</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record RenderModeRow(
    string ComponentFullName,
    string? DeclaredMode,
    string? UsageFile,
    int UsageLine,
    int UsageColumn,
    bool Resolved,
    string? Reason);

/// <summary>
/// One <c>&lt;NavLink&gt;</c> usage site (C10 walker). Emitted when the
/// Razor generator opens a <c>NavLink</c> component via
/// <c>__builder.OpenComponent&lt;NavLink&gt;(seq)</c> and a sibling
/// <c>AddAttribute(seq, "href", ...)</c> / <c>AddComponentParameter(seq, "Href", ...)</c>
/// supplies the href value. String-literal hrefs land resolved with the
/// literal text; interpolated / concatenated hrefs land yellow with
/// <see cref="Reason"/>=<c>"interpolated href"</c> so the dead-route query
/// can classify the coverage gap.
/// </summary>
/// <param name="Href">Value of the <c>href</c> argument — string literal when <see cref="Resolved"/> is <see langword="true"/>; empty string otherwise.</param>
/// <param name="ContainingComponentFullName">Fully qualified type name of the component whose render tree hosts the <c>NavLink</c> usage.</param>
/// <param name="UsageFile">Absolute path to the <c>.razor</c> source file mapped from the generator's <c>#line</c> directive.</param>
/// <param name="UsageLine">1-based line number of the usage inside <see cref="UsageFile"/>; <c>0</c> when no source mapping was recoverable.</param>
/// <param name="Resolved"><see langword="true"/> when the href was a single string literal; <see langword="false"/> for interpolated / non-literal / unresolved rows.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
/// <param name="RawExpression">When <see cref="Resolved"/> is <see langword="false"/>, the <c>.ToString()</c> text of the interpolated/computed href expression; <see langword="null"/> for resolved rows or when the expression was not recoverable.</param>
public sealed record NavLinkUsageRow(
    string Href,
    string ContainingComponentFullName,
    string UsageFile,
    int UsageLine,
    bool Resolved,
    string? Reason,
    string? RawExpression);

/// <summary>
/// One imperative <c>NavigationManager.NavigateTo(...)</c> call site
/// (C10 walker). Emitted for every <see cref="Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax"/>
/// inside a non-generated C# syntax tree whose receiver type semantically
/// resolves to <c>Microsoft.AspNetCore.Components.NavigationManager</c>.
/// String-literal first arguments land resolved; interpolation / concatenation /
/// computed values land yellow so dead-route classification can treat them
/// as a coverage gap.
/// </summary>
/// <param name="TargetPath">Value of the first argument when it is a string literal; empty string otherwise.</param>
/// <param name="ContainingSymbolFullName">Fully qualified name of the enclosing method or type member that issued the call.</param>
/// <param name="UsageFile">Absolute path to the C# source file containing the invocation.</param>
/// <param name="UsageLine">1-based line number of the invocation inside <see cref="UsageFile"/>.</param>
/// <param name="Resolved"><see langword="true"/> when the first argument is a single string literal; <see langword="false"/> for non-literal expressions.</param>
/// <param name="Reason">Populated when <see cref="Resolved"/> is <see langword="false"/> — explains the degradation.</param>
public sealed record NavigateToCallRow(
    string TargetPath,
    string ContainingSymbolFullName,
    string UsageFile,
    int UsageLine,
    bool Resolved,
    string? Reason);

/// <summary>
/// One raw HTML <c>&lt;a href="..."&gt;</c> anchor usage site (C10 walker).
/// Emitted when the Razor generator produces <c>OpenElement(seq, "a")</c>
/// paired with a sibling <c>AddAttribute(seq, "href", literal)</c> call
/// inside the enclosing element block. Only hrefs starting with <c>/</c>
/// (in-app relative paths) are retained — external URLs and in-page
/// fragment links are filtered out at walker time.
/// </summary>
/// <param name="Href">String literal value of the <c>href</c> attribute.</param>
/// <param name="ContainingComponentFullName">Fully qualified type name of the component whose render tree emits the anchor.</param>
/// <param name="UsageFile">Absolute path to the <c>.razor</c> source file mapped from the generator's <c>#line</c> directive.</param>
/// <param name="UsageLine">1-based line number of the anchor inside <see cref="UsageFile"/>; <c>0</c> when no source mapping was recoverable.</param>
public sealed record AnchorHrefRow(
    string Href,
    string ContainingComponentFullName,
    string UsageFile,
    int UsageLine);

/// <summary>
/// XML doc-comment payload attached to a component or component member,
/// captured for the extended <c>get_component_api</c> response (B8 walker).
/// </summary>
/// <param name="Summary">Text content of the <c>&lt;summary&gt;</c> element, or <see langword="null"/> when absent.</param>
/// <param name="Returns">Text content of the <c>&lt;returns&gt;</c> element, or <see langword="null"/> when absent.</param>
/// <param name="Remarks">Text content of the <c>&lt;remarks&gt;</c> element, or <see langword="null"/> when absent.</param>
/// <param name="Params">All <c>&lt;param name="..."&gt;</c> entries — each tuple holds the parameter name and its description text.</param>
public sealed record DocCommentRow(
    string? Summary,
    string? Returns,
    string? Remarks,
    ImmutableArray<DocCommentParamRow> Params);

/// <summary>
/// One <c>&lt;param name="..."&gt;...&lt;/param&gt;</c> entry inside a
/// <see cref="DocCommentRow"/>. A dedicated record (rather than a value
/// tuple) keeps the JSON shape stable for Tier 2 round-trip.
/// </summary>
/// <param name="Name">Value of the <c>name</c> attribute on the <c>&lt;param&gt;</c> element.</param>
/// <param name="Text">Inner text of the <c>&lt;param&gt;</c> element.</param>
public sealed record DocCommentParamRow(string Name, string Text);

/// <summary>
/// Class-level attribute applied to a component type (e.g.
/// <c>[Authorize]</c>, <c>[StreamRendering]</c>) — collected by the B9 walker.
/// </summary>
/// <param name="AttributeName">Short name of the attribute class (without the <c>Attribute</c> suffix where present).</param>
/// <param name="ArgumentsJson">
/// JSON-serialised projection of <c>AttributeData.ConstructorArguments</c>'s
/// <c>TypedConstant.Value</c> entries; <see langword="null"/> when there are no
/// constructor arguments or serialisation failed.
/// </param>
public sealed record ClassAttributeRow(
    string AttributeName,
    string? ArgumentsJson);

/// <summary>
/// Generic constraint clause on a component type parameter — collected by
/// the B10 walker from <see cref="Microsoft.CodeAnalysis.INamedTypeSymbol.TypeParameters"/>.
/// </summary>
/// <param name="TypeParameterName">Name of the type parameter (e.g. <c>TItem</c>).</param>
/// <param name="ConstraintNames">Fully qualified names of any type constraints declared on the parameter.</param>
/// <param name="HasNew"><see langword="true"/> when the parameter has a <c>new()</c> constructor constraint.</param>
/// <param name="HasClass"><see langword="true"/> when the parameter has a reference-type (<c>class</c>) constraint.</param>
/// <param name="HasStruct"><see langword="true"/> when the parameter has a value-type (<c>struct</c>) constraint.</param>
public sealed record GenericConstraintRow(
    string TypeParameterName,
    ImmutableArray<string> ConstraintNames,
    bool HasNew,
    bool HasClass,
    bool HasStruct);
