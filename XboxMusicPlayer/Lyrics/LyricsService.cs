using System;
using System.Threading;
using System.Threading.Tasks;
using Lanternfish.Player.Logic.Player;
using Lanternfish.Core;
using Lanternfish.Core.Library;
using Lanternfish.Core.Models;
using Lanternfish.Core.Sources;
using Lanternfish.Playback;
using Lanternfish.Player.Logic.Lyrics;

namespace Lanternfish.Lyrics
{
    internal enum LyricsLoadState
    {
        Idle,
        WaitingForStablePlayback,
        Loading,
        Available,
        NotFound,
        PausedForResources,
    }

    internal sealed class LyricsSnapshot
    {
        public LyricsSnapshot(string? trackId, LyricsLoadState state, LyricDocument? document, bool fromExternal = false)
        {
            TrackId = trackId;
            State = state;
            Document = document;
            FromExternal = fromExternal;
        }

        public string? TrackId { get; }
        public LyricsLoadState State { get; }
        public LyricDocument? Document { get; }
        internal bool FromExternal { get; }
    }

    /// <summary>
    /// App-owned latest-request-wins lyric scheduler. It waits five seconds for playback to
    /// settle, checks memory/disk before network, and cancels on track/queue/background
    /// changes. The P4 playback-resource audit found no independent warm-next seam beneath
    /// MediaPlaybackList, so prefetch is deliberately current-track-only until measurement
    /// can prove next-two safe without contending with audio preparation.
    /// </summary>
    internal sealed class LyricsService : IDisposable
    {
        private static readonly TimeSpan StablePlaybackDelay = TimeSpan.FromSeconds(5);

        private readonly PlaybackEngine _engine;
        private readonly MusicLibrary _library;
        private readonly LyricsCache _cache;
        private readonly LrcLibLyricsProvider _externalProvider;
        private readonly LatestLyricRequestGate _requestGate = new();
        private readonly object _stateLock = new();
        // Cancellation is not completion. Keep at most one lyric lookup in
        // flight across both providers, even if a retired provider is slow.
        private readonly SemaphoreSlim _lookupGate = new(1, 1);
        private string? _selectionSourceId;
        private WeakReference<LyricsSnapshot>? _suspended;
        private bool _restoreExternalCache;
        private CancellationTokenSource? _requestCancellation;
        private bool _isForeground = true;
        private bool _disposed;
        private volatile LyricsSnapshot _current = new(null, LyricsLoadState.Idle, null);

        // R5's per-track "already tried the external fallback" guard - see
        // NotifyLyricsSurfaceVisible. Reset alongside every other per-track request state in
        // ScheduleCurrent, so a track change (not merely toggling the overlay) is what allows a
        // second attempt.
        private string? _externalAttemptTrackId;

        public LyricsService(
            PlaybackEngine engine,
            MusicLibrary library,
            LyricsCache cache,
            LrcLibLyricsProvider externalProvider)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _library = library ?? throw new ArgumentNullException(nameof(library));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _externalProvider = externalProvider ?? throw new ArgumentNullException(nameof(externalProvider));
            _engine.CurrentTrackChanged += OnPlaybackSelectionChanged;
            _engine.QueueChanged += OnPlaybackSelectionChanged;
            ScheduleCurrent();
        }

        public LyricsSnapshot Current => _current;
        public event EventHandler? Changed;

        /// <summary>Raised only after a successful EXTERNAL (LRCLIB) fetch - the surprising case worth a toast, never a routine source-native hit.</summary>
        public event EventHandler? ExternalLyricsFetched;

        public void EnterBackground()
        {
            CancellationTokenSource? retired;
            lock (_stateLock)
            {
                if (_disposed || !_isForeground) return;
                _isForeground = false;
                retired = RetireLocked();
                if (_current.Document != null) _suspended = new WeakReference<LyricsSnapshot>(_current);
                _restoreExternalCache = _current.Document != null && _current.FromExternal;
                if (_current.TrackId != null)
                    _current = new LyricsSnapshot(_current.TrackId, LyricsLoadState.PausedForResources, null);
            }
            CancellationCleanup.CancelAndDispose(retired);
            _cache.TrimMemory();
        }

        public void LeaveBackground() => ScheduleCurrent(resuming: true);

        public void TrimMemoryAndCancel()
        {
            PausePending();
            _cache.TrimMemory();
        }

        public Task ClearCacheAsync(CancellationToken ct = default)
        {
            PausePending(clearResume: true);
            return _cache.ClearAsync(ct);
        }

