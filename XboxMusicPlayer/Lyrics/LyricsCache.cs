using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Search;
using Windows.Storage.Streams;
using Lanternfish.Core.Models;
using Lanternfish.Player.Logic.Lyrics;

namespace Lanternfish.Lyrics
{
    internal sealed class LyricCacheLookup
    {
        private LyricCacheLookup(bool isHit, bool isNegative, LyricDocument? document)
        {
            IsHit = isHit;
            IsNegative = isNegative;
            Document = document;
        }

        public bool IsHit { get; }
        public bool IsNegative { get; }
        public LyricDocument? Document { get; }

        public static LyricCacheLookup Miss { get; } = new(false, false, null);
        public static LyricCacheLookup Positive(LyricDocument document) => new(true, false, document);
        public static LyricCacheLookup Negative() => new(true, true, null);
    }

    /// <summary>
    /// Rebuildable two-tier lyric cache. Files are reflection-free versioned JSON, written
    /// temp-then-replace, and bounded to 20 MB by last access. Negative entries expire after
    /// 24 hours so a server-side lyric added later is eventually discovered.
    /// </summary>
    internal sealed class LyricsCache
    {
        private const long DiskLimitBytes = 20L * 1024L * 1024L;
        private const int MemoryRecordLimit = 32;
        private const uint PageSize = 128;
        // Amortize eviction for small records near capacity without over-evicting
        // large records or issuing hundreds of extra deletes in one pass.
        private const long EvictionReserve = 128 * 1024;
        private const int MaxExtraDeletes = 32;
        private static readonly TimeSpan NegativeTtl = TimeSpan.FromHours(24);

        private readonly SemaphoreSlim _ioGate = new(1, 1);
        // Private folder: mutations are serialized by _ioGate. Charge the full
        // size of replacements unless the old size is already known. Missing
        // bytes from OS cache eviction only make this estimate conservative.
        private long? _diskBytesUpperBound;
        private readonly object _memoryLock = new();
        private int _memoryGeneration;
        private readonly Dictionary<string, LyricCacheRecord> _memory = new(StringComparer.Ordinal);

        public async Task<LyricCacheLookup> TryGetAsync(
            Track track,
            string providerId,
            string providerVersion,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int generation = Volatile.Read(ref _memoryGeneration);
            var key = BuildKey(track, providerId, providerVersion);
            lock (_memoryLock)
            {
                ct.ThrowIfCancellationRequested();
                if (_memory.TryGetValue(key, out var record))
                {
                    if (record.IsNegative && IsNegativeExpired(record)) _memory.Remove(key);
                    else
                    {
                        _memory[key] = new LyricCacheRecord(record.CreatedUtc, DateTimeOffset.UtcNow,
                            record.IsNegative, record.Document);
                        return record.IsNegative ? LyricCacheLookup.Negative() : LyricCacheLookup.Positive(record.Document!);
                    }
                }
            }

            await _ioGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var folder = await GetFolderAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var file = await TryGetFileAsync(folder, key + ".json", ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (file == null) return LyricCacheLookup.Miss;

                var bytes = await ReadBytesAsync(file, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!LyricCacheRecordCodec.TryRead(bytes, out var record) || record == null)
                {
                    await DeleteQuietlyAsync(file).ConfigureAwait(false);
                    return LyricCacheLookup.Miss;
                }

                if (record.IsNegative && IsNegativeExpired(record))
                {
                    await DeleteQuietlyAsync(file).ConfigureAwait(false);
                    return LyricCacheLookup.Miss;
                }

                var touched = new LyricCacheRecord(
                    record.CreatedUtc,
                    DateTimeOffset.UtcNow,
                    record.IsNegative,
                    record.Document);
                await WriteAtomicLockedAsync(folder, key, touched, ct, bytes.Length).ConfigureAwait(false);
                Remember(key, touched, generation, ct);
                if (_diskBytesUpperBound > DiskLimitBytes)
                    await EnforceDiskLimitLockedAsync(folder, ct).ConfigureAwait(false);
                return touched.IsNegative
                    ? LyricCacheLookup.Negative()
                    : LyricCacheLookup.Positive(touched.Document!);
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public Task PutPositiveAsync(
            Track track,
            string providerId,
            string providerVersion,
            LyricDocument document,
            CancellationToken ct)
            => PutAsync(track, providerId, providerVersion, false, document, ct);

        public Task PutNegativeAsync(
            Track track,
            string providerId,
            string providerVersion,
            CancellationToken ct)
            => PutAsync(track, providerId, providerVersion, true, null, ct);

        public void TrimMemory()
        {
            lock (_memoryLock)
            {
                _memoryGeneration++;
                _memory.Clear();
            }
        }

        public async Task ClearAsync(CancellationToken ct = default)
        {
            await _ioGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                TrimMemory();
                _diskBytesUpperBound = null;
                var folder = await GetFolderAsync(ct).ConfigureAwait(false);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var files = await folder.GetFilesAsync(CommonFileQuery.DefaultQuery, 0, PageSize).AsTask(ct).ConfigureAwait(false);
                    if (files.Count == 0) break;
                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        await file.DeleteAsync(StorageDeleteOption.PermanentDelete).AsTask(ct).ConfigureAwait(false);
                    }
                }
                ct.ThrowIfCancellationRequested();
                _diskBytesUpperBound = 0;
            }
            finally
            {
                _ioGate.Release();
            }
        }

