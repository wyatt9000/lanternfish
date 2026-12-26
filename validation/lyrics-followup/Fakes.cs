using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lanternfish.Core.Models;
using Lanternfish.Player.Logic.Lyrics;
using Windows.Storage.Search;

// Completed Task operations, with injectable failures and late completions.
// These deliberately do not implement WinRT cancellation, native buffers or UI.
namespace Windows.Storage.Search { public enum CommonFileQuery { DefaultQuery } }
namespace Windows.Storage.Streams
{
    internal sealed class Buffer
    {
        public readonly byte[] Bytes;
        public uint Length => (uint)Bytes.Length;
        public Buffer(byte[] bytes) => Bytes = bytes;
    }
    internal sealed class DataReader : IDisposable
    {
        private readonly Buffer _buffer;
        private DataReader(Buffer buffer) => _buffer = buffer;
        public static DataReader FromBuffer(Buffer buffer) => new(buffer);
        public void ReadBytes(byte[] target) => _buffer.Bytes.CopyTo(target, 0);
        public void Dispose() { }
    }
}
namespace Windows.Storage
{
    internal enum StorageDeleteOption { PermanentDelete }
    internal enum CreationCollisionOption { FailIfExists, OpenIfExists }
    internal enum NameCollisionOption { FailIfExists }
    internal static class Extensions
    {
        public static Task AsTask(this Task task, CancellationToken ct = default) => task;
        public static Task<T> AsTask<T>(this Task<T> task, CancellationToken ct = default) => task;
    }
    internal interface IStorageItem { Task DeleteAsync(StorageDeleteOption option); }
    internal sealed class ApplicationData
    {
        private static readonly AsyncLocal<ApplicationData?> Instance = new();
        public static ApplicationData Current => Instance.Value ??= new();
        public StorageFolder LocalCacheFolder { get; } = new();
        public static StorageFolder Reset()
        {
            Instance.Value = new();
            return Current.LocalCacheFolder;
        }
    }
    internal sealed class StorageFolder
    {
        public readonly Dictionary<string, StorageFile> Files = new(StringComparer.Ordinal);
        public int Pages, MaxPage, Properties, Reads, Writes, Moves, Deletes;
        public Func<Task>? BeforeCommit, BeforeRead;
        public Action? OnProperties;
        public bool FailNextProperties;
        public long Bytes => Files.Values.Sum(f => (long)f.Size);
        public StorageFile Seed(string name, ulong size, int age = 10)
        {
            var file = new StorageFile(this, name) { Size = size, DateModified = DateTimeOffset.UtcNow.AddDays(-age) };
            Files.Add(name, file);
            return file;
        }
        public Task<StorageFolder> CreateFolderAsync(string name, CreationCollisionOption options) => Task.FromResult(this);
        public Task<StorageFile> CreateFileAsync(string name, CreationCollisionOption options) => Task.FromResult(Seed(name, 0, 0));
        public Task<StorageFile> GetFileAsync(string name) => Files.TryGetValue(name, out var file)
            ? Task.FromResult(file) : Task.FromException<StorageFile>(new FileNotFoundException(name));
        public Task<IReadOnlyList<StorageFile>> GetFilesAsync() => GetFilesAsync(CommonFileQuery.DefaultQuery, 0, int.MaxValue);
        public Task<IReadOnlyList<StorageFile>> GetFilesAsync(CommonFileQuery query, uint offset, uint count)
        {
            Pages++;
            var files = Files.Values.Skip((int)offset).Take((int)count).ToList();
            MaxPage = Math.Max(files.Count, MaxPage);
            return Task.FromResult<IReadOnlyList<StorageFile>>(files);
        }
    }
    internal sealed class StorageFile : IStorageItem
    {
        public StorageFolder Parent { get; }
        public string Name { get; private set; }
        public ulong Size;
        public byte[] Bytes = Array.Empty<byte>();
        public DateTimeOffset DateModified;
        public bool DenyDelete;
        public StorageFile(StorageFolder parent, string name) { Parent = parent; Name = name; }
        public Task<StorageFile> GetBasicPropertiesAsync()
        {
            Parent.Properties++;
            Parent.OnProperties?.Invoke();
            if (Parent.FailNextProperties)
            {
                Parent.FailNextProperties = false;
                throw new IOException("metadata");
            }
            return Task.FromResult(this);
        }
        public Task DeleteAsync(StorageDeleteOption option)
        {
            if (DenyDelete) throw new IOException("busy");
            Parent.Deletes++;
            Parent.Files.Remove(Name);
            return Task.CompletedTask;
        }
        public Task MoveAndReplaceAsync(StorageFile existing) => Commit(existing.Name);
        public Task RenameAsync(string name, NameCollisionOption options) => Commit(name);
        private async Task Commit(string name)
        {
            if (Parent.BeforeCommit != null) await Parent.BeforeCommit();
            Parent.Files.Remove(Name);
            Name = name;
            Parent.Files[name] = this;
            Parent.Moves++;
            DateModified = DateTimeOffset.UtcNow;
        }
    }
    internal static class FileIO
    {
        public static Task WriteBytesAsync(StorageFile file, byte[] bytes)
        {
            file.Parent.Writes++;
            file.Bytes = bytes;
            file.Size = (ulong)bytes.Length;
            return Task.CompletedTask;
        }
        public static async Task<Streams.Buffer> ReadBufferAsync(StorageFile file)
        {
            file.Parent.Reads++;
            if (file.Parent.BeforeRead != null) await file.Parent.BeforeRead();
            return new Streams.Buffer(file.Bytes);
        }
    }
}
namespace Lanternfish.Core
{
    public static class ExternalLyricsSettings
    {
        private static readonly AsyncLocal<bool> Disabled = new();
        public static bool Enabled { get => !Disabled.Value; set => Disabled.Value = !value; }
    }
}
namespace Lanternfish.Core.Sources
{
    internal interface ILyricsSource
    {
        string LyricsProviderId { get; }
        string LyricsProviderVersion { get; }
        Task<LyricDocument?> GetLyricsAsync(Track track, CancellationToken ct = default);
    }
    internal class Source : ILyricsSource
    {
        public Func<Track, CancellationToken, Task<LyricDocument?>> Resolve = (_, _) => Task.FromResult<LyricDocument?>(null);
        public int Calls;
        public virtual string LyricsProviderId => "fixture";
        public string LyricsProviderVersion => "1";
        public Task<LyricDocument?> GetLyricsAsync(Track track, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Resolve(track, ct);
        }
    }
}
namespace Lanternfish.Lyrics
{
    internal sealed class LrcLibLyricsProvider : Core.Sources.Source
    {
        public override string LyricsProviderId => "external-fixture";
    }
}
namespace Lanternfish.Core.Library
{
    internal sealed class MusicLibrary
    {
        public readonly Sources.Source Native = new();
        public object? TryGetSource(string id) => id == "none" ? null : Native;
    }
    internal sealed class PersonalLibraryService
    {
        public event EventHandler? Changed { add { } remove { } }
        public bool IsLiked(Personal.TrackReference reference) => false;
    }
}
namespace Lanternfish.Playback
{
    internal enum RepeatMode { Off, One, All }
    internal sealed class PlaybackErrorEventArgs : EventArgs
    {
        public Track? Track => null;
        public string? MediaFailure => null;
        public IReadOnlyList<Personal.TrackFailoverFailure> Failures => Array.Empty<Personal.TrackFailoverFailure>();
    }
    internal static class AppForegroundState
    {
        private static readonly AsyncLocal<bool> Hidden = new();
        public static bool IsForeground { get => !Hidden.Value; set => Hidden.Value = !value; }
    }
    internal sealed class PlaybackEngine
    {
        public readonly Windows.Media.Playback.MediaPlayer NativePlayer = new();
        public bool Shuffle => false;
        public RepeatMode Repeat => RepeatMode.Off;
        public event EventHandler? PlayModeChanged { add { } remove { } }
        public event EventHandler<PlaybackErrorEventArgs>? PlaybackError { add { } remove { } }
        public IReadOnlyList<Track> CandidatesAt(int index) => Queue;
        public Track? CurrentTrack { get; set; }
        public int CurrentIndex => CurrentTrack == null ? -1 : 0;
        public IReadOnlyList<Track> Queue => CurrentTrack == null ? Array.Empty<Track>() : new[] { CurrentTrack };
        public event EventHandler? CurrentTrackChanged;
        public event EventHandler? QueueChanged;
        public void Select(Track? track) { CurrentTrack = track; CurrentTrackChanged?.Invoke(this, EventArgs.Empty); }
        public void Edit() => QueueChanged?.Invoke(this, EventArgs.Empty);
    }
}
namespace Windows.Media.Playback
{
    internal enum MediaPlaybackState { Paused, Playing }
    internal class MediaPlayer
    {
        public double Volume { get; set; }
        public MediaPlaybackSession PlaybackSession { get; } = new();
        public event Action<MediaPlayer, object>? VolumeChanged { add { } remove { } }
    }
    internal class MediaPlaybackSession
    {
        public TimeSpan Position { get; set; }
        public TimeSpan NaturalDuration { get; set; }
        public MediaPlaybackState PlaybackState { get; set; }
        public event Action<MediaPlaybackSession, object>? PlaybackStateChanged { add { } remove { } }
    }
}
namespace Windows.UI.Core
{
    public enum CoreDispatcherPriority { Normal }
    internal sealed class CoreDispatcher
    {
        public bool HasThreadAccess => true;
        public Task RunAsync(CoreDispatcherPriority priority, Action action) { action(); return Task.CompletedTask; }
    }
}
