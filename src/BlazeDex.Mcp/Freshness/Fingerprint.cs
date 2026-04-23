using System.Collections.Generic;
using System.Collections.Immutable;

namespace BlazeDex.Mcp.Freshness;

/// <summary>
/// Stat-based freshness fingerprint for the index.
/// Captures the set of files the index depends on plus each file's
/// last-write-time-UTC and byte size. Any divergence on recompute
/// (add/remove/mtime/size) invalidates the index.
/// </summary>
/// <remarks>
/// Non-negotiable per CLAUDE.md: recomputed on EVERY tool call before
/// serving a cached row. Watchers are hints only — stat is authoritative.
/// </remarks>
public sealed record Fingerprint(ImmutableDictionary<string, FingerprintEntry> Entries)
{
    public static Fingerprint Empty { get; } = new(ImmutableDictionary<string, FingerprintEntry>.Empty);

    public int Count => Entries.Count;

    public bool Matches(Fingerprint other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Entries.Count != other.Entries.Count)
        {
            return false;
        }

        foreach (var kvp in Entries)
        {
            if (!other.Entries.TryGetValue(kvp.Key, out var otherEntry))
            {
                return false;
            }

            if (!kvp.Value.Equals(otherEntry))
            {
                return false;
            }
        }

        return true;
    }
}

public readonly record struct FingerprintEntry(long LastWriteTicksUtc, long Size);
