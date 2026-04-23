# Spec — Blazor/Razor-Aware MCP

> Requirements for token-efficient indexing of .NET ↔ Razor references across this Blazor WASM codebase. Build-vs-extend decision doc.

## 1. Context

- **Project:** 2 Blazor WASM clients — `MyApp.Admin.Client` (admin) + `MyApp.User.Client` (user-facing) + shared `MyApp.Components`
- **Code-behind convention:**
  - `{Component}.razor` — markup + directives
  - `{Component}.razor.cs` — partial class `{Component}Base` w/ handlers, parameters, lifecycle
  - `{Component}.razor.css` — optional scoped CSS isolation
  - `obj/.../{Component}.razor.g.cs` — Razor compiler generated; never hand-edited
- **ViewModels:** ReactiveUI VMs resolved via `IServiceProvider`; pages bind via `@bind-Value="ViewModel.X"`
- **Multi-tenant:** BrandId scoping flows through every data path
- **Verified anchors:** `MyApp.User.Client/Areas/Consents/WidgetExample.razor:96` → `OnLoginTypeChanged="HandleValueChanged"`; handler lives in `WidgetExample.razor.cs`

## 2. Current State — What We Have

| Tool | Supports | Gaps |
|---|---|---|
| **serena** (commit `ded6f9a`, Apr 9 2026 — post-PR #983 Roslyn LSP modernization) | `.cs`, `.razor.cs` symbol ops; find_referencing_symbols; rename; edit tools | `Active languages: ['csharp']` — `.razor` not registered. `find_referencing_symbols("HandleValueChanged")` returns empty despite binding at `WidgetExample.razor:96`. No markup parsing. |
| **codebase-memory-mcp v0.6.0** | Graph: Class/Method/Route nodes; CALLS/INHERITS edges; `.cs` + `.razor.cs` indexed; Cypher via `query_graph` | 0 `.razor` entries indexed. `trace_path` broken for C#. `search_code` grep broken on Windows. `get_architecture` = stub. FastEndpoints not emitted as Route nodes. |
| **Native Read/Grep/Edit/Glob** | All file types; zero setup | No semantic understanding; reference tracing = O(N) grep + manual stitching; expensive in tokens |

## 3. Gap — What's Missing

- No `.razor` markup parsing (any MCP)
- No component-usage edges — `<MyComponent />` invisible
- No event-binding edges — `OnClick="HandleX"` → code-behind unresolved
- No `@bind` target resolution
- No `@inject` service resolution from markup
- No `@page` route extraction
- No partial-class unification — `.razor` + `.razor.cs` treated as disjoint files
- No `_Imports.razor` inheritance chain resolution
- No `RenderFragment` / `ChildContent` tracking
- No `CascadingValue` / `CascadingParameter` flow
- No cross-component rename refactoring

## 4. Required Node Types

| Node | Description | Source |
|---|---|---|
| `RazorComponent` | Any `.razor` file | file scan |
| `RazorPage` | `RazorComponent` w/ `@page` directive | `@page` parse |
| `Parameter` | `[Parameter]` property | `.razor.cs` OR `@code` block |
| `EventCallback` | `EventCallback` / `EventCallback<T>` parameter | `.razor.cs` OR `@code` |
| `Directive` | `@inject`, `@using`, `@inherits`, `@implements`, `@typeparam`, `@page`, `@layout` | markup top-of-file |
| `RenderFragment` | `ChildContent` or named fragment slot | `RenderFragment` property |
| `CascadingValue` | CascadingValue provider | markup tag |
| `CascadingParameter` | `[CascadingParameter]` consumer | `.razor.cs` attr |
| `CodeBehindClass` | `{Component}Base` partial class | `.razor.cs` class decl |
| `CssIsolationScope` | Scoped CSS file | `.razor.css` |

## 5. Required Edge Types

| Edge | From → To | Example |
|---|---|---|
| `USES_COMPONENT` | RazorComponent → RazorComponent | `<ChildComponent />` |
| `INVOKES_HANDLER` | RazorComponent → Method | `OnClick="HandleClick"` |
| `BINDS_TO` | RazorComponent → Property | `@bind-Value="VM.Name"` |
| `PASSES_PARAMETER` | RazorComponent → Parameter | `<Child Param="@v" />` |
| `WIRES_EVENTCALLBACK` | RazorComponent → Method | `OnSaved="HandleSaved"` → EventCallback target |
| `INJECTS` | RazorComponent → Interface | `@inject IFoo F` |
| `INHERITS_COMPONENT` | RazorComponent → RazorComponent \| Class | `@inherits WidgetExampleBase` |
| `IMPLEMENTS_INTERFACE` | RazorComponent → Interface | `@implements IDisposable` |
| `RENDERS_FRAGMENT` | RazorComponent → RenderFragment | `@ChildContent` invocation |
| `ROUTES_TO` | RouteTemplate → RazorPage | `@page "/consents/{id:guid}"` |
| `CODEBEHIND_PARTNERS` | `.razor` ↔ `.razor.cs` ↔ `.razor.css` | filename triple |
| `CASCADES_VALUE` | Ancestor → Descendant | `<CascadingValue Value="@x">` |

## 6. Required Tool Operations

### Discovery

| Tool | Input | Output | Why |
|---|---|---|---|
| `list_razor_components` | `glob`, `limit`, `offset` | rows: `{qn, path, is_page}` | enumerate w/o source |
| `list_pages` | `glob?` | rows: `{qn, path, route_template}` | route inventory |
| `find_component` | `name`, `fuzzy=true` | rows: `{qn, path, score}` | name lookup |
| `find_components_injecting` | `service_qn` | rows: `{qn, path}` | DI reverse-lookup |

### .NET ↔ Razor Tracing (CRITICAL — currently impossible)

| Tool | Input | Output | Why |
|---|---|---|---|
| `find_component_usages` | `component_name` | rows: `{file, line, tag, attrs[]}` | who embeds `<X />` |
| `find_handler_bindings` | `method_qn` | rows: `{file, line, event_name}` | markup sites calling method |
| `find_binding_targets` | `property_qn` | rows: `{file, line, bind_name}` | all `@bind` against prop |
| `find_parameter_passers` | `component`, `parameter` | rows: `{file, line, expr}` | call sites supplying param |
| `find_route_definitions` | `template \| component` | rows: `{component_qn, template}` | `@page` resolution |

### Structure

| Tool | Input | Output | Why |
|---|---|---|---|
| `get_component_api` | `component_qn` | `{parameters[], events[], fragments[], injects[], lifecycle[]}` | surface introspection |
| `get_component_tree` | `page_qn` | nested `{component_qn, children[]}` | transitive render tree |
| `get_cascading_chain` | `component_qn` | rows: `{ancestor_qn, cascade_name, type}` | CascadingValue providers |

### Edit (phase 3)

| Tool | Input | Effect |
|---|---|---|
| `rename_component` | `old_qn`, `new_name` | updates tags + imports + routes + code-behind class |
| `add_parameter` | `component_qn`, `param_spec` | propagates to call sites |
| `rename_parameter` | `component_qn`, `old`, `new` | propagates to markup + code |

## 7. Token Efficiency Principles (MANDATORY)

1. **Graph-first discovery** — tabular rows, qualified names only, no source snippets in list tools
2. **Code fetch on demand** — separate `get_snippet(qn)`; never bundle source in list results
3. **Scoped queries** — file glob + namespace + component-type filters on every tool
4. **Pagination built-in** — `limit` + `offset` default on every list tool
5. **No metadata duplication** — qn encodes namespace + file; don't return both
6. **Batch support** — arrays where natural (`get_component_api(["A","B","C"])`)
7. **Label / structural ranking** — top-level components score above nested classes
8. **Projection control** — tool-level field subset (`names_only` vs `full_api`)
9. **Incremental reindex** — file-change delta, not full rebuild
10. **Stable symbol IDs** — survive renames; no string-match fragility

## 8. Implementation Options

| Option | Approach | Effort | Token Efficiency | Risk |
|---|---|---|---|---|
| **1. Extend cmm** | Add Razor parser (`Microsoft.AspNetCore.Razor.Language` + Roslyn) → emit nodes/edges into existing graph; reuses BM25 + `query_graph` + `get_code_snippet` | Medium | **Highest** — unified Cypher over Razor+C# | Low — additive |
| **2. Wrap rzls via mcp-language-server** | stdio passthrough to `dotnet/razor` rzls binary | Low | **Poor** — LSP = fat responses; no cross-component graph | Medium — LSP impedance |
| **3. New Razor MCP from scratch** | Full Roslyn workspace + Razor source generators | High | High | High — duplicates infra |
| **4. Fix serena upstream** | Register `.razor` in language map → Roslyn Razor subsystem | Low-Med | Medium — symbol-level only; no graph queries | High — upstream dependency |

**Recommendation:** **Option 1 — Extend cmm.** Highest token efficiency; fits existing `query_graph` infra; unified Cypher over Razor+C# graph; additive risk profile.

## 9. MVP Phasing

### Phase 1 — Must-Have

- Parse `.razor`: `@page`, `@inherits`, `@inject`, `@using`, `@code`, component tags, event bindings, `@bind` targets, `[Parameter]` declarations
- Nodes: `RazorComponent`, `RazorPage`, `Parameter`, `Directive`
- Edges: `USES_COMPONENT`, `INVOKES_HANDLER`, `BINDS_TO`, `INJECTS`, `INHERITS_COMPONENT`, `CODEBEHIND_PARTNERS`
- Tools: `list_razor_components`, `find_component_usages`, `find_handler_bindings`, `get_component_api`

### Phase 2 — Full Coverage

- `RenderFragment` / `ChildContent` resolution
- `CascadingValue` flow tracking
- Partial class unification — `.razor` + `.razor.cs` → single symbol table
- `_Imports.razor` inheritance chain
- Scoped CSS isolation detection

### Phase 3 — Advanced

- Rename refactoring across markup + code-behind
- Parameter add/remove propagation
- Dead component detection
- Routing conflict detection

## 10. Success Criteria

- `find_handler_bindings("WidgetExampleBase.HandleValueChanged")` → returns `MyApp.User.Client/Areas/Consents/WidgetExample.razor:96`
- `find_component_usages("WidgetExample")` → all `.razor` files embedding the tag
- `list_pages()` → every component w/ `@page` directive across both Blazor clients
- `get_component_api("InputField")` → all `[Parameter]` props + `EventCallback`s (anchor: `MyApp.Components/General/InputField.razor`)
- Full reindex of 500+ `.razor` files < 30 seconds
- Workflow "find all usages of X component + read one usage snippet" < 2000 tokens total

## 11. Out of Scope

- Razor Pages (MVC) — project uses Blazor components only
- `.cshtml` files — not present
- Server-side Blazor — WASM only
- Hot reload integration
- IntelliSense-style completions — IDE concern
