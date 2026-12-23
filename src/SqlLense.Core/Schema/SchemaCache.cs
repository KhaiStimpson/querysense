using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace SqlLense.Schema
{
    /// <summary>
    /// Process-wide cache of loaded schema snapshots. The file is stat'ed at most once per
    /// <see cref="RecheckInterval"/> and only re-read when its timestamp or size changes, so asking
    /// for the schema on every keystroke-triggered compilation is effectively free.
    /// </summary>
    public static class SchemaCache
    {
        public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(2);

        private static readonly ConcurrentDictionary<string, Entry> s_entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public static DatabaseSchema? TryGet(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            long now = Stopwatch.GetTimestamp();
            if (s_entries.TryGetValue(path!, out Entry? entry) &&
                now - entry.CheckedAt < RecheckInterval.TotalSeconds * Stopwatch.Frequency)
            {
                return entry.Schema;
            }

            long length;
            DateTime lastWrite;
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists)
                {
                    s_entries[path!] = new Entry(null, default, 0, now);
                    return null;
                }

                length = info.Length;
                lastWrite = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                s_entries[path!] = new Entry(null, default, 0, now);
                return null;
            }

            if (entry != null && entry.LastWrite == lastWrite && entry.Length == length)
            {
                s_entries[path!] = entry.WithCheckedAt(now);
                return entry.Schema;
            }

            DatabaseSchema? schema = null;
            try
            {
                schema = SchemaSnapshotSerializer.Load(path!);
            }
            catch (FormatException)
            {
                // Reading the same file again gives the same answer, so wait until it changes.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Most likely locked by another process. No timestamp, so the next check retries.
                lastWrite = default;
            }

            s_entries[path!] = new Entry(schema, lastWrite, length, now);
            return schema;
        }

        /// <summary>Forces the next <see cref="TryGet"/> to hit the file system.</summary>
        public static void Invalidate(string path) => s_entries.TryRemove(path, out _);

        private sealed class Entry
        {
            public Entry(DatabaseSchema? schema, DateTime lastWrite, long length, long checkedAt)
            {
                Schema = schema;
                LastWrite = lastWrite;
                Length = length;
                CheckedAt = checkedAt;
            }

            public DatabaseSchema? Schema { get; }

            public DateTime LastWrite { get; }

            public long Length { get; }

            public long CheckedAt { get; }

            public Entry WithCheckedAt(long checkedAt) => new Entry(Schema, LastWrite, Length, checkedAt);
        }
    }
}
