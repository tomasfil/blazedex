using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Indexing;
using BlazeDex.Mcp.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Tier 2 SQLite row-table write-back + warm-load (task 08).
/// </summary>
/// <remarks>
/// <para>
/// Locked decisions (PLAN.md §task-08):
/// </para>
/// <list type="bullet">
///   <item><description>
///     Per-project transactional write — <c>BEGIN</c>, delete all rows for
///     the project across every row table + fingerprint, re-insert, <c>COMMIT</c>.
///     Any exception → rollback + log warning + return <see langword="false"/>;
///     never rethrows into <see cref="IndexService"/>.
///   </description></item>
///   <item><description>
///     <c>component_api.sub_rows_json</c> stores the full
///     <see cref="ComponentApiRow"/> serialized by reflection-based
///     <see cref="JsonSerializer"/> — Parameters / Events / Injects are
///     a single JSON blob because the access pattern is always "load full
///     ComponentApiRow by FQN" (no joinable queries).
///   </description></item>
///   <item><description>
///     Every SQL statement is parameterised — no string interpolation into
///     command text. Table + column names come from
///     <see cref="Tier2Schema.Tables"/> where available.
///   </description></item>
///   <item><description>
///     Cancellation propagates via <see cref="OperationCanceledException"/>
///     re-throw — caller can abort a slow write-back cleanly. All other
///     exception paths are swallowed with a warning log.
///   </description></item>
/// </list>
/// </remarks>
public sealed partial class Tier2Cache
{
    private static readonly JsonSerializerOptions RowJsonOptions = new()
    {
        WriteIndented = false,
        IncludeFields = false,
    };

    /// <summary>
    /// Writes a single <see cref="ProjectSnapshot"/> atomically to the Tier 2
    /// database: delete the project's existing rows across every row table +
    /// fingerprint, then re-insert. Idempotent — safe to call with unchanged
    /// rows after a drift rebuild.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the transaction committed cleanly;
    /// <see langword="false"/> on any failure (logged + swallowed).
    /// </returns>
    public bool WriteProjectSnapshot(
        string databasePath,
        ProjectSnapshot project,
        string? solutionPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(project);

        var stopwatch = Stopwatch.StartNew();
        var connectionString = $"Data Source={databasePath};Mode=ReadWriteCreate;Pooling=False;";

        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        try
        {
            connection = new SqliteConnection(connectionString);
            connection.Open();
            cancellationToken.ThrowIfCancellationRequested();

            transaction = connection.BeginTransaction();

            UpsertSolutionMeta(connection, transaction, solutionPath);
            var projectId = UpsertProjectRow(connection, transaction, project);

            DeleteProjectRows(connection, transaction, projectId);

            InsertFingerprintRows(connection, transaction, projectId, project.Fingerprint, cancellationToken);
            InsertRazorComponentRows(connection, transaction, projectId, project.RazorComponents, cancellationToken);
            InsertComponentUsageRows(connection, transaction, projectId, project.ComponentUsages, cancellationToken);
            InsertPageRows(connection, transaction, projectId, project.RazorPages, cancellationToken);
            InsertHandlerBindingRows(connection, transaction, projectId, project.HandlerBindings, cancellationToken);
            InsertComponentApiRows(connection, transaction, projectId, project.ComponentApis, cancellationToken);
            InsertRenderFragmentDefRows(connection, transaction, projectId, project.RenderFragmentDefs, cancellationToken);
            InsertRenderFragmentUsageRows(connection, transaction, projectId, project.RenderFragmentUsages, cancellationToken);
            InsertCascadingProviderRows(connection, transaction, projectId, project.CascadingProviders, cancellationToken);
            InsertCascadingConsumerRows(connection, transaction, projectId, project.CascadingConsumers, cancellationToken);
            InsertAttributeBindingRows(connection, transaction, projectId, project.AttributeBindings, cancellationToken);
            InsertRenderModeRows(connection, transaction, projectId, project.RenderModes, cancellationToken);
            InsertNavLinkUsageRows(connection, transaction, projectId, project.NavLinkUsages, cancellationToken);
            InsertNavigateToCallRows(connection, transaction, projectId, project.NavigateToCalls, cancellationToken);
            InsertAnchorHrefRows(connection, transaction, projectId, project.AnchorHrefs, cancellationToken);

            transaction.Commit();
            stopwatch.Stop();

            _logger.LogInformation(
                "Tier 2 write-back: {Project} ({UsageCount} usages, {ComponentCount} components, {BindingCount} bindings, {ApiCount} APIs) in {Elapsed}ms",
                project.ProjectPath,
                project.ComponentUsages.Length,
                project.RazorComponents.Length,
                project.HandlerBindings.Length,
                project.ComponentApis.Length,
                stopwatch.ElapsedMilliseconds);
            return true;
        }
        catch (OperationCanceledException)
        {
            TryRollback(transaction);
            throw;
        }
        catch (SqliteException ex)
        {
            TryRollback(transaction);
            _logger.LogWarning(ex, "Tier 2 write-back SQLite error for {Project}", project.ProjectPath);
            return false;
        }
        catch (IOException ex)
        {
            TryRollback(transaction);
            _logger.LogWarning(ex, "Tier 2 write-back I/O error for {Project}", project.ProjectPath);
            return false;
        }
        catch (JsonException ex)
        {
            TryRollback(transaction);
            _logger.LogWarning(ex, "Tier 2 write-back JSON error for {Project}", project.ProjectPath);
            return false;
        }
        finally
        {
            transaction?.Dispose();
            connection?.Dispose();
        }
    }