        private void PausePending(bool clearResume = false)
        {
            CancellationTokenSource? retired;
            bool changed;
            lock (_stateLock)
            {
                if (_disposed) return;
                retired = RetireLocked();
                _suspended = null;
                if (clearResume) _restoreExternalCache = false;
                changed = _current.State == LyricsLoadState.WaitingForStablePlayback ||
                    _current.State == LyricsLoadState.Loading;
                if (changed) _current = new LyricsSnapshot(_current.TrackId, LyricsLoadState.PausedForResources, null);
            }
            CancellationCleanup.CancelAndDispose(retired);
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        private void OnPlaybackSelectionChanged(object? sender, EventArgs e) => ScheduleCurrent();

        /// <summary>
        /// R5's trigger site (glm-work.md §4.1): the LRCLIB fallback attempt is gated on the
        /// lyrics overlay actually becoming visible for the CURRENT track, never on the existing
        /// 5-second/every-track schedule that source-native lookups use. Call this exactly where
        /// <c>PlayerSurfaceState.LyricsVisible</c> flips false→true (<c>PlayerViewModel.Dispatch</c>).
        ///
        /// A no-op unless every one of these holds: the source-native lookup already finished
        /// AND came back negative (<see cref="LyricsLoadState.NotFound"/> - if it's still loading
        /// or already found something, there's nothing to fall back from); the currently playing
        /// track still matches what's published; this exact track hasn't already been attempted
        /// this session; and the Settings toggle is on. <see cref="LrcLibLyricsProvider"/> itself
        /// owns the network-reachability and rate/error handling, so a genuine miss (offline,
        /// LRCLIB down, no match) degrades silently - no toast, no error text, see
        /// <see cref="LoadAsync"/>.
        /// </summary>
        public void NotifyLyricsSurfaceVisible()
        {
            if (!ExternalLyricsSettings.Enabled) return;

            Track? track;
            CancellationToken token;
            long generation;
            lock (_stateLock)
            {
                if (_disposed || !_isForeground) return;
                if (_current.State != LyricsLoadState.NotFound) return;
                track = _engine.CurrentTrack;
                if (track == null || track.SourceId != _selectionSourceId || track.Id != _current.TrackId) return;
                if (string.Equals(_externalAttemptTrackId, track.Id, StringComparison.Ordinal)) return;
                if (_requestCancellation == null) return;

                _externalAttemptTrackId = track.Id;
                token = _requestCancellation.Token;

                // Reuses the same generation gate the source-native lookup already runs on -
                // a track/queue change still invalidates this attempt via RetireLocked, exactly
                // like it would for a still-in-flight source lookup.
                generation = _requestGate.Begin();
            }

            _ = LoadAsync(track, generation, token, external: true);
        }

        private void ScheduleCurrent(bool resuming = false)
        {
            Track? scheduled = null;
            bool restoreExternal = false;
            CancellationTokenSource? retired;
            CancellationToken token = default;
            long generation;
            lock (_stateLock)
            {
                if (_disposed) return;
                if (resuming) _isForeground = true;
                if (!_isForeground)
                {
                    // Even a warm result must not survive a hidden selection change.
                    _suspended = null;
                    _restoreExternalCache = false;
                    return;
                }
                retired = RetireLocked();
                _externalAttemptTrackId = null;
                var track = _engine.CurrentTrack;
                generation = _requestGate.Begin();
                if (track == null)
                    _current = new LyricsSnapshot(null, LyricsLoadState.Idle, null);
                else if (resuming && _selectionSourceId == track.SourceId && _suspended != null &&
                    _suspended.TryGetTarget(out var previous) && previous.TrackId == track.Id)
                {
                    // No native recheck is needed. It could overwrite valid
                    // online lyrics with a cached native miss after returning.
                    _current = previous;
                }
                else
                {
                    scheduled = track;
                    restoreExternal = resuming && _restoreExternalCache &&
                        _selectionSourceId == track.SourceId && _current.TrackId == track.Id;
                    _requestCancellation = new CancellationTokenSource();
                    token = _requestCancellation.Token;
                    _current = new LyricsSnapshot(track.Id, LyricsLoadState.WaitingForStablePlayback, null);
                }
                _selectionSourceId = track?.SourceId;
                _suspended = null;
                _restoreExternalCache = false;
            }

            // Cancel can invoke arbitrary callbacks synchronously.
            CancellationCleanup.CancelAndDispose(retired);
            if (!_requestGate.IsCurrent(generation)) return;
            Changed?.Invoke(this, EventArgs.Empty);
            if (scheduled != null && _requestGate.IsCurrent(generation))
                _ = LoadAsync(scheduled, generation, token, external: false, restoreExternal: restoreExternal);
        }

        private async Task LoadAsync(Track track, long generation, CancellationToken ct, bool external, bool restoreExternal = false)
        {
            LyricDocument? document = null;
            bool fetched = false;
            try
            {
                if (!external) await Task.Delay(StablePlaybackDelay, ct).ConfigureAwait(false);
                await _lookupGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!IsCurrent(track, generation)) return;
                    if (!external)
                    {
                        var plan = LyricRequestPolicy.BuildPrefetchPlan(_engine.Queue, _engine.CurrentIndex, allowNextTracks: false);
                        if (plan.Count == 0 || !SameTrack(plan[0], track)) return;
                    }
                    if (!PublishIfCurrent(track, generation, LyricsLoadState.Loading, null)) return;

                    if (restoreExternal && ExternalLyricsSettings.Enabled)
                    {
                        // Previously displayed online lyrics may have been collected.
                        // Restore only from the private cache; fresh external I/O
                        // still requires the usual explicit overlay trigger.
                        var restored = await ReadCacheAsync(track, _externalProvider, ct).ConfigureAwait(false);
                        if (!IsCurrent(track, generation)) return;
                        if (restored.Document != null)
                        {
                            PublishIfCurrent(track, generation, LyricsLoadState.Available, restored.Document, fromExternal: true);
                            return;
                        }
                    }

                    ILyricsSource? provider = external ? _externalProvider : _library.TryGetSource(track.SourceId) as ILyricsSource;
                    if (provider != null)
                    {
                        var id = provider.LyricsProviderId;
                        var version = provider.LyricsProviderVersion;
                        var cached = await ReadCacheAsync(track, provider, ct).ConfigureAwait(false);
                        if (!IsCurrent(track, generation)) return;
                        if (cached.IsHit) document = cached.Document;
                        else if (!external || ExternalLyricsSettings.Enabled)
                        {
                            document = await provider.GetLyricsAsync(track, ct).ConfigureAwait(false);
                            if (!IsCurrent(track, generation)) return;
                            if (document == null || document.Lines.Count == 0)
                            {
                                document = null;
                                await _cache.PutNegativeAsync(track, id, version, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                fetched = true;
                                await _cache.PutPositiveAsync(track, id, version, document, ct).ConfigureAwait(false);
                            }
                        }
                    }
                }
                finally { _lookupGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch
            {
                // A successful response is still useful if the cache write fails.
                if (!fetched) document = null;
            }

            var state = document == null ? LyricsLoadState.NotFound : LyricsLoadState.Available;
            if (PublishIfCurrent(track, generation, state, document, fromExternal: external) && external && fetched)
                ExternalLyricsFetched?.Invoke(this, EventArgs.Empty);
        }

        private async Task<LyricCacheLookup> ReadCacheAsync(Track track, ILyricsSource provider, CancellationToken ct)
        {
            try { return await _cache.TryGetAsync(track, provider.LyricsProviderId, provider.LyricsProviderVersion, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { return LyricCacheLookup.Miss; }
        }

        private bool IsCurrent(Track track, long generation)
            => _requestGate.IsCurrent(generation) && _engine.CurrentTrack is Track playing && SameTrack(playing, track);

        private bool PublishIfCurrent(Track track, long generation, LyricsLoadState state, LyricDocument? document, bool fromExternal = false)
        {
            lock (_stateLock)
            {
                if (_disposed || !_isForeground || !IsCurrent(track, generation)) return false;
                _current = new LyricsSnapshot(track.Id, state, document, fromExternal);
            }
            Changed?.Invoke(this, EventArgs.Empty);
            return IsCurrent(track, generation);
        }

        private CancellationTokenSource? RetireLocked()
        {
            _requestGate.Invalidate();
            var cancellation = _requestCancellation;
            _requestCancellation = null;
            return cancellation;
        }

        private static bool SameTrack(Track left, Track right)
            => string.Equals(left.SourceId, right.SourceId, StringComparison.Ordinal) &&
               string.Equals(left.Id, right.Id, StringComparison.Ordinal);

        public void Dispose()
        {
            CancellationTokenSource? retired;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                retired = RetireLocked();
                _current = new LyricsSnapshot(null, LyricsLoadState.Idle, null);
                _suspended = null;
                _restoreExternalCache = false;
            }
            CancellationCleanup.CancelAndDispose(retired);
            _engine.CurrentTrackChanged -= OnPlaybackSelectionChanged;
            _engine.QueueChanged -= OnPlaybackSelectionChanged;
            _cache.TrimMemory();
        }
    }
}
