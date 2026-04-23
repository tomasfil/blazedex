using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BlazeDex.Mcp.Freshness;
using BlazeDex.Mcp.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BlazeDex.Mcp.Services;

/// <summary>
/// Tier 2 on-disk SQLite cache — cold-start warm-load path only for task 07.
/// Opens (or creates) the solution-scoped database under
/// <c>%LOCALAPPDATA%\BlazeDex\cache\{hash}.db</c>, applies schema v1, verifies
/// version metadata, and loads <c>meta</c> + <c>project</c> + <c>fingerprint</c>
/// rows into a <see cref="Tier2Snapshot"/>.
/// </summary>
/// <remarks>
/// <para>
/// Task 07 scope: OPEN only. Row tables are created (idempotent DDL) but not
/// read — task 08 wires those reads plus the write-back after a cold build.
/// </para>
/// <para>
/// Non-negotiable: Tier 2 is a pure cold-start optimisation. Any failure path
/// (corrupt DB, version mismatch, disk full, permission denied) is swallowed
/// and logged to stderr via <see cref="ILogger"/>; the process degrades to
/// Tier 1-only for the session and keeps serving. Tool calls NEVER block on
/// cache failures.
/// </para>
/// <para>
/// Freshness discipline is unchanged: <see cref="Tier2Snapshot.ProjectFingerprints"/>
/// is handed back to <see cref="IndexService"/> which still runs the stat
/// check on every tool call before trusting any cached row. Tier 2 adds a
/// persistence layer, not a trust layer.
/// </para>
/// </remarks>
public sealed partial class Tier2Cache
{
    private const string CacheSubdirectory = "BlazeDex";
    private const string CacheFolderName = "cache";
    private const string CacheFileExtension = ".db";
    private const int SolutionHashLength = 16;

    private readonly ILogger<Tier2Cache> _logger;
    private readonly string _runtimeRoslynVersion;
    private readonly string _runtimeBlazeDexVersion;

    public Tier2Cache(ILogger<Tier2Cache> logger)
    {
        _logger = logger;
        _runtimeRoslynVersion = typeof(Microsoft.CodeAnalysis.Workspace).Assembly
            .GetName().Version?.ToString() ?? "unknown";
        _runtimeBlazeDexVersion = typeof(Tier2Cache).Assembly
            .GetName().Version?.ToString() ?? "unknown";
    }

    /// <summary>
    /// Computes the absolute path of the SQLite cache file for a solution
    /// or single-project target. Creates the parent directory on demand.
    /// Returns <see langword="null"/> only when <c>%LOCALAPPDATA%</c> is
    /// unresolvable or the target path is empty — both are treated as
    /// "Tier 2 disabled for this session", never as an error.
    /// </summary>
    public string? ResolveDatabasePath(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return null;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            _logger.LogWarning("LOCALAPPDATA unresolved; Tier 2 cache disabled for this session");
            return null;
        }

        var hash = ComputeSolutionHash(targetPath);
        var cacheDirectory = Path.Combine(localAppData, CacheSubdirectory, CacheFolderName);

