namespace BlazeDex.Mcp.Persistence;

/// <summary>
/// Tier 2 SQLite schema v4 DDL. Bumped from v1 in Phase 2 Batch 01
/// (spec §E1) to add the nine new row tables required by the cascading,
/// fragment, binding, render-mode, and navigation trackers. All tables are
/// created up-front via idempotent DDL; the version-mismatch path in
/// <see cref="Tier2Cache"/> discards any surviving v1 DB on first open.
/// </summary>
/// <remarks>
/// <para>
/// All file location columns are stored PRE-MAPPED — <c>.razor</c> source
/// coordinates only, never <c>.razor.g.cs</c> generated-file coords (D2 rule,
/// PLAN.md §Storage model). The walker has already run
/// <c>Location.GetMappedLineSpan()</c> before rows reach persistence.
/// </para>
/// <para>
/// <c>component_api.sub_rows_json</c> holds serialized parameters/events/
/// injects as a single JSON blob — locked decision (PLAN.md task 07
/// §"component_api sub-row storage"). Access pattern is "load full
/// ComponentApiRow by FQN", so splitting sub-rows into separate tables would
/// add 3-4 joins per read for zero benefit at ~100 components per solution.
/// </para>
/// </remarks>
internal static class Tier2Schema
{
    /// <summary>
    /// Schema version stamped into <c>PRAGMA user_version</c> and the
    /// <c>meta.schema_version</c> row. Bumping this number triggers a
    /// delete+rebuild via <see cref="Tier2Cache"/>'s version-check path.
    /// </summary>
    /// <remarks>
    /// v3 (Batch 06 task 06.1) — adds <c>razor_component.accessibility</c>
    /// column to back <c>find_unused_components</c>'s <c>includePublic</c>
    /// filter. Existing v2 DBs on disk are rebuilt on first open via the
    /// version-mismatch path.
    /// v4 (Gap #33) — adds <c>nav_link_usage.raw_expression</c> column to
    /// surface interpolated href expression text on yellow NavLink rows.
    /// </remarks>
    public const int SchemaVersion = 4;

    /// <summary>
    /// Idempotent table creation DDL. Uses <c>CREATE TABLE IF NOT EXISTS</c>
    /// so repeated opens on the same DB are cheap.
    /// </summary>
    public const string CreateTablesSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS project (
            project_id INTEGER PRIMARY KEY AUTOINCREMENT,
            csproj_path TEXT NOT NULL UNIQUE,
            assembly_name TEXT NOT NULL,
            last_build_ms INTEGER NOT NULL,
            load_errors_json TEXT
        );

        CREATE TABLE IF NOT EXISTS project_dep (
            project_id INTEGER NOT NULL,
            depends_on_project_id INTEGER NOT NULL,
            PRIMARY KEY (project_id, depends_on_project_id)
        );

        CREATE TABLE IF NOT EXISTS fingerprint (
            project_id INTEGER NOT NULL,
            path TEXT NOT NULL,
            mtime_ticks INTEGER NOT NULL,
            size_bytes INTEGER NOT NULL,
            PRIMARY KEY (project_id, path)
        );
        CREATE INDEX IF NOT EXISTS ix_fingerprint_project ON fingerprint(project_id);