    /// <summary>
    /// Async counterpart to <see cref="WriteProjectSnapshot(string, ProjectSnapshot, string?, CancellationToken)"/>
    /// used by the cold-build awaited write-back path in
    /// <see cref="IndexService"/>. The synchronous body runs on a thread-pool
    /// worker so the caller can <c>await</c> the SQLite I/O off its current
    /// thread without blocking it. The drift-rebuild fire-and-forget path
    /// keeps calling the sync overload — only the cold-build path needs to
    /// await completion (race fix: cold-build write-back must finish before
    /// a subsequent invalidation can race against an empty Tier 2).
    /// </summary>
    /// <param name="databasePath">Absolute path to the Tier 2 SQLite database.</param>
    /// <param name="project">Project snapshot to persist.</param>
    /// <param name="solutionPath">Owning solution path (may be <see langword="null"/> in single-project mode).</param>
    /// <param name="ct">Cooperative cancellation token threaded into the inner sync call.</param>
    public Task WriteProjectSnapshotAsync(
        string databasePath,
        ProjectSnapshot project,
        string? solutionPath,
        CancellationToken ct)
        => Task.Run(() => WriteProjectSnapshot(databasePath, project, solutionPath, ct), ct);

    /// <summary>
    /// Reads every row-table slice for the supplied project paths and
    /// reconstructs <see cref="ProjectSnapshot"/> POCOs. Returns
    /// <see langword="null"/> on any failure — the caller (warm-load path in
    /// <see cref="IndexService"/>) treats that as "Tier 2 unusable, fall
    /// through to Roslyn cold build".
    /// </summary>
    public IReadOnlyList<ProjectSnapshot>? ReadProjectSnapshots(
        string databasePath,
        IReadOnlyList<string> projectPaths,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(projectPaths);

        if (projectPaths.Count == 0)
        {
            return [];
        }

        var stopwatch = Stopwatch.StartNew();
        var connectionString = $"Data Source={databasePath};Mode=ReadWrite;Pooling=False;";

        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            cancellationToken.ThrowIfCancellationRequested();

            var pathToId = LoadProjectIds(connection, projectPaths);
            if (pathToId.Count != projectPaths.Count)
            {
                _logger.LogInformation(
                    "Tier 2 warm-load: project row-table miss ({Found}/{Total}) — falling through to cold build",
                    pathToId.Count,
                    projectPaths.Count);
                return null;
            }

            var result = new List<ProjectSnapshot>(projectPaths.Count);
            foreach (var csprojPath in projectPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var projectId = pathToId[csprojPath];
                var snapshot = ReadSingleProjectSnapshot(connection, csprojPath, projectId);
                result.Add(snapshot);
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Tier 2 row-table read: {ProjectCount} projects in {Elapsed}ms",
                result.Count,
                stopwatch.ElapsedMilliseconds);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Tier 2 row-table read SQLite error — degrading to Tier 1");
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Tier 2 row-table read I/O error — degrading to Tier 1");
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Tier 2 row-table read JSON deserialization error — degrading to Tier 1");
            return null;
        }
    }

    private static void TryRollback(SqliteTransaction? transaction)
    {
        if (transaction is null)
        {
            return;
        }

        // WHY: rollback on a disposed/closed connection throws
        // InvalidOperationException. If connection.Open() or BeginTransaction()
        // failed before the txn was usable, guard here so the caller's error
        // path is not polluted by a secondary exception. The try/catch below
        // is a belt-and-braces backup for races between this check and the
        // rollback call.
        if (transaction.Connection is null
            || transaction.Connection.State != System.Data.ConnectionState.Open)
        {
            return;
        }

        try
        {
            transaction.Rollback();
        }
        catch (SqliteException)
        {
            // WHY: rollback errors are terminal for this txn but must not mask
            // the original exception — the caller already logged it.
        }
        catch (InvalidOperationException)
        {
            // WHY: rollback after commit or on a closed connection throws
            // InvalidOperationException — harmless in the error-path finally.
        }
    }

    private void UpsertSolutionMeta(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? solutionPath)
    {
        if (string.IsNullOrWhiteSpace(solutionPath))
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"INSERT OR REPLACE INTO {Tier2Schema.Tables.Meta}(key, value) VALUES($key, $value);";
        cmd.Parameters.AddWithValue("$key", Tier2Schema.MetaKeys.SolutionPath);
        cmd.Parameters.AddWithValue("$value", solutionPath);
        cmd.ExecuteNonQuery();

        using var stampCmd = connection.CreateCommand();
        stampCmd.Transaction = transaction;
        stampCmd.CommandText = $"INSERT OR REPLACE INTO {Tier2Schema.Tables.Meta}(key, value) VALUES($key, $value);";
        stampCmd.Parameters.AddWithValue("$key", Tier2Schema.MetaKeys.BuiltAt);
        stampCmd.Parameters.AddWithValue("$value", DateTime.UtcNow.ToString("O"));
        stampCmd.ExecuteNonQuery();
    }

    private static long UpsertProjectRow(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProjectSnapshot project)
    {
        var assemblyName = Path.GetFileNameWithoutExtension(project.ProjectPath);
        var loadErrorsJson = JsonSerializer.Serialize(project.LoadErrors, RowJsonOptions);

        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = $"""
                INSERT INTO {Tier2Schema.Tables.Project}(csproj_path, assembly_name, last_build_ms, load_errors_json)
                VALUES($csproj, $asm, 0, $errs)
                ON CONFLICT(csproj_path) DO UPDATE SET
                    assembly_name = excluded.assembly_name,
                    load_errors_json = excluded.load_errors_json;
                """;
            upsert.Parameters.AddWithValue("$csproj", project.ProjectPath);
            upsert.Parameters.AddWithValue("$asm", assemblyName);
            upsert.Parameters.AddWithValue("$errs", loadErrorsJson);
            upsert.ExecuteNonQuery();
        }

        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT project_id FROM {Tier2Schema.Tables.Project} WHERE csproj_path = $csproj;";
        select.Parameters.AddWithValue("$csproj", project.ProjectPath);
        var result = select.ExecuteScalar();
        if (result is long projectId)
        {
            return projectId;
        }

        throw new InvalidOperationException(
            $"Tier 2: failed to resolve project_id for {project.ProjectPath} after upsert.");
    }

    private static void DeleteProjectRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId)
    {
        // WHY: order doesn't matter — no FKs declared in schema — but we list
        // every row table explicitly so adding a new table to Tier2Schema flags
        // a compile miss here instead of a silent leak.
        var tables = new[]
        {
            Tier2Schema.Tables.Fingerprint,
            Tier2Schema.Tables.ComponentUsage,
            Tier2Schema.Tables.ComponentApi,
            Tier2Schema.Tables.HandlerBinding,
            Tier2Schema.Tables.Page,
            Tier2Schema.Tables.RazorComponent,
            Tier2Schema.Tables.RenderFragmentDef,
            Tier2Schema.Tables.RenderFragmentUsage,
            Tier2Schema.Tables.CascadingProvider,
            Tier2Schema.Tables.CascadingConsumer,
            Tier2Schema.Tables.AttributeBinding,
            Tier2Schema.Tables.RenderMode,
            Tier2Schema.Tables.NavLinkUsage,
            Tier2Schema.Tables.NavigateToCall,
            Tier2Schema.Tables.AnchorHref,
        };

        foreach (var table in tables)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"DELETE FROM {table} WHERE project_id = $pid;";
            cmd.Parameters.AddWithValue("$pid", projectId);
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertFingerprintRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        Fingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        if (fingerprint.Entries.Count == 0)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.Fingerprint}(project_id, path, mtime_ticks, size_bytes)
            VALUES($pid, $path, $mtime, $size);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var pathParam = cmd.Parameters.Add("$path", SqliteType.Text);
        var mtimeParam = cmd.Parameters.Add("$mtime", SqliteType.Integer);
        var sizeParam = cmd.Parameters.Add("$size", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var kvp in fingerprint.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pathParam.Value = kvp.Key;
            mtimeParam.Value = kvp.Value.LastWriteTicksUtc;
            sizeParam.Value = kvp.Value.Size;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRazorComponentRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<RazorComponentRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.RazorComponent}
                (project_id, file_path, component_full_name, code_behind_file, stylesheet_file, resolved, accessibility)
            VALUES($pid, $file, $fqn, $cb, $css, $resolved, $access);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var cbParam = cmd.Parameters.Add("$cb", SqliteType.Text);
        var cssParam = cmd.Parameters.Add("$css", SqliteType.Text);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var accessParam = cmd.Parameters.Add("$access", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fileParam.Value = row.File;
            fqnParam.Value = (object?)row.ComponentFullName ?? DBNull.Value;
            cbParam.Value = (object?)row.CodeBehindFile ?? DBNull.Value;
            cssParam.Value = (object?)row.StylesheetFile ?? DBNull.Value;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            // WHY: schema defaults to "internal" but pass the row value explicitly
            // so cold-build rows that saw a Roslyn symbol keep their true visibility.
            accessParam.Value = string.IsNullOrEmpty(row.Accessibility) ? "internal" : row.Accessibility;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertComponentUsageRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<ComponentUsageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.ComponentUsage}
                (project_id, source_file, line, column, component_name, component_full_name, resolved)
            VALUES($pid, $file, $line, $col, $name, $fqn, $resolved);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var colParam = cmd.Parameters.Add("$col", SqliteType.Integer);
        var nameParam = cmd.Parameters.Add("$name", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fileParam.Value = row.File;
            lineParam.Value = row.Line;
            colParam.Value = row.Column;
            nameParam.Value = row.ComponentName;
            // WHY: schema declares component_full_name NOT NULL; yellow-state
            // rows with a null FQN still need to round-trip, so store an empty
            // string sentinel and restore to null on read.
            fqnParam.Value = row.ComponentFullName ?? string.Empty;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertPageRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<RazorPageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.Page}
                (project_id, route, component_full_name, decl_file, decl_line)
            VALUES($pid, $route, $fqn, $file, $line);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var routeParam = cmd.Parameters.Add("$route", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            routeParam.Value = row.RouteTemplate;
            fqnParam.Value = row.ComponentFullName ?? string.Empty;
            fileParam.Value = row.File;
            lineParam.Value = row.DeclLine;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertHandlerBindingRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<HandlerBindingRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.HandlerBinding}
                (project_id, component_full_name, event_name, handler_method_full_name,
                 handler_decl_file, handler_decl_line, handler_decl_column, resolved_through_base)
            VALUES($pid, $containing, $evt, $handlerFqn, $file, $line, $col, $resolved);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var containingParam = cmd.Parameters.Add("$containing", SqliteType.Text);
        var evtParam = cmd.Parameters.Add("$evt", SqliteType.Text);
        var handlerFqnParam = cmd.Parameters.Add("$handlerFqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var colParam = cmd.Parameters.Add("$col", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            containingParam.Value = row.ContainingComponentName;
            // WHY: HandlerBindingRow has no distinct "event name" — the binding
            // site is identified by the handler method. Store HandlerName in
            // event_name so the column is populated; the short name reconstructs
            // identically on read.
            evtParam.Value = row.HandlerName;
            handlerFqnParam.Value = row.HandlerFullName ?? string.Empty;
            fileParam.Value = row.File;
            lineParam.Value = row.Line;
            colParam.Value = row.Column;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertComponentApiRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<ComponentApiRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.ComponentApi}
                (project_id, component_full_name, short_name, code_behind_file, stylesheet_file, sub_rows_json)
            VALUES($pid, $fqn, $short, $cb, $css, $json);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var shortParam = cmd.Parameters.Add("$short", SqliteType.Text);
        var cbParam = cmd.Parameters.Add("$cb", SqliteType.Text);
        var cssParam = cmd.Parameters.Add("$css", SqliteType.Text);
        var jsonParam = cmd.Parameters.Add("$json", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = new ComponentApiJsonPayload(
                row.File,
                row.Parameters,
                row.Events,
                row.Injects,
                row.Resolved,
                row.Reason,
                row.CascadingParameters,
                row.Methods,
                row.LifecycleOverrides,
                row.Fields,
                row.ClassAttributes,
                row.GenericConstraints,
                row.DocComment,
                row.Fragments);
            var json = JsonSerializer.Serialize(payload, RowJsonOptions);

            fqnParam.Value = row.ComponentFullName;
            shortParam.Value = row.ComponentName;
            cbParam.Value = (object?)row.CodeBehindFile ?? DBNull.Value;
            cssParam.Value = (object?)row.StylesheetFile ?? DBNull.Value;
            jsonParam.Value = json;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRenderFragmentDefRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<ComponentFragmentRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.RenderFragmentDef}
                (project_id, slot_name, component_fqn, is_non_generic, context_type, decl_file, resolved, reason)
            VALUES($pid, $slot, $fqn, $nonGeneric, $ctxType, $declFile, $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var slotParam = cmd.Parameters.Add("$slot", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var nonGenericParam = cmd.Parameters.Add("$nonGeneric", SqliteType.Integer);
        var ctxTypeParam = cmd.Parameters.Add("$ctxType", SqliteType.Text);
        var declFileParam = cmd.Parameters.Add("$declFile", SqliteType.Text);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            slotParam.Value = row.SlotName;
            fqnParam.Value = row.ComponentFullName;
            nonGenericParam.Value = row.IsNonGeneric ? 1 : 0;
            ctxTypeParam.Value = (object?)row.ContextTypeName ?? DBNull.Value;
            declFileParam.Value = (object?)row.DeclarationFile ?? DBNull.Value;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRenderFragmentUsageRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<RenderFragmentUsageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.RenderFragmentUsage}
                (project_id, parent_fqn, slot_name, is_non_generic, context_type,
                 ctx_param_name, usage_file, usage_line, usage_col, resolved, reason)
            VALUES($pid, $parent, $slot, $nonGeneric, $ctxType,
                   $ctxParam, $file, $line, $col, $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var parentParam = cmd.Parameters.Add("$parent", SqliteType.Text);
        var slotParam = cmd.Parameters.Add("$slot", SqliteType.Text);
        var nonGenericParam = cmd.Parameters.Add("$nonGeneric", SqliteType.Integer);
        var ctxTypeParam = cmd.Parameters.Add("$ctxType", SqliteType.Text);
        var ctxParamNameParam = cmd.Parameters.Add("$ctxParam", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var colParam = cmd.Parameters.Add("$col", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parentParam.Value = row.ParentComponentFullName;
            slotParam.Value = row.SlotName;
            nonGenericParam.Value = row.IsNonGeneric ? 1 : 0;
            ctxTypeParam.Value = (object?)row.ContextTypeName ?? DBNull.Value;
            // WHY: schema defaults ctx_param_name to 'context' when absent —
            // we always send a value (possibly empty for the non-generic form)
            // so the NOT NULL constraint is satisfied deterministically.
            ctxParamNameParam.Value = row.ContextParameterName ?? string.Empty;
            fileParam.Value = row.UsageFile;
            lineParam.Value = row.UsageLine;
            colParam.Value = row.UsageColumn;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertCascadingProviderRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<CascadingValueProviderRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.CascadingProvider}
                (project_id, provider_fqn, provider_file, provider_line,
                 value_type_fqn, cascade_name, is_fixed, resolved, reason)
            VALUES($pid, $fqn, $file, $line, $valType, $name, $isFixed, $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var valTypeParam = cmd.Parameters.Add("$valType", SqliteType.Text);
        var nameParam = cmd.Parameters.Add("$name", SqliteType.Text);
        var isFixedParam = cmd.Parameters.Add("$isFixed", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fqnParam.Value = row.ProviderComponentFullName;
            fileParam.Value = row.ProviderFile;
            lineParam.Value = row.ProviderLine;
            valTypeParam.Value = (object?)row.ValueTypeFullName ?? DBNull.Value;
            nameParam.Value = (object?)row.CascadeName ?? DBNull.Value;
            isFixedParam.Value = row.IsFixed ? 1 : 0;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertCascadingConsumerRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<CascadingValueConsumerRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.CascadingConsumer}
                (project_id, consumer_fqn, property_name, property_type_fqn,
                 cascade_name, is_nullable)
            VALUES($pid, $fqn, $prop, $propType, $name, $isNullable);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var propParam = cmd.Parameters.Add("$prop", SqliteType.Text);
        var propTypeParam = cmd.Parameters.Add("$propType", SqliteType.Text);
        var nameParam = cmd.Parameters.Add("$name", SqliteType.Text);
        var isNullableParam = cmd.Parameters.Add("$isNullable", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fqnParam.Value = row.ConsumerComponentFullName;
            propParam.Value = row.PropertyName;
            propTypeParam.Value = row.PropertyTypeFullName;
            nameParam.Value = (object?)row.CascadeName ?? DBNull.Value;
            isNullableParam.Value = row.IsNullable ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertAttributeBindingRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<ComponentAttributeBindingRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.AttributeBinding}
                (project_id, parent_fqn, child_fqn, parameter_name, binding_kind,
                 value_expression, value_symbol_fqn, usage_file, usage_line, usage_col,
                 resolved, reason)
            VALUES($pid, $parent, $child, $param, $kind,
                   $expr, $valSym, $file, $line, $col,
                   $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var parentParam = cmd.Parameters.Add("$parent", SqliteType.Text);
        var childParam = cmd.Parameters.Add("$child", SqliteType.Text);
        var paramNameParam = cmd.Parameters.Add("$param", SqliteType.Text);
        var kindParam = cmd.Parameters.Add("$kind", SqliteType.Text);
        var exprParam = cmd.Parameters.Add("$expr", SqliteType.Text);
        var valSymParam = cmd.Parameters.Add("$valSym", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var colParam = cmd.Parameters.Add("$col", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parentParam.Value = row.ParentComponentFullName;
            childParam.Value = row.ChildComponentFullName;
            paramNameParam.Value = row.ParameterName;
            kindParam.Value = row.BindingKind;
            exprParam.Value = row.ValueExpression;
            valSymParam.Value = (object?)row.ValueSymbolFullName ?? DBNull.Value;
            fileParam.Value = row.UsageFile;
            lineParam.Value = row.UsageLine;
            colParam.Value = row.UsageColumn;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRenderModeRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<RenderModeRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.RenderMode}
                (project_id, component_fqn, declared_mode, usage_file, usage_line, usage_col,
                 resolved, reason)
            VALUES($pid, $fqn, $mode, $file, $line, $col,
                   $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var modeParam = cmd.Parameters.Add("$mode", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var colParam = cmd.Parameters.Add("$col", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fqnParam.Value = row.ComponentFullName;
            modeParam.Value = (object?)row.DeclaredMode ?? DBNull.Value;
            fileParam.Value = (object?)row.UsageFile ?? DBNull.Value;
            lineParam.Value = row.UsageLine;
            colParam.Value = row.UsageColumn;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertNavLinkUsageRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<NavLinkUsageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.NavLinkUsage}
                (project_id, href, containing_fqn, usage_file, usage_line, resolved, reason, raw_expression)
            VALUES($pid, $href, $fqn, $file, $line, $resolved, $reason, $rawExpr);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var hrefParam = cmd.Parameters.Add("$href", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);
        var rawExprParam = cmd.Parameters.Add("$rawExpr", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hrefParam.Value = row.Href ?? string.Empty;
            fqnParam.Value = row.ContainingComponentFullName ?? string.Empty;
            fileParam.Value = row.UsageFile;
            lineParam.Value = row.UsageLine;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            rawExprParam.Value = (object?)row.RawExpression ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertNavigateToCallRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<NavigateToCallRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.NavigateToCall}
                (project_id, target_path, containing_symbol_fqn, usage_file, usage_line, resolved, reason)
            VALUES($pid, $path, $fqn, $file, $line, $resolved, $reason);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var pathParam = cmd.Parameters.Add("$path", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);
        var resolvedParam = cmd.Parameters.Add("$resolved", SqliteType.Integer);
        var reasonParam = cmd.Parameters.Add("$reason", SqliteType.Text);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pathParam.Value = row.TargetPath ?? string.Empty;
            fqnParam.Value = row.ContainingSymbolFullName ?? string.Empty;
            fileParam.Value = row.UsageFile;
            lineParam.Value = row.UsageLine;
            resolvedParam.Value = row.Resolved ? 1 : 0;
            reasonParam.Value = (object?)row.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertAnchorHrefRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long projectId,
        ImmutableArray<AnchorHrefRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Tier2Schema.Tables.AnchorHref}
                (project_id, href, containing_fqn, usage_file, usage_line)
            VALUES($pid, $href, $fqn, $file, $line);
            """;
        var pidParam = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var hrefParam = cmd.Parameters.Add("$href", SqliteType.Text);
        var fqnParam = cmd.Parameters.Add("$fqn", SqliteType.Text);
        var fileParam = cmd.Parameters.Add("$file", SqliteType.Text);
        var lineParam = cmd.Parameters.Add("$line", SqliteType.Integer);

        pidParam.Value = projectId;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hrefParam.Value = row.Href;
            fqnParam.Value = row.ContainingComponentFullName ?? string.Empty;
            fileParam.Value = row.UsageFile;
            lineParam.Value = row.UsageLine;
            cmd.ExecuteNonQuery();
        }
    }

    private static Dictionary<string, long> LoadProjectIds(
        SqliteConnection connection,
        IReadOnlyList<string> projectPaths)
    {
        var pathToId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT project_id, csproj_path FROM {Tier2Schema.Tables.Project};";
        using var reader = cmd.ExecuteReader();
        var known = new HashSet<string>(projectPaths, StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var projectId = reader.GetInt64(0);
            var csproj = reader.GetString(1);
            if (known.Contains(csproj))
            {
                pathToId[csproj] = projectId;
            }
        }

        return pathToId;
    }

    private static ProjectSnapshot ReadSingleProjectSnapshot(
        SqliteConnection connection,
        string projectPath,
        long projectId)
    {
        var fingerprint = ReadFingerprint(connection, projectId);
        var razorComponents = ReadRazorComponents(connection, projectId);
        var usages = ReadComponentUsages(connection, projectId);
        var pages = ReadPages(connection, projectId);
        var bindings = ReadHandlerBindings(connection, projectId);
        var renderFragmentDefs = ReadRenderFragmentDefs(connection, projectId);
        var renderFragmentUsages = ReadRenderFragmentUsages(connection, projectId);
        var cascadingProviders = ReadCascadingProviders(connection, projectId);
        var cascadingConsumers = ReadCascadingConsumers(connection, projectId);
        var attributeBindings = ReadAttributeBindings(connection, projectId);
        var renderModes = ReadRenderModes(connection, projectId);
        var navLinkUsages = ReadNavLinkUsages(connection, projectId);
        var navigateToCalls = ReadNavigateToCalls(connection, projectId);
        var anchorHrefs = ReadAnchorHrefs(connection, projectId);
        // WHY: apis are read after renderFragmentDefs so the reader can pair
        // each API row with its slice of the fragment-def list keyed on
        // ComponentFullName. Keeps Tier 2 round-trip authoritative without an
        // extra denormalized column on component_api.
        var apis = ReadComponentApis(connection, projectId, renderFragmentDefs);

        // WHY: IsPage is not a column in razor_component; reconstruct it by
        // intersecting RazorComponents.ComponentFullName with the page table's
        // ComponentFullName set. Any component FQN appearing as a page is
        // flipped to IsPage=true.
        var pageFqns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            if (!string.IsNullOrEmpty(page.ComponentFullName))
            {
                pageFqns.Add(page.ComponentFullName!); // WHY: guarded by IsNullOrEmpty check above
            }
        }

        if (pageFqns.Count > 0)
        {
            var rebuilt = ImmutableArray.CreateBuilder<RazorComponentRow>(razorComponents.Length);
            foreach (var row in razorComponents)
            {
                if (row.ComponentFullName is not null && pageFqns.Contains(row.ComponentFullName))
                {
                    rebuilt.Add(row with { IsPage = true });
                }
                else
                {
                    rebuilt.Add(row);
                }
            }

            razorComponents = rebuilt.MoveToImmutable();
        }

        var projectDirectory = Path.GetDirectoryName(projectPath) ?? projectPath;

        return new ProjectSnapshot(
            ProjectPath: projectPath,
            ProjectDirectory: projectDirectory,
            Fingerprint: fingerprint,
            ComponentUsages: usages,
            RazorComponents: razorComponents,
            RazorPages: pages,
            HandlerBindings: bindings,
            ComponentApis: apis,
            RenderFragmentDefs: renderFragmentDefs,
            RenderFragmentUsages: renderFragmentUsages,
            CascadingProviders: cascadingProviders,
            CascadingConsumers: cascadingConsumers,
            AttributeBindings: attributeBindings,
            RenderModes: renderModes,
            NavLinkUsages: navLinkUsages,
            NavigateToCalls: navigateToCalls,
            AnchorHrefs: anchorHrefs,
            LoadErrors: ImmutableArray<string>.Empty,
            ParseErrors: ImmutableArray<string>.Empty);
    }

    private static Fingerprint ReadFingerprint(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, FingerprintEntry>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT path, mtime_ticks, size_bytes
            FROM {Tier2Schema.Tables.Fingerprint}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            var mtime = reader.GetInt64(1);
            var size = reader.GetInt64(2);
            builder[path] = new FingerprintEntry(mtime, size);
        }

        return builder.Count == 0 ? Fingerprint.Empty : new Fingerprint(builder.ToImmutable());
    }

    private static ImmutableArray<RazorComponentRow> ReadRazorComponents(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<RazorComponentRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT file_path, component_full_name, code_behind_file, stylesheet_file, resolved, accessibility
            FROM {Tier2Schema.Tables.RazorComponent}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var filePath = reader.GetString(0);
            var fqn = reader.IsDBNull(1) ? null : reader.GetString(1);
            var codeBehind = reader.IsDBNull(2) ? null : reader.GetString(2);
            var stylesheet = reader.IsDBNull(3) ? null : reader.GetString(3);
            var resolved = reader.GetInt64(4) != 0;
            var accessibility = reader.IsDBNull(5) ? "internal" : reader.GetString(5);
            var shortName = Path.GetFileNameWithoutExtension(filePath);

            builder.Add(new RazorComponentRow(
                File: filePath,
                ComponentName: shortName,
                ComponentFullName: fqn,
                IsPage: false,
                Resolved: resolved,
                Reason: null,
                CodeBehindFile: codeBehind,
                StylesheetFile: stylesheet,
                Accessibility: accessibility));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<ComponentUsageRow> ReadComponentUsages(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<ComponentUsageRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT source_file, line, column, component_name, component_full_name, resolved
            FROM {Tier2Schema.Tables.ComponentUsage}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var file = reader.GetString(0);
            var line = (int)reader.GetInt64(1);
            var col = (int)reader.GetInt64(2);
            var name = reader.GetString(3);
            var fqnRaw = reader.GetString(4);
            var fqn = string.IsNullOrEmpty(fqnRaw) ? null : fqnRaw;
            var resolved = reader.GetInt64(5) != 0;

            builder.Add(new ComponentUsageRow(
                ComponentName: name,
                ComponentFullName: fqn,
                File: file,
                Line: line,
                Column: col,
                Resolved: resolved,
                Reason: null));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<RazorPageRow> ReadPages(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<RazorPageRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT route, component_full_name, decl_file, decl_line
            FROM {Tier2Schema.Tables.Page}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var route = reader.GetString(0);
            var fqnRaw = reader.GetString(1);
            var fqn = string.IsNullOrEmpty(fqnRaw) ? null : fqnRaw;
            var file = reader.GetString(2);
            var declLine = (int)reader.GetInt64(3);
            var shortName = Path.GetFileNameWithoutExtension(file);

            builder.Add(new RazorPageRow(
                File: file,
                ComponentName: shortName,
                ComponentFullName: fqn,
                RouteTemplate: route,
                DeclLine: declLine,
                Resolved: true,
                Reason: null));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<HandlerBindingRow> ReadHandlerBindings(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<HandlerBindingRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT component_full_name, event_name, handler_method_full_name,
                   handler_decl_file, handler_decl_line, handler_decl_column, resolved_through_base
            FROM {Tier2Schema.Tables.HandlerBinding}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var containing = reader.GetString(0);
            var evt = reader.GetString(1);
            var handlerFqnRaw = reader.GetString(2);
            var handlerFqn = string.IsNullOrEmpty(handlerFqnRaw) ? null : handlerFqnRaw;
            var file = reader.GetString(3);
            var line = (int)reader.GetInt64(4);
            var col = (int)reader.GetInt64(5);
            var resolved = reader.GetInt64(6) != 0;

            builder.Add(new HandlerBindingRow(
                File: file,
                Line: line,
                Column: col,
                HandlerName: evt,
                HandlerFullName: handlerFqn,
                ContainingComponentName: containing,
                Resolved: resolved,
                Reason: null));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<ComponentApiRow> ReadComponentApis(
        SqliteConnection connection,
        long projectId,
        ImmutableArray<ComponentFragmentRow> renderFragmentDefs)
    {
        // WHY: pre-group the fragment-def rows by declaring component FQN so
        // the ComponentApiRow ctor can receive its Fragments bucket in O(1)
        // without re-scanning the full list per component.
        var fragmentsByComponent = new Dictionary<string, ImmutableArray<ComponentFragmentRow>.Builder>(StringComparer.Ordinal);
        if (!renderFragmentDefs.IsDefaultOrEmpty)
        {
            foreach (var def in renderFragmentDefs)
            {
                if (!fragmentsByComponent.TryGetValue(def.ComponentFullName, out var bucket))
                {
                    bucket = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
                    fragmentsByComponent[def.ComponentFullName] = bucket;
                }

                bucket.Add(def);
            }
        }

        var builder = ImmutableArray.CreateBuilder<ComponentApiRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT component_full_name, short_name, code_behind_file, stylesheet_file, sub_rows_json
            FROM {Tier2Schema.Tables.ComponentApi}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fqn = reader.GetString(0);
            var shortName = reader.GetString(1);
            var cb = reader.IsDBNull(2) ? null : reader.GetString(2);
            var css = reader.IsDBNull(3) ? null : reader.GetString(3);
            var json = reader.GetString(4);

            var payload = JsonSerializer.Deserialize<ComponentApiJsonPayload>(json, RowJsonOptions)
                ?? throw new JsonException($"Tier 2: empty sub_rows_json for {fqn}");

            // WHY: prefer the row-table derived fragment list (authoritative
            // after a round-trip) but fall through to the JSON payload when
            // the render_fragment_def table is empty — keeps older v2 caches
            // that stored the Fragments bucket only inside sub_rows_json
            // readable without a reindex.
            ImmutableArray<ComponentFragmentRow> fragments;
            if (fragmentsByComponent.TryGetValue(fqn, out var fromTable))
            {
                fragments = fromTable.ToImmutable();
            }
            else if (!payload.Fragments.IsDefault)
            {
                fragments = payload.Fragments;
            }
            else
            {
                fragments = ImmutableArray<ComponentFragmentRow>.Empty;
            }

            builder.Add(new ComponentApiRow(
                ComponentName: shortName,
                ComponentFullName: fqn,
                File: payload.File,
                Parameters: payload.Parameters.IsDefault ? ImmutableArray<ComponentApiRow.ComponentParameterRow>.Empty : payload.Parameters,
                Events: payload.Events.IsDefault ? ImmutableArray<ComponentApiRow.ComponentEventRow>.Empty : payload.Events,
                Injects: payload.Injects.IsDefault ? ImmutableArray<ComponentApiRow.ComponentInjectRow>.Empty : payload.Injects,
                Resolved: payload.Resolved,
                Reason: payload.Reason,
                CodeBehindFile: cb,
                StylesheetFile: css,
                CascadingParameters: payload.CascadingParameters.IsDefault ? ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow>.Empty : payload.CascadingParameters,
                Methods: payload.Methods.IsDefault ? ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty : payload.Methods,
                LifecycleOverrides: payload.LifecycleOverrides.IsDefault ? ImmutableArray<ComponentApiRow.ComponentMethodRow>.Empty : payload.LifecycleOverrides,
                Fields: payload.Fields.IsDefault ? ImmutableArray<ComponentApiRow.ComponentFieldRow>.Empty : payload.Fields,
                ClassAttributes: payload.ClassAttributes.IsDefault ? ImmutableArray<ClassAttributeRow>.Empty : payload.ClassAttributes,
                GenericConstraints: payload.GenericConstraints.IsDefault ? ImmutableArray<GenericConstraintRow>.Empty : payload.GenericConstraints,
                DocComment: payload.DocComment,
                Fragments: fragments));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<ComponentFragmentRow> ReadRenderFragmentDefs(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<ComponentFragmentRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT slot_name, component_fqn, is_non_generic, context_type, decl_file, resolved, reason
            FROM {Tier2Schema.Tables.RenderFragmentDef}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var slot = reader.GetString(0);
            var fqn = reader.GetString(1);
            var isNonGeneric = reader.GetInt64(2) != 0;
            var contextType = reader.IsDBNull(3) ? null : reader.GetString(3);
            var declFile = reader.IsDBNull(4) ? null : reader.GetString(4);
            var resolved = reader.GetInt64(5) != 0;
            var reason = reader.IsDBNull(6) ? null : reader.GetString(6);

            builder.Add(new ComponentFragmentRow(
                SlotName: slot,
                ComponentFullName: fqn,
                IsNonGeneric: isNonGeneric,
                ContextTypeName: contextType,
                DeclarationFile: declFile,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<RenderFragmentUsageRow> ReadRenderFragmentUsages(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<RenderFragmentUsageRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT parent_fqn, slot_name, is_non_generic, context_type, ctx_param_name,
                   usage_file, usage_line, usage_col, resolved, reason
            FROM {Tier2Schema.Tables.RenderFragmentUsage}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var parent = reader.GetString(0);
            var slot = reader.GetString(1);
            var isNonGeneric = reader.GetInt64(2) != 0;
            var contextType = reader.IsDBNull(3) ? null : reader.GetString(3);
            var ctxParam = reader.GetString(4);
            var file = reader.GetString(5);
            var line = (int)reader.GetInt64(6);
            var col = (int)reader.GetInt64(7);
            var resolved = reader.GetInt64(8) != 0;
            var reason = reader.IsDBNull(9) ? null : reader.GetString(9);

            builder.Add(new RenderFragmentUsageRow(
                ParentComponentFullName: parent,
                SlotName: slot,
                IsNonGeneric: isNonGeneric,
                ContextTypeName: contextType,
                ContextParameterName: ctxParam,
                UsageFile: file,
                UsageLine: line,
                UsageColumn: col,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<CascadingValueProviderRow> ReadCascadingProviders(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<CascadingValueProviderRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT provider_fqn, provider_file, provider_line, value_type_fqn,
                   cascade_name, is_fixed, resolved, reason
            FROM {Tier2Schema.Tables.CascadingProvider}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fqn = reader.GetString(0);
            var file = reader.GetString(1);
            var line = (int)reader.GetInt64(2);
            var valueType = reader.IsDBNull(3) ? null : reader.GetString(3);
            var name = reader.IsDBNull(4) ? null : reader.GetString(4);
            var isFixed = reader.GetInt64(5) != 0;
            var resolved = reader.GetInt64(6) != 0;
            var reason = reader.IsDBNull(7) ? null : reader.GetString(7);

            builder.Add(new CascadingValueProviderRow(
                ProviderComponentFullName: fqn,
                ProviderFile: file,
                ProviderLine: line,
                ValueTypeFullName: valueType,
                CascadeName: name,
                IsFixed: isFixed,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<CascadingValueConsumerRow> ReadCascadingConsumers(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<CascadingValueConsumerRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT consumer_fqn, property_name, property_type_fqn, cascade_name, is_nullable
            FROM {Tier2Schema.Tables.CascadingConsumer}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fqn = reader.GetString(0);
            var propName = reader.GetString(1);
            var propType = reader.GetString(2);
            var name = reader.IsDBNull(3) ? null : reader.GetString(3);
            var isNullable = reader.GetInt64(4) != 0;

            builder.Add(new CascadingValueConsumerRow(
                ConsumerComponentFullName: fqn,
                PropertyName: propName,
                PropertyTypeFullName: propType,
                CascadeName: name,
                IsNullable: isNullable));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<ComponentAttributeBindingRow> ReadAttributeBindings(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<ComponentAttributeBindingRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT parent_fqn, child_fqn, parameter_name, binding_kind,
                   value_expression, value_symbol_fqn, usage_file, usage_line, usage_col,
                   resolved, reason
            FROM {Tier2Schema.Tables.AttributeBinding}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var parent = reader.GetString(0);
            var child = reader.GetString(1);
            var paramName = reader.GetString(2);
            var kind = reader.GetString(3);
            var expression = reader.GetString(4);
            var valueSym = reader.IsDBNull(5) ? null : reader.GetString(5);
            var file = reader.GetString(6);
            var line = (int)reader.GetInt64(7);
            var col = (int)reader.GetInt64(8);
            var resolved = reader.GetInt64(9) != 0;
            var reason = reader.IsDBNull(10) ? null : reader.GetString(10);

            builder.Add(new ComponentAttributeBindingRow(
                ParentComponentFullName: parent,
                ChildComponentFullName: child,
                ParameterName: paramName,
                BindingKind: kind,
                ValueExpression: expression,
                ValueSymbolFullName: valueSym,
                UsageFile: file,
                UsageLine: line,
                UsageColumn: col,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<RenderModeRow> ReadRenderModes(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<RenderModeRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT component_fqn, declared_mode, usage_file, usage_line, usage_col,
                   resolved, reason
            FROM {Tier2Schema.Tables.RenderMode}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fqn = reader.GetString(0);
            var mode = reader.IsDBNull(1) ? null : reader.GetString(1);
            var file = reader.IsDBNull(2) ? null : reader.GetString(2);
            var line = (int)reader.GetInt64(3);
            var col = (int)reader.GetInt64(4);
            var resolved = reader.GetInt64(5) != 0;
            var reason = reader.IsDBNull(6) ? null : reader.GetString(6);

            builder.Add(new RenderModeRow(
                ComponentFullName: fqn,
                DeclaredMode: mode,
                UsageFile: file,
                UsageLine: line,
                UsageColumn: col,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<NavLinkUsageRow> ReadNavLinkUsages(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<NavLinkUsageRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT href, containing_fqn, usage_file, usage_line, resolved, reason, raw_expression
            FROM {Tier2Schema.Tables.NavLinkUsage}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var href = reader.GetString(0);
            var fqn = reader.GetString(1);
            var file = reader.GetString(2);
            var line = (int)reader.GetInt64(3);
            var resolved = reader.GetInt64(4) != 0;
            var reason = reader.IsDBNull(5) ? null : reader.GetString(5);
            var rawExpression = reader.IsDBNull(6) ? null : reader.GetString(6);

            builder.Add(new NavLinkUsageRow(
                Href: href,
                ContainingComponentFullName: fqn,
                UsageFile: file,
                UsageLine: line,
                Resolved: resolved,
                Reason: reason,
                RawExpression: rawExpression));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<NavigateToCallRow> ReadNavigateToCalls(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<NavigateToCallRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT target_path, containing_symbol_fqn, usage_file, usage_line, resolved, reason
            FROM {Tier2Schema.Tables.NavigateToCall}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            var fqn = reader.GetString(1);
            var file = reader.GetString(2);
            var line = (int)reader.GetInt64(3);
            var resolved = reader.GetInt64(4) != 0;
            var reason = reader.IsDBNull(5) ? null : reader.GetString(5);

            builder.Add(new NavigateToCallRow(
                TargetPath: path,
                ContainingSymbolFullName: fqn,
                UsageFile: file,
                UsageLine: line,
                Resolved: resolved,
                Reason: reason));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<AnchorHrefRow> ReadAnchorHrefs(SqliteConnection connection, long projectId)
    {
        var builder = ImmutableArray.CreateBuilder<AnchorHrefRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT href, containing_fqn, usage_file, usage_line
            FROM {Tier2Schema.Tables.AnchorHref}
            WHERE project_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var href = reader.GetString(0);
            var fqn = reader.GetString(1);
            var file = reader.GetString(2);
            var line = (int)reader.GetInt64(3);

            builder.Add(new AnchorHrefRow(
                Href: href,
                ContainingComponentFullName: fqn,
                UsageFile: file,
                UsageLine: line));
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// JSON payload shape for <c>component_api.sub_rows_json</c>. Holds every
    /// field of <see cref="ComponentApiRow"/> that is not already stored as a
    /// dedicated column so a single JSON blob round-trips the entire API
    /// surface without additional queries. Phase 2 buckets
    /// (<c>cascadingParameters</c>, <c>methods</c>, <c>lifecycleOverrides</c>,
    /// <c>fields</c>, <c>classAttributes</c>, <c>genericConstraints</c>,
    /// <c>docComment</c>) are appended as new properties; older v1 payloads
    /// missing them deserialise to <c>default</c> ImmutableArrays which the
    /// reader normalises back to <c>Empty</c>.
    /// </summary>
    private sealed record ComponentApiJsonPayload(
        string File,
        ImmutableArray<ComponentApiRow.ComponentParameterRow> Parameters,
        ImmutableArray<ComponentApiRow.ComponentEventRow> Events,
        ImmutableArray<ComponentApiRow.ComponentInjectRow> Injects,
        bool Resolved,
        string? Reason,
        ImmutableArray<ComponentApiRow.ComponentCascadingParameterRow> CascadingParameters,
        ImmutableArray<ComponentApiRow.ComponentMethodRow> Methods,
        ImmutableArray<ComponentApiRow.ComponentMethodRow> LifecycleOverrides,
        ImmutableArray<ComponentApiRow.ComponentFieldRow> Fields,
        ImmutableArray<ClassAttributeRow> ClassAttributes,
        ImmutableArray<GenericConstraintRow> GenericConstraints,
        DocCommentRow? DocComment,
        ImmutableArray<ComponentFragmentRow> Fragments);
}
