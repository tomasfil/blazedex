using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Curated registry of well-known framework cascade providers. Used by
/// <c>get_cascading_chain</c> to classify a consumer property whose value
/// type matches a framework-authored source (<c>EditForm</c>,
/// <c>CascadingAuthenticationState</c>, etc.) as <c>framework</c> when no
/// in-solution provider is found. The curated list is the fast path; the
/// six-item assembly whitelist provides a lazy fallback for uncurated
/// framework types.
/// </summary>
public static class FrameworkCascadeRegistry
{
    /// <summary>
    /// One curated entry in the registry. Each entry pins a
    /// <see cref="ProviderFqn"/> → <see cref="ValueTypeFqn"/> mapping along
    /// with the <c>IsFixed</c> and named-cascade flags, plus a source
    /// citation pointing at the dotnet/aspnetcore implementation file for
    /// traceability.
    /// </summary>
    /// <param name="ProviderFqn">Fully qualified type name of the framework cascade provider component.</param>
    /// <param name="ValueTypeFqn">Fully qualified type name of the cascaded value.</param>
    /// <param name="IsNamed"><see langword="true"/> when the provider supplies a <c>Name</c>-keyed cascade.</param>
    /// <param name="IsFixed"><see langword="true"/> when the provider sets <c>IsFixed</c>.</param>
    /// <param name="SourceCitation">Pinned citation pointing at the dotnet/aspnetcore source file.</param>
    public sealed record FrameworkCascadeEntry(
        string ProviderFqn,
        string ValueTypeFqn,
        bool IsNamed,
        bool IsFixed,
        string SourceCitation);

    /// <summary>
    /// The 5 spec-mandated entries. Order is not significant — lookup keys on
    /// <see cref="FrameworkCascadeEntry.ValueTypeFqn"/>.
    /// </summary>
    /// <remarks>
    /// Citations are pinned to specific source files in the
    /// <c>dotnet/aspnetcore</c> repository so a reviewer can trace each entry
    /// back to its originating component implementation without running a
    /// search. Paths are repo-relative.
    /// </remarks>
    public static readonly IReadOnlyList<FrameworkCascadeEntry> KnownEntries = ImmutableArray.Create(
        // WHY: EditForm wraps its body in a CascadingValue<EditContext> — consumers
        // declaring [CascadingParameter] EditContext receive the enclosing form's
        // context. src/Components/Forms/src/EditForm.cs
        new FrameworkCascadeEntry(
            ProviderFqn: "global::Microsoft.AspNetCore.Components.Forms.EditForm",
            ValueTypeFqn: "global::Microsoft.AspNetCore.Components.Forms.EditContext",
            IsNamed: false,
            IsFixed: false,
            SourceCitation: "dotnet/aspnetcore src/Components/Forms/src/EditForm.cs"),

        // WHY: CascadingAuthenticationState cascades a Task<AuthenticationState>
        // down the tree so AuthorizeView / AuthorizeRouteView can await the
        // current auth state. src/Components/Authorization/src/CascadingAuthenticationState.cs
        new FrameworkCascadeEntry(
            ProviderFqn: "global::Microsoft.AspNetCore.Components.Authorization.CascadingAuthenticationState",
            ValueTypeFqn: "global::System.Threading.Tasks.Task<global::Microsoft.AspNetCore.Components.Authorization.AuthenticationState>",
            IsNamed: false,
            IsFixed: false,
            SourceCitation: "dotnet/aspnetcore src/Components/Authorization/src/CascadingAuthenticationState.cs"),

        // WHY: AuthorizeRouteView cascades RouteData so downstream components
        // can introspect the matched route. src/Components/Authorization/src/AuthorizeRouteView.cs
        new FrameworkCascadeEntry(
            ProviderFqn: "global::Microsoft.AspNetCore.Components.Authorization.AuthorizeRouteView",
            ValueTypeFqn: "global::Microsoft.AspNetCore.Components.RouteData",
            IsNamed: false,
            IsFixed: false,
            SourceCitation: "dotnet/aspnetcore src/Components/Authorization/src/AuthorizeRouteView.cs"),

        // WHY: Router cascades RouteData as part of the Found template so
        // LayoutView / AuthorizeRouteView receive the matched route.
        // src/Components/Components/src/Routing/Router.cs
        new FrameworkCascadeEntry(
            ProviderFqn: "global::Microsoft.AspNetCore.Components.Routing.Router",
            ValueTypeFqn: "global::Microsoft.AspNetCore.Components.RouteData",
            IsNamed: false,
            IsFixed: false,
            SourceCitation: "dotnet/aspnetcore src/Components/Components/src/Routing/Router.cs"),

        // WHY: CascadingModelBinder cascades a ModelBindingContext for
        // Blazor SSR form-binding scenarios. src/Components/Web/src/Forms/CascadingModelBinder.cs
        new FrameworkCascadeEntry(
            ProviderFqn: "global::Microsoft.AspNetCore.Components.Forms.CascadingModelBinder",
            ValueTypeFqn: "global::Microsoft.AspNetCore.Components.Forms.ModelBindingContext",
            IsNamed: false,
            IsFixed: false,
            SourceCitation: "dotnet/aspnetcore src/Components/Web/src/Forms/CascadingModelBinder.cs"));

    /// <summary>
    /// Assembly identity whitelist covering uncurated framework cascade
    /// sources as a lazy fallback. When a cascade's value type is not in the
    /// curated <see cref="KnownEntries"/> list, classification falls back to
    /// a prefix-match on the value type FQN against these assembly roots.
    /// </summary>
    private static readonly ImmutableHashSet<string> FrameworkAssemblies = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Microsoft.AspNetCore.Components",
        "Microsoft.AspNetCore.Components.Authorization",
        "Microsoft.AspNetCore.Components.Forms",
        "Microsoft.AspNetCore.Components.Web",
        "Microsoft.AspNetCore.Components.WebAssembly",
        "Microsoft.AspNetCore.Components.Routing");

    /// <summary>
    /// Tries to resolve a curated registry entry by exact
    /// <paramref name="valueTypeFqn"/> match. The match is exact
    /// (<see cref="StringComparer.Ordinal"/>) — generic form unification
    /// (stripping arity suffixes) is the caller's responsibility.
    /// </summary>
    /// <param name="valueTypeFqn">Fully qualified value type name to look up.</param>
    /// <param name="entry">The matched entry, or <see langword="null"/> on miss.</param>
    /// <returns><see langword="true"/> when an exact match was found.</returns>
    public static bool TryGetProvider(
        string valueTypeFqn,
        [NotNullWhen(true)] out FrameworkCascadeEntry? entry)
    {
        entry = null;
        if (string.IsNullOrEmpty(valueTypeFqn))
        {
            return false;
        }

        foreach (var candidate in KnownEntries)
        {
            if (string.Equals(candidate.ValueTypeFqn, valueTypeFqn, StringComparison.Ordinal))
            {
                entry = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="assemblyName"/>
    /// matches one of the whitelisted Blazor framework assemblies. Used by
    /// the fallback classifier when a cascade value type is not in the
    /// curated registry but its containing assembly is clearly framework.
    /// </summary>
    public static bool IsFrameworkAssembly(string assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        return FrameworkAssemblies.Contains(assemblyName);
    }
}
