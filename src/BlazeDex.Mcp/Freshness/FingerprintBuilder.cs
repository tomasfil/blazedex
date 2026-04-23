using System.Collections.Immutable;

namespace BlazeDex.Mcp.Freshness;

/// <summary>
/// Walks a project directory and captures a <see cref="Fingerprint"/> over
/// every file the Blazor/Razor index depends on. Cheap enough to run on
/// every tool call (~50ms for ~500 files per PLAN.md).
/// </summary>
public static class FingerprintBuilder
{
    // WHY: these are the file kinds whose edits can change any row the indexer emits.
    // Missing one means silently-stale data. Err on the side of over-including.
    private static readonly string[] TrackedExtensions =
    [
        ".razor",
        ".cs",          // covers .razor.cs, .razor.g.cs, code-behind, plain .cs
        ".css",         // covers .razor.css
        ".csproj",
        ".props",
        ".targets",
        ".json",        // covers global.json, Directory.Packages.props siblings if present
    ];

    private static readonly string[] TrackedFilenames =
    [
        "_Imports.razor",
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
        "global.json",
    ];

    /// <summary>
    /// Scans <paramref name="projectDirectory"/> recursively and returns a
    /// fingerprint over all tracked files. Excludes <c>bin</c> and <c>obj</c>
    /// to avoid thrashing on every build output change.
    /// </summary>
    public static Fingerprint Build(string projectDirectory)
    {
        if (!Directory.Exists(projectDirectory))
        {
            return Fingerprint.Empty;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, FingerprintEntry>(StringComparer.OrdinalIgnoreCase);
        EnumerateDirectory(projectDirectory, builder);
        return new Fingerprint(builder.ToImmutable());
    }

    /// <summary>
    /// Scans every directory in <paramref name="projectDirectories"/> and
    /// returns a single merged fingerprint. Entries are keyed on absolute
    /// paths — overlapping directories (e.g. a project nested inside a
    /// solution directory) dedupe naturally by dictionary key.
    /// </summary>
    /// <remarks>
    /// Used by the multi-project load path (<c>BLAZEDEX_SOLUTION</c>).
    /// Callers MUST still satisfy the validate-every-call freshness rule:
    /// the returned fingerprint is compared against a fresh recompute over
    /// the same directory set on every tool call.
    /// </remarks>
    public static Fingerprint BuildMulti(IEnumerable<string> projectDirectories)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, FingerprintEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in projectDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                continue;
            }

            EnumerateDirectory(directory, builder);
        }

        return new Fingerprint(builder.ToImmutable());
    }

    private static void EnumerateDirectory(
        string directory,
        ImmutableDictionary<string, FingerprintEntry>.Builder builder)
    {
        foreach (var file in EnumerateFilesSafe(directory))
        {
            if (!IsTracked(file))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(file);
                if (!info.Exists)
                {
                    continue;
                }

                var entry = new FingerprintEntry(info.LastWriteTimeUtc.Ticks, info.Length);
                builder[info.FullName] = entry;
            }
            catch (IOException)
            {
                // WHY: a file can vanish between enumeration and stat; skip — next rebuild catches it.
            }
            catch (UnauthorizedAccessException)
            {
                // WHY: ACL denial on a single file must not kill the whole fingerprint.
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // symlinks/junctions are unreliable
        };

        IEnumerable<string> enumeration;
        try
        {
            enumeration = Directory.EnumerateFiles(root, "*", options);
        }
        catch (DirectoryNotFoundException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in enumeration)
        {
            if (ShouldSkipPath(file))
            {
                continue;
            }

            yield return file;
        }
    }

    private static bool ShouldSkipPath(string path)
    {
        // WHY: bin/obj churn on every build → constant false-positive invalidation.
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTracked(string path)
    {
        var fileName = Path.GetFileName(path);
        foreach (var tracked in TrackedFilenames)
        {
            if (fileName.Equals(tracked, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var ext = Path.GetExtension(path);
        foreach (var tracked in TrackedExtensions)
        {
            if (ext.Equals(tracked, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