        try
        {
            Directory.CreateDirectory(cacheDirectory);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Failed to create Tier 2 cache directory {Dir}", cacheDirectory);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Permission denied creating Tier 2 cache directory {Dir}", cacheDirectory);
            return null;
        }

        return Path.Combine(cacheDirectory, hash + CacheFileExtension);
    }

    /// <summary>
    /// Opens (or creates) the Tier 2 database, applies schema v1, validates
    /// version metadata, and loads the meta + project + fingerprint slice
    /// into a <see cref="Tier2Snapshot"/>. Returns <see langword="null"/>
    /// on any failure — never throws into the caller.
    /// </summary>
    /// <remarks>
    /// First-run behaviour: empty meta → schema DDL applied, user_version
    /// stamped, but no project/fingerprint rows. The returned snapshot has
    /// an empty <see cref="Tier2Snapshot.ProjectFingerprints"/> map and
    /// <see cref="IndexService"/> falls through to full cold build.
    /// </remarks>
    public Tier2Snapshot? TryLoadMeta(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            return LoadMetaCore(databasePath, stopwatch);
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Tier 2 SQLite error opening {Db} — deleting + degrading to Tier 1", databasePath);
            DeleteCorruptDatabase(databasePath);
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Tier 2 I/O error opening {Db} — degrading to Tier 1", databasePath);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Tier 2 permission denied opening {Db} — degrading to Tier 1", databasePath);
            return null;
        }
    }

    private Tier2Snapshot? LoadMetaCore(string databasePath, Stopwatch stopwatch)
    {
        var connectionString = $"Data Source={databasePath};Mode=ReadWriteCreate;Pooling=False;";
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        ApplyPragmas(connection);
        ApplySchema(connection);

        if (!VerifyUserVersion(connection))
        {
            connection.Close();
            return RecreateEmpty(databasePath, "user_version mismatch", stopwatch);
        }

        if (!VerifyRuntimeVersions(connection))
        {
            connection.Close();
            return RecreateEmpty(databasePath, "roslyn/blazedex version mismatch", stopwatch);
        }

        var projectIdToPath = LoadProjectRows(connection);
        var projectFingerprints = LoadFingerprintRows(connection, projectIdToPath);

        stopwatch.Stop();
        _logger.LogInformation(
            "Tier 2 loaded {ProjectCount} projects, {FingerprintCount} fingerprint entries in {Elapsed}ms from {Db}",
            projectFingerprints.Count,
            projectFingerprints.Values.Sum(f => f.Count),
            stopwatch.ElapsedMilliseconds,
            databasePath);

        return new Tier2Snapshot(databasePath, stopwatch.Elapsed, projectFingerprints);
    }

    private void ApplyPragmas(SqliteConnection connection)
    {
        // WHY: PRAGMA journal_mode returns a resultset — must be read via
        // ExecuteScalar, and we warn (not fail) if the flip didn't land.
        // WAL may be refused on network filesystems; Tier 2 degrades cleanly
        // in that case rather than blocking startup.
        using (var walCmd = connection.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode=WAL;";
            var result = walCmd.ExecuteScalar() as string;
            if (!string.Equals(result, "wal", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "SQLite journal_mode flip returned {Result}, expected 'wal' — Tier 2 writes may not be crash-safe",
                    result);
            }
        }

        using var versionCmd = connection.CreateCommand();
        versionCmd.CommandText = $"PRAGMA user_version={Tier2Schema.SchemaVersion};";
        versionCmd.ExecuteNonQuery();
    }

    private static void ApplySchema(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = Tier2Schema.CreateTablesSql;
        cmd.ExecuteNonQuery();
    }

    private static bool VerifyUserVersion(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = cmd.ExecuteScalar();
        if (result is long version)
        {
            return version == Tier2Schema.SchemaVersion;
        }

        return false;
    }

    private bool VerifyRuntimeVersions(SqliteConnection connection)
    {
        var meta = ReadMetaDictionary(connection);

        // WHY: first-run case — meta is empty on a just-created DB. Stamp the
        // current runtime values so the next process start round-trips cleanly.
        if (meta.Count == 0)
        {
            WriteMetaSeeds(connection);
            return true;
        }

        if (!meta.TryGetValue(Tier2Schema.MetaKeys.SchemaVersion, out var schemaText)
            || !int.TryParse(schemaText, out var schemaVersion)
            || schemaVersion != Tier2Schema.SchemaVersion)
        {
            return false;
        }

        if (!meta.TryGetValue(Tier2Schema.MetaKeys.RoslynVersion, out var roslynVersion)
            || !string.Equals(roslynVersion, _runtimeRoslynVersion, StringComparison.Ordinal))
        {
            return false;
        }

        if (!meta.TryGetValue(Tier2Schema.MetaKeys.BlazeDexVersion, out var blazeDexVersion)
            || !string.Equals(blazeDexVersion, _runtimeBlazeDexVersion, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static Dictionary<string, string> ReadMetaDictionary(SqliteConnection connection)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private void WriteMetaSeeds(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($key, $value);";
        var keyParam = cmd.CreateParameter();
        keyParam.ParameterName = "$key";
        cmd.Parameters.Add(keyParam);
        var valueParam = cmd.CreateParameter();
        valueParam.ParameterName = "$value";
        cmd.Parameters.Add(valueParam);

        WriteMeta(cmd, keyParam, valueParam, Tier2Schema.MetaKeys.SchemaVersion, Tier2Schema.SchemaVersion.ToString());
        WriteMeta(cmd, keyParam, valueParam, Tier2Schema.MetaKeys.RoslynVersion, _runtimeRoslynVersion);
        WriteMeta(cmd, keyParam, valueParam, Tier2Schema.MetaKeys.BlazeDexVersion, _runtimeBlazeDexVersion);
        WriteMeta(cmd, keyParam, valueParam, Tier2Schema.MetaKeys.BuiltAt, DateTime.UtcNow.ToString("O"));

        tx.Commit();
    }

    private static void WriteMeta(SqliteCommand cmd, SqliteParameter keyParam, SqliteParameter valueParam, string key, string value)
    {
        keyParam.Value = key;
        valueParam.Value = value;
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<long, string> LoadProjectRows(SqliteConnection connection)
    {
        var result = new Dictionary<long, string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT project_id, csproj_path FROM project;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var projectId = reader.GetInt64(0);
            var csprojPath = reader.GetString(1);
            result[projectId] = csprojPath;
        }

        return result;
    }

    private static ImmutableDictionary<string, Fingerprint> LoadFingerprintRows(
        SqliteConnection connection,
        IReadOnlyDictionary<long, string> projectIdToPath)
    {
        if (projectIdToPath.Count == 0)
        {
            return ImmutableDictionary<string, Fingerprint>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase);
        }

        var perProject = new Dictionary<string, ImmutableDictionary<string, FingerprintEntry>.Builder>(
            StringComparer.OrdinalIgnoreCase);

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT project_id, path, mtime_ticks, size_bytes FROM fingerprint;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var projectId = reader.GetInt64(0);
            if (!projectIdToPath.TryGetValue(projectId, out var csprojPath))
            {
                continue;
            }

            if (!perProject.TryGetValue(csprojPath, out var builder))
            {
                builder = ImmutableDictionary.CreateBuilder<string, FingerprintEntry>(StringComparer.OrdinalIgnoreCase);
                perProject[csprojPath] = builder;
            }

            var path = reader.GetString(1);
            var mtimeTicks = reader.GetInt64(2);
            var sizeBytes = reader.GetInt64(3);
            builder[path] = new FingerprintEntry(mtimeTicks, sizeBytes);
        }

        var resultBuilder = ImmutableDictionary.CreateBuilder<string, Fingerprint>(StringComparer.OrdinalIgnoreCase);
        foreach (var csprojPath in projectIdToPath.Values)
        {
            if (perProject.TryGetValue(csprojPath, out var builder))
            {
                resultBuilder[csprojPath] = new Fingerprint(builder.ToImmutable());
            }
            else
            {
                resultBuilder[csprojPath] = Fingerprint.Empty;
            }
        }

        return resultBuilder.ToImmutable();
    }

    private Tier2Snapshot? RecreateEmpty(string databasePath, string reason, Stopwatch stopwatch)
    {
        _logger.LogInformation("Tier 2 rebuild triggered: {Reason} — deleting {Db}", reason, databasePath);
        DeleteCorruptDatabase(databasePath);

        try
        {
            var connectionString = $"Data Source={databasePath};Mode=ReadWriteCreate;Pooling=False;";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            ApplyPragmas(connection);
            ApplySchema(connection);
            WriteMetaSeeds(connection);

            stopwatch.Stop();
            return new Tier2Snapshot(
                databasePath,
                stopwatch.Elapsed,
                ImmutableDictionary<string, Fingerprint>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase));
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Tier 2 recreate failed for {Db} — degrading to Tier 1", databasePath);
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Tier 2 recreate I/O error for {Db} — degrading to Tier 1", databasePath);
            return null;
        }
    }

    private void DeleteCorruptDatabase(string databasePath)
    {
        // WHY: WAL + SHM sidecar files must be removed too — leaving them
        // behind risks SQLite re-attaching them to a fresh DB with stale
        // transaction state.
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Tier 2 failed to delete {Path}", path);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "Tier 2 permission denied deleting {Path}", path);
            }
        }
    }

    private static string ComputeSolutionHash(string targetPath)
    {
        var normalized = Path.GetFullPath(targetPath).ToLowerInvariant();
        var bytes = Encoding.UTF8.GetBytes(normalized);
        // WHY: non-security fingerprint of the solution path. Collision
        // probability is irrelevant for a 16-char prefix used solely as a
        // per-solution cache filename; no cryptographic guarantees are
        // required. The .NET 10 analyzer default (CA5350) is suppressed
        // by this comment-as-justification per code-standards-csharp.md.
        var digest = SHA1.HashData(bytes);
        return Convert.ToHexString(digest)[..SolutionHashLength];
    }
}
