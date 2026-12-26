# Lyrics resource lifetime and playback presentation

[PR #3](https://github.com/TheTriviali/lanternfish/pull/3) targets background playback. The preceding published draft is [d0c8bd7](https://github.com/wyatt9000/lanternfish/commit/d0c8bd7209fff8fcb07304ceb8f22b0f2557c847). The new application source is [fd6cd93](https://github.com/wyatt9000/lanternfish/commit/fd6cd9346894b78a8acd9e31eb2d904041fad8f9), tree `dde286ec51bcb7e4f00a5371932a0836e65da4c8`. The local tested source and fetched published tree match byte for byte. Subsequent HANDOFF changes are documentation only. Xbox One S process exit during gameplay is the reported symptom. The cause remains unconfirmed, and the project README lists Series S/X.

## Changes

- A private lyric cache maintains a conservative byte estimate under its existing I/O gate, until a cold write, budget crossing or failed/incomplete inventory requires a recount. An inventory uses pages of at most 128 files and transient name/size/timestamp entries. Replacement charges are conservative when the old size is unknown. Failed deletion does not count as freed capacity. Clear serializes with commits and reads bounded batches. A canceled or pre-trim operation cannot restore a memory record once its generation is retired. Existing key, JSON, TTL, 32-record memory limit and 20 MiB disk target are retained.
- At capacity the oldest entries may be evicted to leave at most 128 KiB of additional room, with at most 32 extra deletion attempts after crossing under the limit. This intentionally trades a small amount of cache coverage for fewer inventories. Larger entries are not removed solely for reserve. If the store refuses all needed deletes, the cache is best effort and will retry on later writes. A cold inventory still visits the directory, stores metadata for that pass and may be expensive. Native storage cancellation and paging during OS cache eviction require Windows verification.
- Both lyric providers share one asynchronous lookup slot. Selection changes invalidate the old result before canceling outside the state lock. A retiring provider must finish its awaited operation before the next enters. Checks before and after I/O suppress stale writes/publication and the stale-toast case. Read failures can fall through to the native provider. Write failures do not discard valid responses. Provider-native lookup retains the five-second delay and current-track-only policy. A fresh LRCLIB request still requires the explicit overlay edge, a native miss for the matching source and track, and the setting enabled.
- Background entry drops the strong current lyric reference. A quick return can reuse a still-live snapshot without a redundant native lookup. If collected, native lyrics reload through the usual path. For previously displayed online lyrics on the same unchanged selection, a cache-only restore is allowed after the stable delay. A missing online cache falls through to the native path, never unsolicited LRCLIB network access. Explicit cache clear and hidden selection changes invalidate this restore. Pressure can also discard the weak snapshot. The tradeoff is reloading/decode work on return after collection.
- Now Playing materializes lyric rows only for the visible Main overlay. Closing it or hiding the presentation drops the rows. The markup uses a non-focusable ItemsControl inside the non-hit-testable overlay, so clearing this particular collection does not reset a focusable list. Lyric following advances from the current index and restarts on a backward seek. Time labels format only when their independent displayed seconds change, retaining subsecond playhead precision. Generic comparisons avoid boxing. The app still needs a real XAML/controller render and scroll verification.

## Before/after

All new controls were executed against the preceding PR source and the candidate. The harness runs with .NET SDK 10.0.405 on Linux x64 and links the actual LyricsCache, LyricsService, PlayerViewModel, row types, Track and portable assemblies. It substitutes in-memory storage, providers, player, dispatcher and settings. The real HTTP provider is checked by managed reference compilation; the fake source does not exercise its HTTP API.

| Scenario | Previous | New |
| --- | ---: | ---: |
| Cache scenarios | 8/16 | 16/16 |
| Scheduler scenarios | 6/19 | 19/19 |
| Player scenarios | 5/6 | 6/6 |
| Existing portable Release tests | 290/290 | 290/290 |
| Existing source-linked scenarios | 75/75 | 75/75 |
| Managed C# reference checks | 6/6 | 6/6 |

In the new 41 cases, 22 regressions reproduce against the previous PR. The new source passed all 41. Three additional processes each passed all 19 scheduler and all six player cases. See the exact counts, source IDs, fixture output and warning comparison in [results.json](receipts/results.json).

| Fixture | Previous | New |
| --- | ---: | ---: |
| 50 distinct writes starting with 2,000 records, metadata reads | 101,275 | 2,001 |
| Same fixture, directory calls | 50 | 17 |
| Same fixture, largest page returned | 2,050 | 128 |
| Same fixture, managed bytes allocated | 19,844,704 | 938,048 |
| 50 writes starting with 4,096 records at capacity, metadata reads | 205,963 | 4,097 |
| Same saturated fixture, evicted records | 4 | 25 |
| Small-record eviction fixture, deletes | 3 | 35 |
| Slow retiring native lookup, simultaneous providers | 2 | 1 |
| Closed overlay, 2,000-line input, materialized rows | 2,000 | 0 |
| 2,400 moving ticks, managed bytes allocated | 336,000 | 148,800 |
| 2,400 paused ticks, managed bytes allocated | 249,600 | 0 |
| Time-label notifications across moving and paused ticks | 1,200 | 1,200 |

Allocation medians use nine runs after one warmup, with tiered compilation disabled, in a synchronous in-memory fixture. They count allocations on the test thread, including fake storage and setup within the measured calls. Reads/listings count simulated API operations. The 128-file page is a maximum returned by the fake API, not a count of all native handles. Native I/O, decoder buffers, rendering, networking, CLR/ILC differences, and other threads are excluded. Forced collection is used only in weak-reference tests. These measurements cannot predict real console memory or time below the background limit.

## Reproduction

Check out the before and published commits in separate worktrees. From this directory on the validation branch, run the following with SOURCE_ROOT set to one of those absolute worktree paths. Required SDK is 10.0.405. Use NuGet access or an existing compatible package cache.

```bash
set -eu
root="$(cd "$SOURCE_ROOT" && pwd)"
out="$(mktemp -d)"
dotnet build -m:1 -c Release lyrics-harness.csproj -p:SourceRoot="$root" -o "$out"
export DOTNET_TieredCompilation=0
harness="$out/lyrics-harness.dll"
for flag in "" --scheduler --player; do
  rc=0
  dotnet "$harness" $flag || rc=$?
  if [ "$(git -C "$root" rev-parse HEAD)" = d0c8bd7209fff8fcb07304ceb8f22b0f2557c847 ]; then
    test "$rc" = 1
  else
    test "$rc" = 0
  fi
done
dotnet "$harness" --measure
dotnet "$harness" --ticks
```

The full regression procedure is in [retention-followup](../retention-followup/README.md). Use its portable, catalog, USB, probe, view, playback, Browse, lifetime, managed-reference and trace checks with these source revisions. The historic performance numbers in that document are pinned to its named revisions. The old GitHub validation workflow runs a different application revision and cannot qualify this one.

## Remaining work, ordered by expected value

| Priority | Evidence required | Decision |
| --- | --- | --- |
| P0 | Native Windows Debug x64 and Release x64 SideloadOnly against the exact source; actual XAML, WinMD export, C++ and shader build, both ILC stages, package generation | Fix any compile or package errors before device comparisons. Existing managed reference checks use synthetic XAML fields. |
| P0 | Reproduce the retail exit on the original app on Xbox One S. Record app/package version, console OS, source, codec, queue length, game, elapsed time, transition behavior and cold/warm return. Compare a known compatible audio app under equivalent conditions where useful. | Distinguish application termination, suspension, media failure, game/system audio policy or compatibility. No root-cause conclusion from elapsed time alone. |
| P0 | Compare baseline and candidate with the same device/configuration. Capture actual memory usage, incoming limit, process identity, lifecycle and termination reason where available, and continuous audio across game launch and track changes. | Verify staying below the device's reported limit within the applicable window. Reject unexplained process exits or new gaps. No assumed memory saving based on managed allocations. |
| P0 | Retail-compatible deployment and a Release gameplay soak on Xbox One S, separately from Dev Mode and Debug. Validate supported Series S/X devices as well. | Do not infer Xbox One S support from the README or equate Dev Mode with retail gaming. |
| P1 | Windows/controller restoration tests (all visited catalog tabs, selected Songs, repeated hidden/return, artwork, renderer, timed/unsynced lyrics, offsets, previous/next, lyric scroll, rapid seek, USB hotplug, remote failover, shuffle/repeat, EQ, SMTC, gapless). | Preserve existing UX and playback. Confirm real data and UI/WinRT lifetimes. |
| P1 conditional | If actual memory grows with queue size or track advances, isolate native queue/item/decoder retention. | Test the native options below before considering changes to queue shape or audio preparation. |
| P2 conditional | If foreground/return profiles identify a large active catalog, visible lyric layout, repeated near-capacity inventory, or excessive decoded artwork, isolate that cost on a real device. | Optimize only a confirmed remaining bottleneck. |

### Diagnosis and test procedure

Microsoft's [background playback sample](https://learn.microsoft.com/en-us/samples/microsoft/windows-universal-samples/backgroundmediaplayback/) documents a representative 1024 MB to 128 MB Xbox transition and a two-second window to get under the new limit. The actual device-reported incoming limit is authoritative. The [UWP background audio guidance](https://learn.microsoft.com/en-us/windows/uwp/audio-video-camera/background-audio) requires the capability, SMTC integration and memory compliance. The application has that capability and enables MediaPlayer's automatic SMTC integration in code.

- Use a short queue (one track and 10 tracks), a realistic queue (100) and a stress queue (1,000+). Compare USB/local versus each supported remote backend using matching formats/settings where possible. Include remote network interruption, ordinary track advance, previous/next and repeat. Measure startup latency, transition gap, process uptime and memory after each transition. Repeat at least three times for each primary paired case. Start from the same selection, cache state and game. Compare the original upstream build and current draft, and use the preceding PR head to isolate the incremental lyrics change if necessary.
- On a developer-accessible compatible console, capture `[BackgroundMemory]` messages and process/device diagnostics. Capture actual resident and platform-reported usage before the game, at the incoming-limit event, after trimming, at the two-second deadline (where instrumentation allows), during sustained playback and after return. An immediate post-trim message may precede GC/native release. A stack trace, exit code, process diagnostic or suspension event is needed for confident classification. The prior diagnostics are Debug only (six managed calls versus zero in Release).
- Run retail gameplay separately without an attached debugger. If developer-mode instrumentation cannot coexist with the chosen retail game, do not combine the evidence or switch the user's console mode as a prerequisite. A listening/continuity test in retail can establish behavior even if memory telemetry is unavailable. Record evidence gaps. A compatible Store or authorized retail test distribution is needed for a true paired retail candidate run.
- Compare at least 30 minutes of sustained playback and repeated foreground returns, followed by a longer real gameplay soak of at least two hours with multiple track changes if primary cases pass. These are proposed acceptance tests, not observed runs.
- For Windows use the commands from AGENTS.md and the existing validation workflow's toolchain checks. Verify exact checkout and package identity, both ILC-stage log markers, and installed package location/version before trusting a launch. Preserve user data. Do not publish a Store build, change signing identity or uninstall an existing package merely to test. The earlier hosted probe had both runner jobs fail before build steps; no check is attached to this PR head.

### Native tuning only after measurement

The current PR deliberately preserves the full MediaPlaybackList and both audio effects, retains the existing SMTC, gapless policy and quality, and avoids a forced GC. Two platform knobs are worth controlled one-at-a-time experiments if the native memory data justify it.

- [MaxPlayedItemsToKeepOpen](https://learn.microsoft.com/en-us/uwp/api/windows.media.playback.mediaplaybacklist.maxplayeditemstokeepopen?view=winrt-26100) controls already played items retained open. Read the actual default on the test device, compare it with zero and one, and measure memory, back navigation latency and repeat/seek correctness.
- [MaxPrefetchTime](https://learn.microsoft.com/en-us/uwp/api/windows.media.playback.mediaplaybacklist.maxprefetchtime?view=winrt-26100) controls advance media retrieval. Reduce it only if measurements show prefetch is material and the experiment preserves remote startup, transitions and resilience. Avoid blanket queue truncation, decoder quality reduction or disabling audio effects.
- If the remaining issue is base process memory plus the selected large catalog or native queue, measure retained native and managed objects separately. Consider staged release of nonvisible selected-page projections or a windowed native playback queue only if the simpler measured tuning is insufficient. Those designs require controller focus, queue occurrence, shuffle/repeat, failover, SMTC and gapless regression tests.

Keep the PR draft until native build and real device gates are satisfied. The code-level engineering results increase confidence but cannot prove the reported exit has been eliminated.