        private async Task PutAsync(
            Track track,
            string providerId,
            string providerVersion,
            bool isNegative,
            LyricDocument? document,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int generation = Volatile.Read(ref _memoryGeneration);
            var key = BuildKey(track, providerId, providerVersion);
            var now = DateTimeOffset.UtcNow;
            var record = new LyricCacheRecord(now, now, isNegative, document);
            await _ioGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var folder = await GetFolderAsync(ct).ConfigureAwait(false);
                await WriteAtomicLockedAsync(folder, key, record, ct).ConfigureAwait(false);
                Remember(key, record, generation, ct);
                if (!_diskBytesUpperBound.HasValue || _diskBytesUpperBound > DiskLimitBytes)
                    await EnforceDiskLimitLockedAsync(folder, ct).ConfigureAwait(false);
            }
            finally
            {
                _ioGate.Release();
            }
        }

        private static string BuildKey(Track track, string providerId, string providerVersion)
        {
            var input = LyricCacheKeyInput.Construct(
                track.SourceId,
                track.Id,
                new LyricTrackMetadata(
                    track.Title,
                    track.Artist,
                    track.Album,
                    track.Duration > TimeSpan.Zero ? track.Duration : (TimeSpan?)null),
                providerId,
                providerVersion);
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            var builder = new StringBuilder(digest.Length * 2);
            foreach (var value in digest) builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        private static bool IsNegativeExpired(LyricCacheRecord record)
            => DateTimeOffset.UtcNow - record.CreatedUtc >= NegativeTtl;

        private static async Task<StorageFolder> GetFolderAsync(CancellationToken ct)
        {
            return await ApplicationData.Current.LocalCacheFolder.CreateFolderAsync(
                "Lyrics",
                CreationCollisionOption.OpenIfExists).AsTask(ct).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadBytesAsync(StorageFile file, CancellationToken ct)
        {
            var buffer = await FileIO.ReadBufferAsync(file).AsTask(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var bytes = new byte[checked((int)buffer.Length)];
            using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(bytes);
            return bytes;
        }

        private static async Task<StorageFile?> TryGetFileAsync(
            StorageFolder folder,
            string name,
            CancellationToken ct)
        {
            try
            {
                return await folder.GetFileAsync(name).AsTask(ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private async Task WriteAtomicLockedAsync(
            StorageFolder folder,
            string key,
            LyricCacheRecord record,
            CancellationToken ct,
            int replacedBytes = 0)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = LyricCacheRecordCodec.Write(record);
            var finalName = key + ".json";
            var temporaryName = key + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var temporary = await folder.CreateFileAsync(
                temporaryName,
                CreationCollisionOption.FailIfExists).AsTask(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await FileIO.WriteBytesAsync(temporary, bytes).AsTask(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var existing = await TryGetFileAsync(folder, finalName, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var before = _diskBytesUpperBound;
                _diskBytesUpperBound = null;
                if (existing != null)
                    await temporary.MoveAndReplaceAsync(existing).AsTask(ct).ConfigureAwait(false);
                else
                    await temporary.RenameAsync(finalName, NameCollisionOption.FailIfExists).AsTask(ct).ConfigureAwait(false);
                _diskBytesUpperBound = before + bytes.Length - (existing != null ? replacedBytes : 0);
            }
            catch
            {
                _diskBytesUpperBound = null;
                await DeleteQuietlyAsync(temporary).ConfigureAwait(false);
                throw;
            }
        }

        private async Task EnforceDiskLimitLockedAsync(StorageFolder folder, CancellationToken ct)
        {
            _diskBytesUpperBound = null;
            var entries = new List<DiskEntry>();
            long total = 0;
            uint offset = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var files = await folder.GetFilesAsync(CommonFileQuery.DefaultQuery, offset, PageSize).AsTask(ct).ConfigureAwait(false);
                if (files.Count == 0) break;
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = file.Name;
                    if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        // Successful removal shifts the next page to the left.
                        if (!await DeleteQuietlyAsync(file).ConfigureAwait(false)) offset++;
                        continue;
                    }
                    var properties = await file.GetBasicPropertiesAsync().AsTask(ct).ConfigureAwait(false);
                    var size = checked((long)properties.Size);
                    total = checked(total + size);
                    var lastAccess = properties.DateModified;
                    lock (_memoryLock)
                    {
                        if (_memory.TryGetValue(Path.GetFileNameWithoutExtension(name), out var record) &&
                            record.AccessedUtc > lastAccess) lastAccess = record.AccessedUtc;
                    }
                    entries.Add(new DiskEntry(name, size, lastAccess));
                    offset++;
                }
            }

            if (total > DiskLimitBytes)
            {
                entries.Sort((left, right) => left.LastModified.CompareTo(right.LastModified));
                int extraAttempts = 0;
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (total <= DiskLimitBytes)
                    {
                        if (extraAttempts++ >= MaxExtraDeletes ||
                            total - entry.Size < DiskLimitBytes - EvictionReserve) break;
                    }
                    var file = await TryGetFileAsync(folder, entry.Name, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (file != null && !await DeleteQuietlyAsync(file).ConfigureAwait(false)) continue;
                    total -= entry.Size;
                    lock (_memoryLock) _memory.Remove(Path.GetFileNameWithoutExtension(entry.Name));
                }
            }
            ct.ThrowIfCancellationRequested();
            _diskBytesUpperBound = total;
        }

        private void Remember(string key, LyricCacheRecord record, int generation, CancellationToken ct)
        {
            lock (_memoryLock)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != _memoryGeneration) return;
                if (_memory.Count >= MemoryRecordLimit && !_memory.ContainsKey(key))
                {
                    string? oldestKey = null;
                    DateTimeOffset oldest = DateTimeOffset.MaxValue;
                    foreach (var pair in _memory)
                    {
                        if (pair.Value.AccessedUtc >= oldest) continue;
                        oldest = pair.Value.AccessedUtc;
                        oldestKey = pair.Key;
                    }
                    if (oldestKey != null) _memory.Remove(oldestKey);
                }
                _memory[key] = record;
            }
        }

        private static async Task<bool> DeleteQuietlyAsync(IStorageItem item)
        {
            try
            {
                await item.DeleteAsync(StorageDeleteOption.PermanentDelete).AsTask().ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private readonly struct DiskEntry
        {
            public DiskEntry(string name, long size, DateTimeOffset lastModified)
            {
                Name = name;
                Size = size;
                LastModified = lastModified;
            }

            public string Name { get; }
            public long Size { get; }
            public DateTimeOffset LastModified { get; }
        }
    }
}