        CREATE TABLE IF NOT EXISTS component_usage (
            project_id INTEGER NOT NULL,
            source_file TEXT NOT NULL,
            line INTEGER NOT NULL,
            column INTEGER NOT NULL,
            component_name TEXT NOT NULL,
            component_full_name TEXT NOT NULL,
            resolved INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_usage_project ON component_usage(project_id);
        CREATE INDEX IF NOT EXISTS ix_usage_name ON component_usage(component_name);

        CREATE TABLE IF NOT EXISTS component_api (
            project_id INTEGER NOT NULL,
            component_full_name TEXT NOT NULL,
            short_name TEXT NOT NULL,
            code_behind_file TEXT,
            stylesheet_file TEXT,
            sub_rows_json TEXT NOT NULL,
            PRIMARY KEY (project_id, component_full_name)
        );

        CREATE TABLE IF NOT EXISTS handler_binding (
            project_id INTEGER NOT NULL,
            component_full_name TEXT NOT NULL,
            event_name TEXT NOT NULL,
            handler_method_full_name TEXT NOT NULL,
            handler_decl_file TEXT NOT NULL,
            handler_decl_line INTEGER NOT NULL,
            handler_decl_column INTEGER NOT NULL,
            resolved_through_base INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS page (
            project_id INTEGER NOT NULL,
            route TEXT NOT NULL,
            component_full_name TEXT NOT NULL,
            decl_file TEXT NOT NULL,
            decl_line INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS razor_component (
            project_id INTEGER NOT NULL,
            file_path TEXT NOT NULL,
            component_full_name TEXT,
            code_behind_file TEXT,
            stylesheet_file TEXT,
            resolved INTEGER NOT NULL,
            accessibility TEXT NOT NULL DEFAULT 'internal'
        );

        CREATE TABLE IF NOT EXISTS render_fragment_def (
            project_id INTEGER NOT NULL,
            slot_name TEXT NOT NULL,
            component_fqn TEXT NOT NULL,
            is_non_generic INTEGER NOT NULL,
            context_type TEXT,
            decl_file TEXT,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_rfd_component ON render_fragment_def(component_fqn);

        CREATE TABLE IF NOT EXISTS render_fragment_usage (
            project_id INTEGER NOT NULL,
            parent_fqn TEXT NOT NULL,
            slot_name TEXT NOT NULL,
            is_non_generic INTEGER NOT NULL,
            context_type TEXT,
            ctx_param_name TEXT NOT NULL DEFAULT 'context',
            usage_file TEXT NOT NULL,
            usage_line INTEGER NOT NULL,
            usage_col INTEGER NOT NULL,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_rfu_parent ON render_fragment_usage(parent_fqn);

        CREATE TABLE IF NOT EXISTS cascading_provider (
            project_id INTEGER NOT NULL,
            provider_fqn TEXT NOT NULL,
            provider_file TEXT NOT NULL,
            provider_line INTEGER NOT NULL,
            value_type_fqn TEXT,
            cascade_name TEXT,
            is_fixed INTEGER NOT NULL,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_cp_value_type ON cascading_provider(value_type_fqn);

        CREATE TABLE IF NOT EXISTS cascading_consumer (
            project_id INTEGER NOT NULL,
            consumer_fqn TEXT NOT NULL,
            property_name TEXT NOT NULL,
            property_type_fqn TEXT NOT NULL,
            cascade_name TEXT,
            is_nullable INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_cc_prop_type ON cascading_consumer(property_type_fqn);

        CREATE TABLE IF NOT EXISTS attribute_binding (
            project_id INTEGER NOT NULL,
            parent_fqn TEXT NOT NULL,
            child_fqn TEXT NOT NULL,
            parameter_name TEXT NOT NULL,
            binding_kind TEXT NOT NULL,
            value_expression TEXT NOT NULL,
            value_symbol_fqn TEXT,
            usage_file TEXT NOT NULL,
            usage_line INTEGER NOT NULL,
            usage_col INTEGER NOT NULL,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_ab_child_param ON attribute_binding(child_fqn, parameter_name);
        CREATE INDEX IF NOT EXISTS ix_ab_value_sym ON attribute_binding(value_symbol_fqn);

        CREATE TABLE IF NOT EXISTS render_mode (
            project_id INTEGER NOT NULL,
            component_fqn TEXT NOT NULL,
            declared_mode TEXT,
            usage_file TEXT,
            usage_line INTEGER NOT NULL DEFAULT 0,
            usage_col INTEGER NOT NULL DEFAULT 0,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_rm_component ON render_mode(component_fqn);

        CREATE TABLE IF NOT EXISTS nav_link_usage (
            project_id INTEGER NOT NULL,
            href TEXT NOT NULL,
            containing_fqn TEXT NOT NULL,
            usage_file TEXT NOT NULL,
            usage_line INTEGER NOT NULL,
            resolved INTEGER NOT NULL,
            reason TEXT,
            raw_expression TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_nl_href ON nav_link_usage(href);

        CREATE TABLE IF NOT EXISTS navigate_to_call (
            project_id INTEGER NOT NULL,
            target_path TEXT NOT NULL,
            containing_symbol_fqn TEXT NOT NULL,
            usage_file TEXT NOT NULL,
            usage_line INTEGER NOT NULL,
            resolved INTEGER NOT NULL,
            reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_nt_path ON navigate_to_call(target_path);

        CREATE TABLE IF NOT EXISTS anchor_href (
            project_id INTEGER NOT NULL,
            href TEXT NOT NULL,
            containing_fqn TEXT NOT NULL,
            usage_file TEXT NOT NULL,
            usage_line INTEGER NOT NULL
        );
        """;

    /// <summary>
    /// Meta key names stored in the <c>meta</c> table. Centralised so
    /// task 08 can add write-back code without redefining the keys.
    /// </summary>
    public static class MetaKeys
    {
        public const string SchemaVersion = "schema_version";
        public const string SolutionPath = "solution_path";
        public const string BuiltAt = "built_at";
        public const string RoslynVersion = "roslyn_version";
        public const string BlazeDexVersion = "blazedex_version";
    }

    /// <summary>
    /// Table names centralised so task 08 row-table read/write code never
    /// string-literals a schema name inline.
    /// </summary>
    public static class Tables
    {
        public const string Meta = "meta";
        public const string Project = "project";
        public const string ProjectDep = "project_dep";
        public const string Fingerprint = "fingerprint";
        public const string ComponentUsage = "component_usage";
        public const string ComponentApi = "component_api";
        public const string HandlerBinding = "handler_binding";
        public const string Page = "page";
        public const string RazorComponent = "razor_component";
        public const string RenderFragmentDef = "render_fragment_def";
        public const string RenderFragmentUsage = "render_fragment_usage";
        public const string CascadingProvider = "cascading_provider";
        public const string CascadingConsumer = "cascading_consumer";
        public const string AttributeBinding = "attribute_binding";
        public const string RenderMode = "render_mode";
        public const string NavLinkUsage = "nav_link_usage";
        public const string NavigateToCall = "navigate_to_call";
        public const string AnchorHref = "anchor_href";
    }
}
