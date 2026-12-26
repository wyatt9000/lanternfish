using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Lanternfish.Core;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;
using Lanternfish.Lyrics;
using Lanternfish.Playback;
using Lanternfish.Player;
using Lanternfish.Player.Logic.Lyrics;
using Lanternfish.Player.Logic.Player;
using Windows.Storage;
using Windows.UI.Core;

internal static class Program
{
    private const long Limit = 20 * 1024 * 1024;
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Track Song(string id = "a", string source = "source") =>
        new() { Id = id, SourceId = source, Title = "Song " + id, Artist = "Artist" };
    private static LyricDocument Doc(int count = 1, bool unsynced = false) =>
        new("a", "fixture", "1", null, "Title", unsynced ? LyricTimingKind.Unsynced : LyricTimingKind.Line,
            Enumerable.Range(0, count).Select(i => new LyricLine(unsynced ? null : TimeSpan.FromSeconds(i), null, "fixture line " + i)));
    private static Task Put(LyricsCache cache, string id = "a", CancellationToken ct = default) =>
        cache.PutPositiveAsync(Song(id), "fixture", "1", Doc(), ct);
    private static Task<LyricCacheLookup> Get(LyricsCache cache, string id = "a", CancellationToken ct = default) =>
        cache.TryGetAsync(Song(id), "fixture", "1", ct);
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
    private static async Task Canceled(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("expected cancellation");
    }

