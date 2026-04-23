using System.Collections.Immutable;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Curated registry of framework wrapper components whose
/// <c>RenderFragment</c> slot names are known statically. The
/// <c>get_component_tree</c> tool consults this registry so it can walk
/// <b>into</b> framework wrappers (e.g. <c>AuthorizeView</c>,
/// <c>CascadingValue&lt;T&gt;</c>) instead of bottoming out on them.
/// </summary>
/// <remarks>
/// <para>
/// Each entry below cites its upstream source so the slot names can be
/// re-verified after an <c>Microsoft.AspNetCore.Components</c> version bump.
/// Links are pinned to a specific release tag rather than <c>main</c> so the
/// citation stays stable.
/// </para>
/// <para>
/// The generic <see cref="GenericCascadingValuePrefix"/> prefix is matched
/// separately in <see cref="TryGetSlots"/> because the fully qualified name
/// of <c>CascadingValue&lt;T&gt;</c> carries a type-argument suffix (e.g.
/// <c>global::Microsoft.AspNetCore.Components.CascadingValue&lt;System.String&gt;</c>)
/// which would otherwise prevent a direct dictionary lookup.
/// </para>
/// </remarks>
public static class FrameworkFragmentRegistry
{
    /// <summary>
    /// Prefix used for the generic <c>CascadingValue&lt;T&gt;</c> match in
    /// <see cref="TryGetSlots"/>. Lookups first strip any <c>&lt;…&gt;</c>
    /// suffix off the component FQN and compare against this prefix with
    /// <see cref="StringComparison.Ordinal"/>.
    /// </summary>
    public const string GenericCascadingValuePrefix =
        "global::Microsoft.AspNetCore.Components.CascadingValue";

    /// <summary>
    /// Component FQN → slot-name map. Keys are fully qualified with the
    /// <c>global::</c> prefix to match <see cref="Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> KnownSlots { get; } =
        BuildKnownSlots();

    /// <summary>
    /// Resolves the curated slot list for a framework wrapper component.
    /// Handles the generic <c>CascadingValue&lt;T&gt;</c> case via a prefix
    /// comparison on <see cref="GenericCascadingValuePrefix"/> — the caller
    /// need not strip the type argument first.
    /// </summary>
    /// <param name="componentFqn">Fully qualified component type name as produced by <see cref="Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat"/>.</param>
    /// <param name="slots">Populated with the slot names on success; set to an empty array on miss.</param>
    /// <returns><see langword="true"/> when the FQN maps to a curated entry; otherwise <see langword="false"/>.</returns>
    public static bool TryGetSlots(string componentFqn, out IReadOnlyList<string> slots)
    {
        if (string.IsNullOrEmpty(componentFqn))
        {
            slots = Array.Empty<string>();
            return false;
        }

        if (KnownSlots.TryGetValue(componentFqn, out var direct))
        {
            slots = direct;
            return true;
        }

        // WHY: CascadingValue<T> surfaces through Roslyn with a concrete type
        // argument baked into the FQN. A prefix comparison against the
        // non-generic stem recovers every instantiation in one shot.
        if (componentFqn.StartsWith(GenericCascadingValuePrefix, StringComparison.Ordinal))
        {
            var remainder = componentFqn.AsSpan(GenericCascadingValuePrefix.Length);
            if (remainder.IsEmpty || remainder[0] == '<')
            {
                if (KnownSlots.TryGetValue(GenericCascadingValuePrefix, out var generic))
                {
                    slots = generic;
                    return true;
                }
            }
        }

        slots = Array.Empty<string>();
        return false;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildKnownSlots()
    {
        var builder = ImmutableDictionary.CreateBuilder<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        // WHY: AuthorizeView declares Authorized/NotAuthorized/Authorizing/ChildContent
        // render-fragment parameters. Source:
        // https://github.com/dotnet/aspnetcore/blob/v9.0.0/src/Components/Authorization/src/AuthorizeViewCore.cs
        builder.Add(
            "global::Microsoft.AspNetCore.Components.Authorization.AuthorizeView",
            new[] { "Authorized", "NotAuthorized", "Authorizing", "ChildContent" });

        // WHY: ErrorBoundary declares ChildContent + ErrorContent (the latter
        // is RenderFragment<Exception>). Source:
        // https://github.com/dotnet/aspnetcore/blob/v9.0.0/src/Components/Web/src/Web/ErrorBoundary.cs
        builder.Add(
            "global::Microsoft.AspNetCore.Components.Web.ErrorBoundary",
            new[] { "ChildContent", "ErrorContent" });

        // WHY: CascadingValue<T> exposes a single ChildContent slot. Source:
        // https://github.com/dotnet/aspnetcore/blob/v9.0.0/src/Components/Components/src/CascadingValue.cs
        // Keyed under the non-generic stem — TryGetSlots handles the
        // prefix match for every instantiation.
        builder.Add(
            GenericCascadingValuePrefix,
            new[] { "ChildContent" });

        // WHY: Router declares Found + NotFound. Source:
        // https://github.com/dotnet/aspnetcore/blob/v9.0.0/src/Components/Components/src/Routing/Router.cs
        builder.Add(
            "global::Microsoft.AspNetCore.Components.Routing.Router",
            new[] { "Found", "NotFound" });

        return builder.ToImmutable();
    }
}