    private static async Task MemoryDisk()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        await Put(cache);
        Require((await Get(cache)).IsHit && fs.Reads == 0, "memory hit");
        cache.TrimMemory();
        Require((await Get(cache)).IsHit && fs.Reads == 1, "disk hit");
        Require(!(await cache.TryGetAsync(Song("a", "other"), "fixture", "1", default)).IsHit, "source");
        Require(!(await cache.TryGetAsync(Song(), "fixture", "2", default)).IsHit, "version");
        await cache.ClearAsync();
        Require(fs.Files.Count == 0 && !(await Get(cache)).IsHit, "clear");
    }
    private static async Task NegativeExpiry()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        await cache.PutNegativeAsync(Song(), "fixture", "1", default);
        Require((await Get(cache)).IsNegative, "negative");
        cache.TrimMemory();
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        fs.Files.Values.Single().Bytes = LyricCacheRecordCodec.Write(new LyricCacheRecord(old, old, true, null));
        Require(!(await Get(cache)).IsHit && fs.Files.Count == 0, "expired");
    }
    private static async Task TrimDuringCommit()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        fs.BeforeCommit = () => { cache.TrimMemory(); return Task.CompletedTask; };
        await Put(cache);
        fs.BeforeCommit = null;
        Require((await Get(cache)).IsHit && fs.Reads == 1, "late write restored memory");
    }
    private static async Task ClearDuringCommit()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        var release = Signal<bool>();
        fs.BeforeCommit = () => release.Task;
        var writing = Put(cache);
        var clearing = cache.ClearAsync();
        Require(!clearing.IsCompleted, "clear overtook write");
        release.SetResult(true);
        await Task.WhenAll(writing, clearing);
        Require(fs.Files.Count == 0 && !(await Get(cache)).IsHit, "clear left stale memory");
    }
    private static async Task CancelHit()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        await Put(cache);
        await Canceled(Get(cache, ct: new CancellationToken(true)));
    }
    private static async Task CancelRead()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        using var ct = new CancellationTokenSource();
        await Put(cache);
        cache.TrimMemory();
        fs.BeforeRead = () => { ct.Cancel(); return Task.CompletedTask; };
        await Canceled(Get(cache, ct: ct.Token));
        Require(fs.Writes == 1, "canceled read wrote disk");
    }
    private static async Task CancelCommit()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        using var ct = new CancellationTokenSource();
        fs.BeforeCommit = () => { ct.Cancel(); return Task.CompletedTask; };
        await Canceled(Put(cache, ct: ct.Token));
        fs.Files.Clear();
        Require(!(await Get(cache)).IsHit, "late commit restored memory");
    }
    private static async Task BusyVictim()
    {
        var fs = ApplicationData.Reset();
        fs.Seed("busy.json", Limit / 2, 30).DenyDelete = true;
        fs.Seed("other.json", Limit / 2, 3);
        await Put(new LyricsCache());
        Require(fs.Files.ContainsKey("busy.json") && fs.Bytes <= Limit, "counted failed delete");
    }
    private static async Task CancelInventory()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        using var ct = new CancellationTokenSource();
        for (int i = 0; i < 300; i++) fs.Seed($"{i}.json", 100);
        fs.Seed("large.json", Limit, 40);
        fs.OnProperties = () => { if (fs.Properties == 12) ct.Cancel(); };
        await Canceled(Put(cache, ct: ct.Token));
        Require(fs.Properties == 12, "continued scanning");
        fs.OnProperties = null;
        await Put(cache, "b");
        Require(fs.Bytes <= Limit && !fs.Files.ContainsKey("large.json"), "trusted partial inventory");
    }
    private static async Task FailedCommit()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        fs.BeforeCommit = () => throw new IOException("move");
        try { await Put(cache); throw new Exception("expected error"); }
        catch (IOException) { }
        Require(fs.Files.Count == 0, "temporary file");
        fs.BeforeCommit = null;
        await Put(cache);
        Require(fs.Files.Count == 1 && (await Get(cache)).IsHit, "retry");
    }
    private static async Task LargeVictim()
    {
        var fs = ApplicationData.Reset();
        fs.Seed("tiny.json", 1024, 90);
        fs.Seed("large.json", Limit - 1024, 30);
        await Put(new LyricsCache());
        Require(!fs.Files.ContainsKey("tiny.json") && fs.Files.ContainsKey("large.json"), "over-eviction");
    }
    private static async Task TinyVictims()
    {
        var fs = ApplicationData.Reset();
        for (int i = 0; i < 2048; i++) fs.Seed($"{i}.json", 128, 90);
        fs.Seed("recent.json", Limit - 2048 * 128, 10);
        await Put(new LyricsCache());
        Console.WriteLine($"tiny_victims={fs.Deletes}");
        Require(fs.Bytes <= Limit && fs.Deletes <= 40 && fs.Files.ContainsKey("recent.json"), "extra deletes");
    }
    private static async Task CrowdedPages()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        for (int i = 0; i < 350; i++)
        {
            fs.Seed($"{i}.tmp", 200).DenyDelete = i == 127;
            fs.Seed($"{i}.json", 1024);
        }
        fs.Seed("old.json", Limit - 1024, 30);
        await Put(cache);
        Require(fs.Files.Count == 352 && fs.Properties == 352 && fs.Files.ContainsKey("127.tmp") &&
            !fs.Files.ContainsKey("old.json"), "pagination or eviction");
    }
    private static async Task FullCache()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        for (int i = 0; i < 4096; i++) fs.Seed($"prior-{i}.json", 5120);
        for (int i = 0; i < 50; i++)
        {
            await Put(cache, i.ToString());
            Require(fs.Bytes <= Limit && fs.Bytes >= Limit - 256 * 1024, "budget");
        }
        Console.WriteLine($"saturated_reads={fs.Properties} evicted={fs.Deletes} remaining={fs.Bytes}");
        Require(fs.Properties <= 8192 && fs.Files.Keys.Count(k => !k.StartsWith("prior-")) == 50, "repeated scan");
    }
    private static async Task BoundedInventory()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        for (int i = 0; i < 1100; i++) fs.Seed($"{i}.json", 100);
        for (int i = 0; i < 48; i++) fs.Seed($"{i}.tmp", 100);
        for (int i = 0; i < 15; i++) await Put(cache, i.ToString());
        Require(fs.Files.Count == 1115 && fs.Files.Keys.All(k => k.EndsWith(".json")), "sweep");
        Require(fs.Properties <= 1115 && fs.MaxPage <= 128, "repeated or unbounded search");
        await cache.ClearAsync();
        Require(fs.Files.Count == 0 && fs.MaxPage <= 128, "bounded clear");
    }
    private static async Task Replacement()
    {
        var fs = ApplicationData.Reset();
        var cache = new LyricsCache();
        await cache.PutNegativeAsync(Song(), "fixture", "1", default);
        await Put(cache);
        cache.TrimMemory();
        Require((await Get(cache)).Document != null && fs.Files.Count == 1, "replacement");
    }

    private sealed class Session : IDisposable
    {
        public readonly StorageFolder Disk = ApplicationData.Reset();
        public readonly MusicLibrary Library = new();
        public readonly PlaybackEngine Engine = new();
        public readonly LrcLibLyricsProvider External = new();
        public readonly LyricsCache Cache = new();
        public readonly LyricsService Service;
        public int Toasts;
        public Session()
        {
            ExternalLyricsSettings.Enabled = true;
            Service = new LyricsService(Engine, Library, Cache, External);
            Service.ExternalLyricsFetched += (_, _) => Interlocked.Increment(ref Toasts);
        }
        public void Dispose() => Service.Dispose();
        public async Task WaitFor(LyricsLoadState state)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            while (Service.Current.State != state) await Task.Delay(10, stop.Token);
        }
        public async Task Ready(LyricDocument? doc = null)
        {
            Library.Native.Resolve = (_, _) => Task.FromResult<LyricDocument?>(doc);
            Engine.Select(Song());
            await WaitFor(doc == null ? LyricsLoadState.NotFound : LyricsLoadState.Available);
        }
        public PlayerViewModel Player() => new(Engine, new PersonalLibraryService(), Service, new CoreDispatcher());
    }
    private static async Task StableDelay()
    {
        using var f = new Session();
        var timer = Stopwatch.StartNew();
        await f.Ready(Doc());
        Require(timer.ElapsedMilliseconds >= 4900 && f.Library.Native.Calls == 1 && f.External.Calls == 0, "delay");
    }
    private static async Task HiddenSchedule()
    {
        using var f = new Session();
        f.Engine.Select(Song());
        f.Service.EnterBackground();
        f.Engine.Select(Song("b"));
        f.Engine.Edit();
        await Task.Delay(5400);
        Require(f.Library.Native.Calls == 0 && f.Disk.Writes == 0, "hidden lookup");
    }
    private static async Task SourceDrains()
    {
        using var f = new Session();
        var start = Signal<bool>();
        var release = Signal<LyricDocument?>();
        int active = 0, max = 0;
        f.Library.Native.Resolve = async (track, _) =>
        {
            int count = Interlocked.Increment(ref active);
            max = Math.Max(max, count);
            try
            {
                if (track.Id == "a") { start.SetResult(true); return await release.Task; }
                return Doc();
            }
            finally { Interlocked.Decrement(ref active); }
        };
        f.Engine.Select(Song());
        await start.Task;
        f.Engine.Select(Song("b"));
        await Task.Delay(5500);
        release.SetResult(Doc());
        await f.WaitFor(LyricsLoadState.Available);
        Console.WriteLine($"max_native_providers={max} writes={f.Disk.Writes}");
        Require(max == 1 && f.Service.Current.TrackId == "b" && f.Disk.Writes == 1, "overlap");
    }
    private static async Task SourceIdentity()
    {
        using var f = new Session();
        await f.Ready();
        f.Engine.CurrentTrack = Song("a", "other");
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.External.Calls == 0, "crossed source identity");
    }
    private static async Task ExternalOptOut()
    {
        using var f = new Session();
        await f.Ready();
        ExternalLyricsSettings.Enabled = false;
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.External.Calls == 0, "disabled");
    }
    private static async Task ExternalOnce()
    {
        using var f = new Session();
        f.External.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Engine.Select(Song());
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.NotFound);
        Require(f.External.Calls == 0, "early fallback");
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.Available);
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.External.Calls == 1 && f.Toasts == 1, "fallback repeated");
    }
    private static async Task ReentrantToast()
    {
        using var f = new Session();
        await f.Ready();
        f.External.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Service.Changed += (_, _) =>
        {
            if (f.Service.Current.State == LyricsLoadState.Available) f.Service.EnterBackground();
        };
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.External.Calls == 1 && f.Toasts == 0, "toast after hide");
    }
    private static async Task RetireOutsideLock()
    {
        using var f = new Session();
        var start = Signal<bool>();
        var release = Signal<LyricDocument?>();
        bool acquired = false;
        f.Library.Native.Resolve = (_, ct) =>
        {
            ct.Register(() =>
            {
                var reentry = Task.Factory.StartNew(f.Engine.Edit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                acquired = reentry.Wait(TimeSpan.FromSeconds(2));
            });
            start.SetResult(true);
            return release.Task;
        };
        f.Engine.Select(Song());
        await start.Task;
        f.Service.EnterBackground();
        release.SetResult(null);
        Require(acquired, "cancellation under lock");
    }
    private static async Task NewSelection()
    {
        using var f = new Session();
        var start = Signal<bool>();
        var release = Signal<LyricDocument?>();
        f.Library.Native.Resolve = (_, ct) =>
        {
            ct.Register(() => f.Engine.Select(Song("b")));
            start.SetResult(true);
            return release.Task;
        };
        f.Engine.Select(Song());
        await start.Task;
        f.Service.TrimMemoryAndCancel();
        release.SetResult(null);
        Require(f.Service.Current.TrackId == "b" && f.Service.Current.State == LyricsLoadState.WaitingForStablePlayback, "overwrote selection");
    }
    private static async Task ClearPending()
    {
        using var f = new Session();
        f.Engine.Select(Song());
        await f.Service.ClearCacheAsync();
        Require(f.Service.Current.State != LyricsLoadState.WaitingForStablePlayback && f.Service.Current.State != LyricsLoadState.Loading, "stuck loading");
    }
    private static async Task CacheWriteFailure()
    {
        using var f = new Session();
        f.Disk.BeforeCommit = () => throw new IOException("read-only");
        f.Library.Native.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Engine.Select(Song());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        while (f.Service.Current.State != LyricsLoadState.Available && f.Service.Current.State != LyricsLoadState.NotFound)
            await Task.Delay(10, stop.Token);
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.Service.Current.Document != null && f.External.Calls == 0, "lost provider hit");
    }
    private static async Task CacheReadFailure()
    {
        using var f = new Session();
        await Put(f.Cache);
        f.Cache.TrimMemory();
        f.Disk.BeforeRead = () => throw new IOException("unreadable");
        f.Library.Native.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Engine.Select(Song());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        while (f.Service.Current.State != LyricsLoadState.Available && f.Service.Current.State != LyricsLoadState.NotFound)
            await Task.Delay(10, stop.Token);
        Require(f.Service.Current.Document != null && f.Library.Native.Calls == 1, "cache prevented provider lookup");
    }
    private static async Task PreventLateFetch()
    {
        using var f = new Session();
        await f.Cache.PutNegativeAsync(Song(), "external-fixture", "1", default);
        f.Cache.TrimMemory();
        f.Disk.Files.Values.Single().Bytes = new byte[] { 0 };
        await f.Ready();
        f.Disk.BeforeRead = () => { f.Service.EnterBackground(); return Task.CompletedTask; };
        f.Service.NotifyLyricsSurfaceVisible();
        Require(f.Disk.Reads == 1 && f.External.Calls == 0, "late external work");
    }
    private static async Task ExternalCacheHit()
    {
        using var f = new Session();
        await f.Cache.PutPositiveAsync(Song(), "external-fixture", "1", Doc(), default);
        await f.Ready();
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.Available);
        Require(f.External.Calls == 0 && f.Toasts == 0, "cached fallback");
    }
    private static async Task SwitchSourceOnResume()
    {
        using var f = new Session();
        await f.Ready(Doc());
        var previous = f.Service.Current;
        f.Service.EnterBackground();
        f.Engine.Select(Song("a", "other"));
        f.Service.LeaveBackground();
        Require(f.Service.Current.Document == null, "wrong source");
        GC.KeepAlive(previous);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Hide(Session f)
    {
        var graph = new WeakReference(f.Service.Current.Document!);
        f.Service.EnterBackground();
        return graph;
    }
    private static async Task HiddenGraph()
    {
        using var f = new Session();
        f.Library.Native.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc(2000));
        f.Engine.Select(Song());
        await f.WaitFor(LyricsLoadState.Available);
        var graph = Hide(f);
        await Task.Delay(100);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Require(!graph.IsAlive && f.Service.Current.Document == null, "hidden document rooted");
        f.Service.LeaveBackground();
        await f.WaitFor(LyricsLoadState.Available);
        Require(f.Service.Current.Document!.Lines.Count == 2000 && f.Disk.Reads == 1 && f.Library.Native.Calls == 1, "cold restore");
        GC.KeepAlive(f.Service);
    }
    private static async Task WarmReturn()
    {
        using var f = new Session();
        await f.Ready();
        f.External.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.Available);
        var previous = f.Service.Current;
        f.Service.EnterBackground();
        f.Service.LeaveBackground();
        await Task.Delay(5500);
        Require(f.Service.Current.Document == previous.Document && f.Disk.Reads == 0 && f.External.Calls == 1, "warm external snapshot");
        GC.KeepAlive(previous);
    }

    private static async Task ColdExternalReturn()
    {
        using var f = new Session();
        await f.Ready();
        f.External.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc(2000));
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.Available);
        var graph = Hide(f);
        f.Service.TrimMemoryAndCancel();
        await Task.Delay(100);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Require(!graph.IsAlive, "retained online document");
        f.Service.LeaveBackground();
        await f.WaitFor(LyricsLoadState.Available);
        Require(f.Service.Current.Document!.Lines.Count == 2000 && f.Disk.Reads == 1 &&
            f.Library.Native.Calls == 1 && f.External.Calls == 1 && f.Toasts == 1, "cold online restore");
        GC.KeepAlive(f.Service);
    }

    private static async Task ColdExternalEvicted()
    {
        using var f = new Session();
        await f.Ready();
        f.External.Resolve = (_, _) => Task.FromResult<LyricDocument?>(Doc());
        f.Service.NotifyLyricsSurfaceVisible();
        await f.WaitFor(LyricsLoadState.Available);
        f.Service.EnterBackground();
        f.Service.TrimMemoryAndCancel();
        // A cache eviction while hidden must not cause unsolicited network I/O.
        f.Disk.Files.Clear();
        f.Service.LeaveBackground();
        await f.WaitFor(LyricsLoadState.NotFound);
        Require(f.External.Calls == 1 && f.Toasts == 1 && f.Library.Native.Calls == 2, "unsolicited external lookup");
    }

    private static async Task Overlay()
    {
        using var f = new Session();
        await f.Ready(Doc(2000));
        using var vm = f.Player();
        Console.WriteLine($"closed_lyric_rows={vm.LyricLines.Count}");
        Require(vm.LyricLines.Count == 0, "closed rows");
        vm.Dispatch(PlayerSurfaceAction.ToggleLyricsVisible());
        Require(vm.LyricLines.Count == 2000 && vm.LyricsAreSynced, "open");
        vm.Dispatch(PlayerSurfaceAction.ToggleUiHidden());
        Require(vm.LyricLines.Count == 0, "hidden UI");
        vm.Dispatch(PlayerSurfaceAction.ToggleUiHidden());
        Require(vm.LyricLines.Count == 2000, "restore");
        vm.Dispatch(PlayerSurfaceAction.ToggleLyricsVisible());
        Require(!vm.HasLyricLines && vm.ActiveLyricLineIndex == -1, "close");
    }
    private static async Task SeekAndFollow()
    {
        using var f = new Session();
        await f.Ready(Doc(500));
        using var vm = f.Player();
        vm.Dispatch(PlayerSurfaceAction.ToggleLyricsVisible());
        var random = new Random(939);
        for (int i = 0; i < 500; i++)
        {
            var position = TimeSpan.FromMilliseconds(random.Next(0, 550000));
            f.Engine.NativePlayer.PlaybackSession.Position = position;
            vm.RefreshPlaybackSnapshot();
            int wanted = Math.Min(499, (int)position.TotalSeconds);
            Require(vm.ActiveLyricLineIndex == wanted && vm.LyricLines[wanted].IsActive &&
                vm.LyricLines.Count(r => r.IsActive) == 1, "seek");
        }
        vm.SuspendPresentation();
        Require(!vm.HasLyricLines, "suspend");
        vm.ResumePresentation();
        Require(vm.LyricLines.Count == 500 && vm.LyricLines[vm.ActiveLyricLineIndex].IsActive, "resume");
    }
    private static async Task Unsynced()
    {
        using var f = new Session();
        await f.Ready(Doc(5, true));
        using var vm = f.Player();
        vm.Dispatch(PlayerSurfaceAction.ToggleLyricsVisible());
        Require(!vm.LyricsAreSynced && vm.ActiveLyricLineIndex == -1 && vm.LyricLines.Count == 5, "plain");
    }
    private static async Task OffsetAndTies()
    {
        using var f = new Session();
        var lines = new[] { new LyricLine(null, null, "header"), new LyricLine(TimeSpan.Zero, null, "a"),
            new LyricLine(TimeSpan.Zero, null, "b"), new LyricLine(TimeSpan.FromSeconds(1), null, "   "),
            new LyricLine(TimeSpan.FromSeconds(2), null, "c") };
        await f.Ready(new LyricDocument("a", "fixture", "1", null, "Song", LyricTimingKind.Line,
            lines, providerOffset: TimeSpan.FromSeconds(1)));
        using var vm = f.Player();
        vm.Dispatch(PlayerSurfaceAction.ToggleLyricsVisible());
        Require(vm.LyricLines.Count == 4 && vm.ActiveLyricLineIndex == -1, "offset");
        foreach (var (time, index) in new[] { (1, 2), (2, 2), (3, 3), (2, 2), (0, -1) })
        {
            f.Engine.NativePlayer.PlaybackSession.Position = TimeSpan.FromSeconds(time);
            vm.RefreshPlaybackSnapshot();
            Require(vm.ActiveLyricLineIndex == index, "ties");
        }
    }
    private static Task FractionalProgress()
    {
        using var f = new Session();
        f.Engine.Select(Song());
        using var vm = f.Player();
        var media = f.Engine.NativePlayer.PlaybackSession;
        static string Format(TimeSpan ts) => $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
        foreach (var duration in new[] { 0, 100, 65250, 3600001, 0 })
        foreach (var position in new[] { -10, 0, 250, 999, 1000, 1499, 3599002, 4500000, 200 })
        {
            int clamped = Math.Max(0, duration == 0 ? position : Math.Min(duration, position));
            media.NaturalDuration = TimeSpan.FromMilliseconds(duration);
            media.Position = TimeSpan.FromMilliseconds(position);
            vm.RefreshPlaybackSnapshot();
            var t = TimeSpan.FromMilliseconds(clamped);
            Require(vm.Position == t && vm.ElapsedText == Format(t) && vm.RemainingText ==
                (duration > 0 ? "-" + Format(media.NaturalDuration - t) : string.Empty), "fractional time");
        }
        f.Engine.Select(null);
        Require(vm.ElapsedText == "0:00" && vm.RemainingText == string.Empty && !vm.CanSeek, "no track");
        return Task.CompletedTask;
    }
    private static Task HiddenTicks()
    {
        using var f = new Session();
        f.Engine.Select(Song());
        using var vm = f.Player();
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;
        AppForegroundState.IsForeground = false;
        f.Engine.NativePlayer.PlaybackSession.Position = TimeSpan.FromSeconds(19);
        for (int i = 0; i < 240; i++) vm.RefreshPlaybackSnapshot();
        Require(changes == 0 && vm.ElapsedText == "0:00", "hidden update");
        AppForegroundState.IsForeground = true;
        vm.ResumePresentation();
        Require(vm.ElapsedText == "0:19", "restore time");
        return Task.CompletedTask;
    }

    private static async Task MeasureCache()
    {
        for (int run = -1; run < 9; run++)
        {
            var fs = ApplicationData.Reset();
            var cache = new LyricsCache();
            for (int i = 0; i < 2000; i++) fs.Seed($"prior-{i}.json", 480);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
            {
                var write = Put(cache, i.ToString());
                Require(write.IsCompleted, "fixture became asynchronous");
                await write;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(fs.Files.Count == 2050 && fs.Moves == 50 && fs.Bytes < Limit, "invalid population");
            if (run >= 0) Console.WriteLine($"run={run} metadata_reads={fs.Properties} listings={fs.Pages} max_page={fs.MaxPage} allocated_bytes={bytes}");
        }
    }
    private static void MeasureTicks()
    {
        using var f = new Session();
        f.Engine.Select(Song());
        using var vm = f.Player();
        var media = f.Engine.NativePlayer.PlaybackSession;
        media.NaturalDuration = TimeSpan.FromSeconds(3600);
        int labels = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.ElapsedText) || e.PropertyName == nameof(vm.RemainingText)) labels++;
        };
        for (int run = -1; run < 9; run++)
        {
            media.Position = TimeSpan.Zero;
            vm.RefreshPlaybackSnapshot();
            labels = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int tick = 1; tick <= 2400; tick++)
            {
                media.Position = TimeSpan.FromMilliseconds(250 * tick);
                vm.RefreshPlaybackSnapshot();
            }
            long moving = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int tick = 1; tick <= 2400; tick++) vm.RefreshPlaybackSnapshot();
            long paused = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(labels == 1200 && vm.ElapsedText == "10:00" && vm.RemainingText == "-50:00", "label contract");
            if (run >= 0) Console.WriteLine($"run={run} moving_bytes={moving} paused_bytes={paused} labels={labels}");
        }
    }

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--measure")) { await MeasureCache(); return 0; }
        if (args.Contains("--ticks")) { MeasureTicks(); return 0; }
        var cases = new Func<Task>[] { MemoryDisk, NegativeExpiry, TrimDuringCommit, ClearDuringCommit, CancelHit,
            CancelRead, CancelCommit, BusyVictim, CancelInventory, FailedCommit, LargeVictim, TinyVictims,
            CrowdedPages, FullCache, BoundedInventory, Replacement };
        if (args.Contains("--scheduler")) cases = new Func<Task>[] { StableDelay, HiddenSchedule, SourceDrains, SourceIdentity,
            ExternalOptOut, ExternalOnce, ReentrantToast, RetireOutsideLock, NewSelection, ClearPending, CacheWriteFailure,
            CacheReadFailure, PreventLateFetch, ExternalCacheHit, SwitchSourceOnResume, HiddenGraph, WarmReturn, ColdExternalReturn, ColdExternalEvicted };
        if (args.Contains("--player")) cases = new Func<Task>[] { Overlay, SeekAndFollow, Unsynced, OffsetAndTies, FractionalProgress, HiddenTicks };
        var outcomes = await Task.WhenAll(cases.Select(async test =>
        {
            try { await test().WaitAsync(TimeSpan.FromSeconds(32)); return "PASS " + test.Method.Name; }
            catch (Exception e) { return "FAIL " + test.Method.Name + " " + e.Message; }
        }));
        foreach (var outcome in outcomes) Console.WriteLine(outcome);
        int passed = outcomes.Count(x => x.StartsWith("PASS "));
        Console.WriteLine($"{passed}/{outcomes.Length} passed");
        return passed == outcomes.Length ? 0 : 1;
    }
}
