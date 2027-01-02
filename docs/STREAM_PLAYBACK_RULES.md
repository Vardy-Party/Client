# Stream Playback Rules

**STATUS:** Android, Windows, Linux, and Apple hosts execute `PlaybackSessionController` effects through `DelegatingMediaEngine` (`IMediaEngine`). OS players attach/stop/raise facts only.  
**AUDIENCE:** Developers and AI assistants working on MAUI stream handling (Android, Android TV, Windows, Linux/WSL)  
**RELATED:** [STREAM_HEALTH_PROTOCOL.md](STREAM_HEALTH_PROTOCOL.md)

### Implementation

| Type | Path | Role |
|------|------|------|
| `PlaybackPolicy` | `VardyParty.Playback/Domain/PlaybackPolicy.cs` | Pure rules (attach, navigate, revert, cache retry, decline) |
| `PlaybackSessionController` | `VardyParty.Playback/Domain/PlaybackSessionController.cs` | State machine: engine events → effects |
| `PlaybackCommand` | `VardyParty.Playback/Domain/PlaybackCommand.cs` | Collapses effect batches (remove+advance must not skip) |
| `IMediaEngine` | `VardyParty.Playback/Application/IMediaEngine.cs` | Slim OS contract (Attach/Stop/events/metrics only) |
| `DelegatingMediaEngine` | `VardyParty.Playback/Infrastructure/DelegatingMediaEngine.cs` | Host adapter: OS plugs attach/stop/metrics, raises facts |
| Effects / events | `PlaybackEffect.cs`, `MediaEngineEvent.cs` | Host executes effects; engine emits facts |
| `PlaybackCommandExecutor` | `VardyParty.Playback/Domain/PlaybackCommandExecutor.cs` | Interprets flags; every OS host uses this |
| `PlaybackPoolCommandActions` | `VardyParty.Playback/Domain/PlaybackPoolCommandActions.cs` | Pool clear/remove/retry/attach-current for **every** host; fresh URL accept uses `PlaybackPolicy.ShouldAcceptFreshM3U8` against session current URL |
| `IPlaylistReloadRecoveryStrategy` | `VardyParty.Playback/Domain/IPlaylistReloadRecoveryStrategy.cs` | Mid-play playlist recovery; default option 1 `RetrySameUrl` holds and retries the same URL. Selected via `GamesApi:PlaylistReloadStrategy`. |
| Android host | `Platforms/Android/NativeVideoActivity.Playback.cs` | ExoPlayer facts → same loop; pool via `PlaybackPoolCommandActions` |
| Windows host | `Platforms/Windows/WindowsVideoPlayerService.Playback.cs` | WinUI facts → same loop; pool via `PlaybackPoolCommandActions` |
| Linux host | `VardyParty.Linux/Services/LinuxVideoPlayerService.cs` | LibVLC facts → same loop; software-frame compositing into Avalonia Image so chrome overlays video; without that surface nothing is played and the viewer is told (the standalone libvlc window is only the `-p:EmbeddedLinuxVideo=false` build) |
| iOS host | `Platforms/iOS/IOSVideoPlayerService.cs` | AVPlayer asset; session/executor/pool in `AppleVideoPlayerServiceBase` (`#if IOS \|\| MACCATALYST`, namespace `VardyParty`) |
| MacCatalyst host | `Platforms/MacCatalyst/MacCatalystVideoPlayerService.cs` | AVPlayer asset; same shared Apple base |
| Tests | `tests/VardyParty.Playback.Tests/Playback*.cs`, `FakeMediaEnginePlaybackTests.cs`, `StreamMetricsWindowTests.cs`, `DelegatingMediaEngineTests.cs`, `PlaylistReloadRecoveryStrategyTests.cs`; orchestrator cache retry in `tests/VardyParty.Streaming.Tests/StreamResolutionOrchestratorTests.cs`; health identity/reporter and bitstream height probe in `tests/VardyParty.Streaming.Tests/`; Linux proxy mid-play retry in `tests/VardyParty.Linux.Tests/LinuxHlsLocalProxyTests.cs` | Policy + session + command collapse + fake `IMediaEngine` host loop + orchestrator cache retry + mid-play playlist strategy + SPS height probe + Windows decoded-size settler |

---

## Testing seam (OS vs Core)

Business recovery must stay under unit tests. OS decoder/chrome differences are large (ExoPlayer vs WinUI AdaptiveMediaSource, TV remote, request headers, Activity vs MediaPlayer). Those do **not** belong in domain unit-test projects.

**Do test via a common interface:**

```
ExoPlayer / WinUI / FakeMediaEngine  →  IMediaEngine (facts only)
                                         ↓
                              PlaybackSessionController
                                         ↓
                         host executes PlaybackCommand (pool, resolve, health)
```

`FakeMediaEnginePlaybackTests` is the OS-shaped business test: a fake engine implements `IMediaEngine`, a tiny host interprets `PlaybackCommand` the same way Android, Windows, Linux, and Apple do.

**Do not share one fat player interface** (`INativeVideoPlayerService` stays a launch/chrome contract: `PlayVideoAsync`, overlay, referer). Collapse OS recovery into `IMediaEngine` + session, not into a second policy class per platform.

Health reports key on the catalog/page URL via `StreamHealthIdentity.ResolveReportUrl` (ephemeral `.m3u8`/`.mpd` URLs are not the crowd identity). Cache→fresh retry is covered by `StreamResolutionOrchestratorTests`. The old Blazor `/player` single-URL path (`VideoPlayer.razor`) was deleted with the WebView UI.

---

## Goal

One set of business rules for stream **selection → start → survive → switch → recover**.  
OS code should only attach/detach media and surface metrics/errors. Shared domain owns decisions.

Today: selection/pre-play is shared; **runtime recovery is Playback** (`PlaybackSessionController`) on Android, Windows, Linux, and Apple. Hosts only attach/stop and raise engine facts.

---

## As-is architecture

```
HomeHostPage / LinuxHomePage
  └─ StreamResolutionOrchestrator          ← shared select / start / post-PlayVideoAsync failure
       ├─ StreamSelectionCoordinator
       ├─ StreamResolver + StreamHealthChecker
       ├─ StreamSwitchingService            ← healthy pool + index Rx
            └─ INativeVideoPlayerService.PlayVideoAsync(...)
                 ├─ Android (+ TV): NativeVideoActivity + DelegatingMediaEngine (ExoPlayer)
                 ├─ Windows: WindowsVideoPlayerService + DelegatingMediaEngine (WinUI)
                 ├─ Linux/WSL: LinuxVideoPlayerService + DelegatingMediaEngine (LibVLC window)
                 ├─ iOS: Platforms/iOS + AppleVideoPlayerServiceBase (AVPlayer)
                 └─ MacCatalyst: Platforms/MacCatalyst + AppleVideoPlayerServiceBase (AVPlayer)
                      all: engine facts → PlaybackSessionController → PlaybackCommandExecutor
                           pool/retry: PlaybackPoolCommandActions in VardyParty.Playback
```

Android phone and Android TV share the same ExoPlayer activity; TV differs mainly in remote/overlay focus (`MauiProgram.IsTv`, `RemoteKeyHandler`).

---

## Phase matrix

| Phase | Shared Core | Android / Windows / Linux | Notes |
|-------|-------------|---------------------------|-------|
| **Select / order** | Recommendations, then MP, then FB (catalog order; FB salted when no recs) | Uses Core | Keep in Core |
| **Pre-play probe** | `StreamHealthChecker` | Uses Core | Keep in Core |
| **Skip countdown** | `StreamResolver` skips `IsCountdown` | — | Keep |
| **Start first healthy** | First healthy → `PlayVideoAsync`; continue testing | Attaches ExoPlayer / AdaptiveMediaSource / LibVLC | Keep |
| **Cache → fresh retry** | Once if cached M3U8 fails (CDN token) | Hosts attach whatever URL Core gives | Covered by `StreamResolutionOrchestratorTests` |
| **Prefetch next M3U8** | `PrefetchUpcomingStreamUrl` | Index change rebinds | Keep |
| **User Next / Prev** | Session `UserNext` / `UserPrevious` | Rebind URL; **must not** mark bad | Shared policy |
| **Hard playback error** | Session `Error` → remove + advance or revert | `engine.Raise(Error)` | One policy |
| **Soft live-HLS recover** | `PlaybackPolicy.MaxLiveHlsRecoveries` (+ BLWE / network gates) | Android: seek-to-live on BLWE; Windows: AdaptiveMediaSource reattach on **NetworkError only**; Linux: `--http-reconnect` (no budget) | Host-local; no session Error until budget exhausted |
| **Soft decline (buffer/bitrate)** | `StreamMetricsWindow` via session Metrics/Buffering | Android, Windows, and Linux report started / buffering / error and a 30s `HealthMetricsInterval` metrics tick (`PlaybackPolicy`). Bitrate is never shown in the player UI from these samples. | Shared window |
| **Brief rebuffer tolerance** | `DesiredLiveOffsetSeconds` (25s) + Android LoadControl ms constants | Windows `DesiredLiveOffset`; Android `LiveConfiguration` + DefaultLoadControl; Linux `--network-caching` is an input-cache (`LibVlcNetworkCachingMs` 4s desktop / 12s WSL test-host), not a live-edge offset — a 25s cache would delay the first picture. Overlay still uses the 25s target when buffer-ahead can be measured. | Named in `PlaybackPolicy` |
| **Failed switch** | Retry the target within the same-stream budget, then restore last-good; only a confirmed-dead target is reported and removed | Hosts execute `PlaybackCommand` (revert also puts the pool index back on last-good) | Locked by `PlaybackUnificationRulesTests`, `FailedSwitchRecoveryBusinessRulesTests` |
| **Failed start (never established)** | Remove + advance if pool remains | Hosts execute `PlaybackCommand` | Shared |
| **Stale failure during switch** | Ignore if `generation != AttachGeneration` | Hosts compare session generation | Shared |
| **Buffering → Core** | Session Buffering effect | All three raise `MediaEngineEvent.Buffering` | Always raise |
| **Health reports** | `StreamHealthIdentity.ResolveReportUrl` (page over M3U8) | Android still passes M3U8+referer; reporter prefers page | Single identity |

---

## Detailed as-is rules

### 1. Selection & pre-play (Core — keep)

1. Build candidate queue (`StreamSelectionCoordinator`); apply crowd recommendations when confidence is high/medium.
2. Expand V2 chips. Try-order (`StreamTestOrderPolicy`): recommended streams first (confidence, then API order), then MP (V2) rows in catalog order, then FB rows in catalog order. With no matching recommendations: MP first, then FB rotated by the session salt. Try-order only decides what is probed first.
   - Recommended tiers first (Jon, 13 Nov 2026: "highly recommended streams come before finding", "Top tier is High confidence only", "Option B, head start then overlap", "medium-confidence should NOT be disregarded", "high can occupy 2 slots on local-service / medium only one / then fit in v1 and v2 into gaps", "Medium limited to one slot always", "Let a second Medium use a slot only when nothing else is queued", "Let finding go before a third High"): High-confidence recommended rows may use both LocalService slots (the first two High rows running or found healthy; a third or later High row waits while an FB finding row or a harvested finding chip could take the slot), Medium-confidence rows one (every pass of the session, not only the first pass's 12s head start, `TopTierHeadStart.Duration`; a second Medium only takes a slot no finding row could take, and the cap lifts while a stream plays with no backup), and finding (Low recommendations, MP `/mp`, FB `/play`; MP lane first) fills every slot they leave from the first second. A slot a dead High row frees goes to the next High row, else to a Medium row. Chips of a High (Medium) MP page are High (Medium). After the 12s, first come, first served in try-order, with the same Medium rule. No High or Medium recommendation: unchanged. Details: docs/PROBE_SCHEDULING_RULES.md rule 1.
   - First come, first served (Jon, 13 Nov 2026: "first come first served on playable streams"): no row holds first play. The first row - recommended or not, MP or FB - to get a healthy, playable verdict plays first, and every healthy row joins the pool as its verdict lands (appended, so channel numbers stay stable and follow verdict order; the one exception is in "Exit changes"). Rules: `StreamResolutionOrchestratorTests.StartAsync_FasterLaterCandidate_PlaysFirst_FirstComeFirstServed`, `StartAsync_SlowMpAtIndexZero_DoesNotHoldHealthyFbFirstPlay`; timeline cases "R1 R9" (docs/PROBE_SCHEDULING_RULES.md rule 9).
3. Skip streams with countdown active on the page.
4. Resolve M3U8 via LAN play service / API; probe with `StreamHealthChecker`.
5. Probe outcomes: `Healthy` | `ManifestUnreachable` | `InvalidManifest` | `EmptyManifest` | `SegmentUnreachable`.
6. Deduplicate healthy URLs in the switching pool.
7. Play the **first** healthy stream immediately; keep resolving others in the background.

### 2. Start & cache retry (Core — keep)

1. Prefer `ResolvedM3U8Url` from probe/prefetch.
2. If playback fails and a cached URL was used (and user did not close), resolve fresh once; retry only if the fresh URL differs.
3. Prefetch the upcoming candidate’s M3U8 while current plays.

### 3. Switch eligibility (partially shared)

Shared helper `SwitchingDecision.CanSwitch(currentUrl, candidateUrl, isPreparing)`:

- Reject empty candidate
- Reject while preparing
- Reject same URL (case-insensitive)

Android duplicates this in `NativeVideoActivity.CanSwitchTo`. Windows uses local guards (`suppressIndexDrivenSwitch`, same URL, generation). **Target:** all platforms call `SwitchingDecision` (or successor).

### 4. Android recovery (`NativeVideoActivity`)

ExoPlayer facts go through `DelegatingMediaEngine` → `PlaybackSessionController`. The activity executes `PlaybackCommand` (pool remove, attach, buffering report). Null `OnPlayerErrorChanged` is ignored (`ShouldIgnoreClearedEngineError`). Playback ended does not auto-next.

**Soft live-HLS recover (host-local, before Error):** On `BehindLiveWindow` (`PlaybackPolicy.IsBehindLiveWindowFailure` / Media3 error code 1002), the host seeks **forward** to the live edge and `Prepare`s without raising `MediaEngineEvent.Error` (this is not a replay). On `PlaylistStuckException` (`PlaybackPolicy.IsStuckLivePlaylistFailure`), Android no longer rebuilds the `MediaSource` (TV 257: an 8s stall, and a reload can re-show already-watched segments). The error is classified as `CdnUnreachable` so the session switches and option 2 can return. Both share `PlaybackPolicy.MaxLiveHlsRecoveries` for any remaining soft recoveries. Budget resets only on intentional attach generation change — **not** on `STATE_READY` (READY always follows a soft recover; zeroing there made every stall look like attempt 1/5 forever and thrash stop/start on Bravia). After the budget is exhausted, the host escalates via `MediaEngineEvent.Error` → keep-as-unreachable / advance (same session path as other CDN misses).

**No same-URL replay on any platform (Jon, 14–15 Nov 2026):** Windows no longer soft-reattaches the same URL on a mid-play `MediaPlayerError.NetworkError` (AMS restarts at `DesiredLiveOffset` and re-shows watched footage). The Error carries `PlaybackPolicy.WindowsMidPlayNetworkFailureMessage`, whose kind comes from the last download status (404/410 dead, 401/403/442 token reject, anything else CDN-unreachable). In the shared session, an established stream that errors as `CdnUnreachable` switches straight away (`KeepCdnUnreachableAndMoveOn`, option 2 armed) instead of a same-URL reload or fresh `/play`; option 1 has already retried in the fetch layer (0s/1s/3s, a thrown fetch counts as `status=0` on every platform). Only a lone row with nothing to switch to still gets the same-stream retries. A stream left this way is no longer a picture to go back to: if the switch away then finds nothing else to try, the session closes as CDN unreachable and the search rechecks every row (Client#538).

**Played-segment trimming (shared, all platforms, cycle 2 of #162):** any path that still reattaches the same URL (a lone CDN-unreachable row, a lap where every other row was tried, Transient errors, health-decline reloads, token rejects through `TryRecoverSameStream`) or switches back resumes at or after the last shown segment. `PlaybackSessionController.PlayedSegments` (`PlayedSegmentMemory`, last 500 segment host+paths, signed query ignored; also the last 500 file names per stream, see below) is fed by every adapter's segment download path (Android `UnwrappingDataSource.Open`, Windows `DownloadRequested` segment branch, Linux proxy segment branch) through `PlaylistReloadSession.NoteSegmentFetched`. Each attach gets a new `PlaylistReloadSession` carrying that memory, and its first media playlist (Windows: also the initial manifest) goes through `PlaylistReloadSession.DropPlayedSegments` → `UnplayedPlaylist.TrimPlayedPrefix` inside `PlaylistReloadCoordinator`, logged `[no-replay] row="…" dropped N played segments`. Master playlists pass through. Android's stall re-prepare and playlist redirect arm a one-off trim with `PlayedSegmentMemory.ArmTrimOnce`.

**The same stream on a new link (Client#523):** a newly asked link (Next, a chip or a switch-back, above all after an exit change) can name another edge host or carry its token in the path. Each attach's `PlaylistReloadSession.StreamKey` is the row's catalog page and chip (`PlaylistReloadRowName.KeyForUrl`), and a segment is also matched by its file name under that key. Another page or chip never matches by name, a file name with no digit never does (one script can serve every segment), and a playlist that gives two segments the same file name (a new directory for each) is matched by host and path only. Where a channel reuses its numbering, the start skips towards the live edge; it never replays. Known limit: a link that renames its segments, or a different row carrying the same feed, is recognised by host and path only. Tests: `ReplayAcrossRenewedLinkTests` (Playback), `LinuxHlsLocalProxyTests`.

**Brief rebuffer tolerance:** `DefaultLoadControl` buffer durations come from `PlaybackPolicy` (`AndroidMinBufferMs` / `AndroidMaxBufferMs` / `AndroidBufferForPlaybackMs` / `AndroidBufferForPlaybackAfterRebufferMs`), paired with the shared `DesiredLiveOffsetSeconds` (25s) live-edge target on Android `MediaItem.LiveConfiguration` and Windows `DesiredLiveOffset`. Linux LibVLC has no live-edge offset API: `--network-caching` / `--live-caching` use `PlaybackPolicy.LibVlcNetworkCachingMs` (4s desktop; 12s is a WSL test-host override). Mapping the 25s target onto those options would stall the first picture by about 25s. Android `LiveConfiguration` keeps a **3s** min offset so short CDN sliding windows stay playable (a 15s floor forced BehindLiveWindow thrash on Bravia).

### 5. Windows recovery (`WindowsVideoPlayerService`)

WinUI `MediaFailed` / download failures / buffering raise engine facts. Stale work is ignored when `generation != session.AttachGeneration`. Consecutive AdaptiveMediaSource download failures call `NotifyDownloadFailure` (threshold in Core). Successful downloads call `NotifyDownloadSuccess`.

**Soft live-HLS recover (host-local, before Error):** WinUI has no BehindLiveWindow API. For **network-class** `MediaFailed` only (`PlaybackPolicy.IsRecoverableLiveHlsMediaFailure` — Decoding / Unknown / unsupported / aborted / auth escalate immediately), the host rebuilds `AdaptiveMediaSource` for the same URL via `StartPlaybackAsync` **without** `BeginAttach` (session generation and pool entry stay). Attempts are capped by `PlaybackPolicy.MaxLiveHlsRecoveries`. The counter resets only on intentional `AttachViaSession` (switch/start) — soft-reattach Ready does **not** zero it (Ready fires as soon as the item is assigned). Nested `MediaFailed` while a soft-reattach is in flight is coalesced (in-flight guard). After the budget is exhausted, escalate with `MediaEngineEvent.Error` → pool remove / advance.

**Live edge backoff:** `AdaptiveMediaSource.DesiredLiveOffset` uses `PlaybackPolicy.DesiredLiveOffsetSeconds`.

Linux LibVLC uses `--http-reconnect` instead of this shared soft-recover budget; classification and Error escalation for hard failures still go through the same session controller.

```mermaid
flowchart TD
  fail[OS MediaFailed / PlayerError] --> classify{PlaybackPolicy gate}
  classify -->|Android BLWE / Windows Network| budget{recoveries less than MaxLiveHlsRecoveries?}
  classify -->|Decoding Unknown auth unsupported| err[MediaEngineEvent.Error]
  budget -->|yes| soft[Host soft-recover: seek or reattach]
  budget -->|no| err
  soft -->|still flaky| fail
  err --> session[PlaybackSessionController remove / advance / revert]
```

**Decline window** (`StreamMetricsWindow`, 60s buffering/bitrate window; errors over 300s):

- ≥ 4 buffering events → declined  
- ≥ 3 bitrate samples with average &lt; 300 kbps → declined  
- ≥ 10 bitrate samples and last 3 all &lt; 500 kbps → declined  
- ≥ 3 errors in 300s → declined  

`AndroidVideoPlayerService.ReportBufferingState` now forwards to `BufferingStateChanged`. Soft decline is a session effect (remove + advance). The orchestrator's playback chain (`RunPlaybackChainAsync`, section 6) handles a `PlayVideoAsync` that returns failure - native auto-switch may already have drained the pool (the chain then waits for the next healthy row).

### Stall limit (`PlaybackSessionController`, Jon, 26 Dec 2026)

A viewer is never left buffering. Each host raises `MediaEngineEvent.StallCheck` about once a second from attach until the player closes; Core adds up the time the stream has spent loading, buffering or waiting on a retry.

- Over `StallSwitchLimit` (10s) of stalled time within `StallWindow` (30s), the session moves to the next untried stream. That covers one long stall and one that crawls with brief bursts of picture.
- Until the attached stream has shown a picture the limit is `FirstLoadLimit` (18s): a server can take several seconds for each connection through a VPN exit (Client#551). It is under the Windows 20s start failsafe, so a stream that never starts is still left as slow, not failed. Time spent on that first load does not count against the 10s once the picture is up. A same-stream retry of a stream that has shown a picture keeps the 10s.
- Too slow is not dead: nothing is reported, the row stays in the pool under its channel number, and its URL is cleared so a later visit gets a fresh `/play`. Automatic switching skips it for the rest of this cycle; the viewer's own Next and Previous still visit it, in number order (Jon, 1 Jan 2027, Client#551). A failed row is skipped by both.
- No reload of the same URL (no repeated footage). Same-stream retries run inside that limit (18s before the first picture, 10s after), not on top of it.
- With nowhere else to go the session keeps trying, and switches as soon as another healthy stream exists.
- One check adds at most 2s, and a silence over 10s drops what was counted, so time spent suspended is not counted.
- While the switch is pending, errors and late `/play` results from the left stream are ignored. If nothing attaches within `SlowSwitchRearmDelay` (20s), the stream on screen is timed again.
- If the left stream's playlist reloads are failing (an outage, not just slow), switch-back is armed as for CDN-unreachable, so the app can return to it. A slow stream with a healthy playlist is not armed, or it would bounce back.

### 6. Orchestrator start failure: the playback chain (Streaming)

The first healthy row (first come, first served) starts `RunPlaybackChainAsync` **while candidate testing continues**. When a play returns `Success == false` (not viewer-left):

1. Local service unavailable (no verdict): no report, nothing removed; the chain parks and the next row to join the pool starts playback.
2. Otherwise report health `failed` once for the row that failed (the row tried if the player never opened, else the pool's current row) and remove it. Exception: a session that closed with nothing left to try (`PlaybackCloseReasons.NoWorkingStream`) has already dealt with what failed, so the chain reports and removes nothing and goes on to step 3 with the untried row, if there is one.
3. Play the row now under the pool index (the merged fallback or the following row). The old `TryNextHealthyStreamAsync` called `GetNextHealthyStream` here, skipped a row, left the index on a row that was not playing, and dropped the next play's result.
4. Pool empty: status "All available streams failed - testing others..."; the next healthy row added by enumeration starts the chain again. After the sweep a failed chain resumes selection testing.

**Why (31 Oct 2026):** a first `/play` that came back empty ("Failed to resolve m3u8") used to be handled only after the whole sweep and the deferred re-queues (5s + 15s) finished, so the "Finding streams... 2 healthy" dialog sat with healthy rows unplayed. Rules: `StalledFirstPlayBusinessRulesTests`.

### 7. Health reporting identity

Protocol keys on `streamUrl` ([STREAM_HEALTH_PROTOCOL.md](STREAM_HEALTH_PROTOCOL.md)). `StreamHealthIdentity.ResolveReportUrl` prefers the catalog/page URL (referer) when the first argument is an ephemeral M3U8/DASH URL. Android still passes M3U8 + referer; the reporter stores the page URL.

Native players report through `StreamHealthIdentity.ResolvePlaybackReportIdentity(current, playbackUrl, referer)`: the current pool entry's catalog URL and stream name win over the m3u8 and the embed referer, so the orchestrator and the player use one key. `StreamHealthReporter` drops a duplicate of the same status for the same key inside 20s (`working`, `buffering`, and the `started` report under its own key) and a duplicate `failed` inside 60s. `user-report` is never suppressed. The orchestrator's 30s health tick reports `streamSwitchingService.GetCurrentStream()`, not the stream playback started on.

---

## Unified policy (in Core)

`PlaybackPolicy` + `PlaybackSessionController` own these rules. Platforms only emit facts.

### States

`Idle → Probing → Starting → Playing → Buffering → Declining → Switching → Recovered | Failed | Closed`

### Rules (normative)

1. **Next/Prev never marks a stream bad** — only explicit user report or policy-classified hard fail / decline.
2. **Established playback** = first successful decode/ready (Android `STATE_READY` + tracks; Windows source attach + playback). Track `lastGoodUrl` + `generation`.
3. **Hard fail** (decoder/source error, or ≥ N consecutive download failures):  
   - Clear `ResolvedM3U8Url` for current  
   - Remove from healthy pool  
   - If another healthy exists → switch to next (resolve/prefetch)  
   - Else → resume probing / fail session  
   - Do **not** silently revert unless switch itself failed after leaving last-good (see 4).
4. **Failed switch** (new URL never established): retry the target with the same-stream budget, then restore `lastGoodUrl`. The target is kept and not reported unless the error is `ConfirmedDead` (see "Failed switch: retry the target, keep it").
5. **Soft decline** (shared `StreamMetricsWindow` thresholds on all platforms): same as hard fail for pool removal + advance (tunable; start by matching Android numbers).
6. **Cache retry**: one fresh resolve if first attach used cache and failed before established.
7. **Stale events**: ignore errors whose `generation != currentAttachGeneration`.
8. **Single health reporter**: platforms push metrics/errors into Core; Core posts to API with one identity key.
9. **Buffering always raises** `BufferingStateChanged` into Core on every OS.
10. **Retry the same stream before switching** (supersedes the "remove + advance" in rules 3 and 5 for a stream that has played). See [Same-stream recovery](#same-stream-recovery-and-infrastructure-failures-31-oct-2026).
11. **An infrastructure failure is never a stream failure.** No endpoint, our own `/play` timeout, or a refused connection never marks a row Failed and never reports it. The row is `Deferred` and re-queued.
11a. **A player-unavailable result is not a stream verdict.** When the video engine itself cannot run (`PlaybackResult.IsPlayerUnavailable`: Linux libvlc missing or never finished starting), no row is reported or dropped, the cached-URL "retry with a fresh M3U8" is skipped, nothing is retried or re-opened for later rows (`onPoolEmpty` is not called), candidate testing stops, and the viewer gets one message (`StreamResolutionOutcome.PlayerUnavailable`). Retrying cannot help and only burns CPU behind a Finding streams dialog that never closes (Client#252).
12. **Report once.** `ReportFailed` / `ReportDeclined` run before the pool is cleared, so the report carries the stream that failed; the reporter drops duplicates.

### Slim OS adapter surface (target)

```text
Attach(url, headers) / Stop()
Observe → Ready | Buffering | Metrics | Error(code, message) | Ended
Optional: native chrome / TV remote wiring only
```

No switch, recover, overlay stream list, or health POST logic inside platform files.

---

## Observability — AI / human “is this stream healthy?”

### Android TV / Android phone — live logs

Correct one-shot filter by process (avoid duplicating `adb logcat`):

```bash
adb logcat --pid=$(adb shell pidof -s com.vardyparty)
```

**PowerShell** (Windows host talking to device/emulator):

```powershell
$pid = adb shell pidof -s com.vardyparty
adb logcat --pid=$pid
```

Useful filters once you have the PID stream:

```bash
adb logcat --pid=$(adb shell pidof -s com.vardyparty) | rg "StreamResolution|StreamSelection|StreamHealth|NativeVideoActivity|Playback error|Switch|declin|buffer"
```

Optional tag focus:

```bash
adb logcat VardyParty:I NativeVideoActivity:I *:S
```

### Log markers to treat as a session timeline

| Marker | Meaning |
|--------|---------|
| `[StreamResolution]` | Orchestrator select/start/switch/prefetch/cache-retry |
| `[StreamSelection]` | Candidate queue / pause-resume testing |
| `[StreamHealth]` / health reporter | Crowd reports |
| `[NativeVideoActivity] Player ready` | Established on Android |
| `[NativeVideoActivity] Playback error` | Hard fail → auto-next |
| `[NativeVideoActivity] Switching player` | Rebind after index change |
| Windows `VideoPlayer` / `WindowsEventLogger` | Attach, MediaFailed, revert, generation ignore |
| `Stream failed after 5 consecutive download errors` | Windows soft→hard path |

### Healthy session (expected pattern)

1. Probe → Healthy  
2. Using cached or fresh M3U8  
3. Player ready / source attached  
4. Playback started (+ metadata)  
5. Periodic metrics without rapid error/auto-switch  

### Unhealthy session (expected pattern)

1. Ready never reached, or  
2. Playback error / MediaFailed / max download failures, then  
3. Switch / remove / revert (platform-dependent until unified), then  
4. Either Recovered (ready again) or pool exhausted  

### Target for AI agents

Emit one structured event stream (file or log JSON lines) per session:

`ProbeResult` → `PlaybackEstablished` → `MetricsSample` → `BufferingSpike` | `Declined` | `HardFail` → `SwitchRequested` → `SwitchSucceeded` | `Reverted` → `SessionEnded`

Until that exists, agents should reconstruct the timeline from the markers above. Failed-switch revert vs advance is no longer a platform fork — Core reverts (locked by `PlaybackUnificationRulesTests`).

---

## Segment payloads (image-wrapped MPEG-TS)

Some providers (cowedd `premium1`, castppv/uzhi.ru) serve HLS media segments from
TikTok image CDNs (`*.tiktokcdn*.com/...~tplv-...image`, `Content-Type: image/png`).
Many of these are **not** decoys: the PNG (8-bit RGB, IHDR/IDAT/IEND only) carries
pixels `TIKTIKPX` + uint32 BE length + a gzip member whose output is MPEG-TS.
A second wrapper (castppv / uzhi.ru `tntsports1-uk`, `Content-Type: image/webp`) is a
RIFF/WebP with a 1x1 `VP8L` image chunk followed by an `EXIF` chunk whose payload is
raw MPEG-TS (`WebpWrappedTs.cs`).

Rules (normative; tests in `SegmentPlayabilityBusinessRulesTests`):

1. **Bytes decide, not URL or Content-Type.** `SegmentPayload.Classify` (first 64 KB)
   returns `MpegTs`, `Fmp4`, `WrappedTs`, `Image`, `Text` or `Unknown`; only
   `MpegTs`/`Fmp4`/`WrappedTs` are playable.
2. **Wrapped TS is playable on every platform.** One shared decoder
   (`VardyParty.Streaming/Domain/Media/PngWrappedTs.cs` + `WebpWrappedTs.cs`, via `SegmentPayload.TryUnwrap`; never throws, size-capped)
   is used by every player path:
   - Android: `UnwrappingDataSource` wraps the ExoPlayer/Media3 HLS DataSource
     (non-ranged opens; serves the unwrapped TS as `video/mp2t`).
   - Windows: `AdaptiveMediaSource.DownloadRequested` body for `MediaSegment`.
   - Linux: `LinuxHlsLocalProxy` segment branch before LibVLC.
   - iOS / Mac Catalyst: **not hooked** — AVPlayer fetches segments natively;
     needs a loopback proxy (as Linux) to unwrap.
3. **Plain images stay rejected.** PNG without the marker, WebP without a TS-carrying chunk, JPEG/GIF, marker
   without a TS payload, and HTML/JSON are never converted to video.
4. **Never trust soak without classification.** `StreamHealthChecker` falls back to
   a ranged (0-65535) byte probe *with* soak headers for image-looking segments;
   `ShouldSkipClientCdnProbe` alone never marks a stream Healthy.
5. LocalService `/play` (Strategies `HlsVideoDataProbe` / `PlayEngine`) applies the same
   byte rule via a copy of the decoder, so it keeps wrapped-TS playlists and still
   rejects plain-image ones.

## Healthy pool dedup (same m3u8 from several sites)

Many catalog sites embed the same upstream channel. The 27 Oct 2026 session showed
Liveverse, 1ststreams and Pitchstream all resolving to cowedd `premium38/index.m3u8?t=...`,
and soccermlbstream, All-Sports-HD and Vivoentv all resolving to uzhi.ru
`/main/secure/<64-hex>/<expiry>/skysportsfootball-uk.m3u8` - six "streams", two channels.

Rules (normative; tests in `HealthyPoolDedupBusinessRulesTests` and `StreamUrlNormalizerTests`):

1. **One visible entry per m3u8 identity.** `StreamSwitchingService.AddHealthyStream`
   keys on `StreamUrlNormalizer.M3u8IdentityKey(ResolvedM3U8Url)`: query/fragment stripped,
   scheme+host lowercased, and token-like *directory* segments dropped - pure digits (9+,
   expiry), hex (32+), mixed-case base64url (32+). Host and every other segment are kept and
   the final filename is never dropped, so `premium38` vs `premium35`, different channel
   filenames, and different hosts stay separate. The pool is what Android, Windows, Linux and
   Apple all render, so this is the single dedup point for every platform.
2. **Who stays visible.** First healthy (the flush is already catalog/ranked order) wins.
   A later duplicate replaces it only with a strictly higher `Reputation` *and* when the
   visible one is not the stream playing - never swap under the viewer.
3. **Merged duplicates are fallbacks.** Losers are kept hidden per key. When the visible
   entry fails (`RemoveCurrentStream`), the best-reputation fallback is promoted *at the same
   index* (index re-published, so hosts re-attach with a fresh `/play` for that source);
   only when a key has no fallbacks does the pool shrink.
4. **Identity is captured on add.** `ResolvedM3U8Url` is mutated later (fresh one-shot
   `/play`, cleared to null on failure); the key is stored when the stream enters the pool.
5. **No URL, no merge.** An empty key never matches, so unresolved entries are not collapsed.
6. Chip selection (`SwitchToMatchingStream`) naming a merged source selects its visible
   entry. It never reorders the pool (see "Stable channel numbering").
7. **Same page and chip, one number (Client#459).** A later ask can answer a page and chip at a
   new playlist address (a fresh harvest, another CDN path). `CatalogRowIdentity` (Kernel) is the
   one rule for "same page and chip": the same page URL (query kept, since `?id=` names a match;
   fragment dropped) and the same chip, else channel name unless that is only a source badge
   (`V1`, `V2`, `MP`, `FB`). The pool uses it, and so does the sweep when it asks whether the pool
   already has an answer (`LivePageRefreshPolicy.SameStream`). Which pages the sweep asks again,
   and which rows a page verdict covers (`PagesToAskAgain`, `SwitchingAfterPageProbe`), still group
   by the page without its query. A v2/MP page is re-asked without its catalog name, so an answer
   with no chip takes that name back before it is compared. The newer answer never gets a second
   channel number:
   - if the player is not showing the entry's address (another row, or a current row that failed
     before it showed video), the answer takes its channel in place, under its own address and with
     no failed marks. When that is the current row and no picture is up, it is attached;
   - if the entry is the current row, or the last row that showed video (still on screen while a
     switch resolves, or after a failure that left the picture up), it is held as a spare. Never
     swap under the viewer. When the entry fails and is removed, the spare takes the channel before
     any mirror, under its own address; when another row shows video and the entry had failed, it
     takes the channel then. The session counts it as untried: it neither closes nor stops, and a
     failure that would otherwise keep the entry (CDN unreachable, no fresh `/play`) replaces it
     instead.
   At most one spare is kept per page and chip (the newest). A spare from another page that is not
   a newer answer keeps the entry's address key, so a failed feed stays failed. A chip name on a
   different page proves nothing: those rows merge only by rule 1 or "Proven mirrors". Tests:
   `SameCatalogRowDedupBusinessRulesTests`, `SameCatalogRowFailureBusinessRulesTests`,
   `SameRowTwiceEndToEndTests`, `CatalogRowIdentityTests`.
   Android and Windows attach lines name their row through one method
   (`AttachLogMessages.ContextFor`): `Playback attach: channel=.. row=.. chip=..
   source=host/hash feed=hash`, so two rows on one feed can be proven from a log.

The old page-URL `StreamDeduplicator` (catalog `stream.Url` + V2 label) was never called in
production (only DI-registered) and was removed; distinct pages are not merged by page URL -
they are resolved and merged here by what they actually play (rule 7 covers one page asked twice).

## Proven mirrors (31 Oct 2026)

Some providers serve one encoder output from several hosts, e.g. `edgestream2.pro/hls/syaLqucEne4k.m3u8`
and `edgestream5.pro/hls/syaLqucEne4k.m3u8`. Their identity keys differ (host is kept), so the rule
above shows both. They are merged only when the media proves it. Rules (normative; tests in
`MirrorProofPolicyTests`, `ProvenMirrorDedupBusinessRulesTests`, `StreamHealthCheckerMirrorEvidenceTests`):

1. **Evidence comes from the health check.** When a media (variant) playlist passes,
   `StreamHealthChecker` stores `StreamHealth.MirrorEvidence`: segment URIs, the segment name stem
   (trailing number replaced by `{n}`, e.g. `syaLqucEne4k-{n}.ts`), the live-edge segment number,
   whether those numbers are a 90 kHz PTS clock (consecutive numbers advance by EXTINF x 90000;
   needs 2+ segments, a plain counter is not a clock), `EXT-X-MEDIA-SEQUENCE`, live-edge
   `EXT-X-PROGRAM-DATE-TIME`, target duration and when it was read. A failed check stores none.
   It reaches the pool on `EnrichedStream.Health` (`StreamResolver` -> `StreamResolutionOrchestrator`
   -> `AddHealthyStream`).
2. **Proof** (`MirrorProofPolicy.Evaluate`, pure). Either
   (a) both names are a PTS clock with the same stem, and the live-edge numbers differ by the time
   between the two reads (33-bit wrap aware) within **+/-5 s**; or
   (b) both sides have the **same segment-name stem** (ordinal, non-empty; different stems are
   "different segment-name stems", not proven) and live-edge PROGRAM-DATE-TIME agrees within **~2 s**
   after the same elapsed-time correction, with the same target duration and the same naming pattern
   (letter runs `a`, digit runs `9`). Two channels from one packager share a clock and a naming
   pattern, so PDT alone never proves a mirror (31 Oct 2026, v224).
   If (a) applies and is out of tolerance it is not proven; (b) is not tried.
3. **Never a reason:** host-name similarity, URL shape, or catalog labels. Missing or ambiguous
   evidence (no playlist evidence, single segment, counter names without PROGRAM-DATE-TIME) never merges.
4. **Different `premiumNNN` ids never merge** (any `premium<digits>` in the source, playlist or
   segment paths; present on one side only also counts as different), even when clocks agree:
   wedd48c premium109/155/261 stay three channels.
5. **Where:** `StreamSwitchingService.AddHealthyStream`, after the identity-key check (unchanged).
   A proven mirror merges into the visible entry exactly like a same-key duplicate: hidden fallback,
   no channel number, promoted in place when the visible entry fails, never swapped in under the
   viewer. Its own key is aliased to that entry, so later rows on the mirror URL merge without new
   evidence. Stable numbering rules are unchanged.
6. **Log:** `[Dedup] proven mirror: <incoming channel url> == <visible channel url> (pts delta -0.90s)`
   (or `pdt delta`). Rejections with evidence on both sides log at Debug as `[Dedup] not a proven mirror`.
7. The lshls `secure_hls.php?path=` identity handling is untouched.

Observed (v223, UTC): edgestream2 `-944307180.ts` at 20:21:45.362 and `-953640450.ts` at 20:23:31.002
(103.70 s of media in 105.64 s, -1.94 s); edgestream5 `-957960270.ts` at 20:24:17.960 (151.70 s in
152.60 s from the first read, -0.90 s).
## Stable channel numbering (31 Oct 2026)

A channel number is the row's position in `StreamSwitchingService.GetHealthyStreams()` plus one. Every platform renders that list, so the numbers are the same on Android, Windows, Linux and Apple. Rules (tests in `StableChannelNumberingBusinessRulesTests`):

1. **Numbers do not move while cycling.** (One exception: a game searched again after an exit change, see "Exit changes".) Next, Previous, wraparound, chip selection and recommendations change only the current index, never the order. `ReorderHealthyStreams` was removed.
2. **New healthy streams are appended** and take the next number (except as in "Exit changes").
3. **A drop closes the gap.** Rows after it move up one and keep their relative order. A merged fallback promoted in place keeps the number. Dropping a row that is not current leaves the current row current and publishes no index change, so nothing is attached (`RemoveRow`, Client#509). Dropping the current row moves to the one that took its number, and past the last number to channel 1. A row tried this cycle, or found not healthy by a sweep, is passed over for the next untried one; with none untried nothing is attached, and a start that was waiting for a row keeps waiting (Client#514; `RemovalNeverReopensATriedChannelTests`, `ParkedStartNeverReopensATriedChannelTests`).
4. **Merged duplicates never take a number** (hidden fallbacks, see "Healthy pool dedup").
5. **Wraparound:** Next on the last channel goes to channel 1; Previous on channel 1 goes to the last. Wraparound force-refreshes recommendations (chips and first pick) but does not jump to a "preferred recommended" stream and does not reorder. The old "switch to the preferred recommended stream on wraparound" behaviour was removed: it made Next land on an unexpected number.
6. **Recommendations may jump** (chip selection selects the matching row) but never reorder.
7. A switch that fails and reverts keeps the target in place (see "Failed switch: retry the target, keep it").
8. **Next always walks channel numbers** (14 Nov 2026): Next, Previous and auto-advance go to the next (or previous) number, with wrap, skipping only rows tried or failed this cycle. Tiers do not change that order — they are for LocalService slot scheduling only (docs/PROBE_SCHEDULING_RULES.md rules 1 and 11). A later High or Medium row is appended and reached in number order (`BackupPreferenceBusinessRulesTests`).

## Switch speed: reuse, pre-resolve, make-before-break

V1/FB rows carry soak evidence (Referer/Origin/Cookie headers or MP rewritten segments), so
`PlaybackUrlReusePolicy.RequiresFreshM3u8ForPlayback` is true and historically every attach
re-ran `/play` (~10-15 s on V1). Rules (Kernel `PlaybackUrlReusePolicy`, `M3u8TokenExpiry`):

1. **Token expiry is read from the URL** - cowedd `t=<unix>.<sig>`, generic `e`/`exp`/`expires`/`expiry`/`x-expires`
   (s or ms), a JWT `exp` in any query value (sporty-aoura `token=`), and the last 10-digit path segment
   before the file name (uzhi `/main/secure/<hex>/<unix>/x.m3u8`). Sources can add a parser with
   `M3u8TokenExpiry.Register` (runs first, exceptions ignored).
2. **Reuse** - a one-shot row whose cached URL has a readable expiry with **> 60 s** left
   (`MinComfortableLife`) and is not **known single-use** plays the cached URL straight away
   (`usedCachedUrl: true`, so a failed start still gets the session's one fresh `/play` retry).
3. **Known single-use** stays on the fresh path: Cookie-bound rows (FB), hosts registered with
   `PlaybackUrlReusePolicy.RegisterSingleUseHost`, and any URL with **no readable expiry**
   (unknown = single-use; keeps 5604455's tests). **MP harvest** rows with probe-ready rewritten
   segments may `AttachCached` only while the harvested URL still has **> 60 s** life, or once via
   `UnusedResolvedUrl` when expiry is unreadable — stale harvest must `ResolveFresh` (Bravia was
   AttachCached onto 442 playlists when harvest aged out).
4. **Pre-resolve** - `UpcomingStreamPrewarmer` runs for the whole playback session and keeps the next
   `PrewarmDepth` = 2 rows in switch order warm in `WarmPlaybackUrlCache`. It also refreshes the
   **current** row when the playing URL's readable expiry has 90 s or less left
   (`PlaybackUrlReusePolicy.PlayingLinkRefreshLead`) and raises `PlayingTokenReady` with the new URL.
   Single flight: at most one `/play` in flight from it; 15 s tick; upcoming rows refresh 30 s before
   the comfort margin. Short-lived tokens (lifetime < 5 min, cowedd ~2 min) are kept warm only for the
   immediate next row. A URL with no readable expiry marks the row unwarmable (no retry loop) and is
   not refreshed on a timer.
5. **Switch uses the warm URL** - `PlaybackUrlResolver` (the platforms' fresh-resolve delegate) waits
   for an in-flight pre-resolve of the same row, then consumes the warm entry once (> 60 s left) instead
   of calling `/play`; otherwise `/play` as before.
6. **No redundant re-scrape (d)** - the orchestrator no longer fires a bare
   `ResolveM3U8ForPlaybackAsync` prefetch for one-shot rows on Next (Android ignored it, so every switch
   cost two `/play`s, the second for the following row) and no longer resolves an empty one-shot row
   before switching; it kicks the pre-resolver instead. A failed Android switch no longer calls
   `SwitchToPreviousStream` + re-attach (which re-`/play`ed the stream being left).
7. **Make-before-break** - `PlaybackPoolCommandActions.SwitchToCurrentAsync`: the playing stream keeps
   playing while the target resolves, with "Switching to X..." shown; on failure the pool index is put
   back on the playing row **without re-attaching it** and "Couldn't switch to X - staying on the current
   stream" is shown. A newer switch supersedes an older pending one.
8. **V2/MP chips switch immediately (13 Nov 2026).** Jon: "i am used to v2 switching being
   immediate". A chip of an MP page (`PlaybackUrlReusePolicy.IsMpRow`) whose probed or harvested
   link has an unreadable token expiry plays that link at once on Next, a chip pick and
   auto-advance (`CanTryProbedLink`: `PlanSwitch` -> `AttachCached`, `PlanNextPrepare` ->
   `AttachAsIs`, `AttachCurrentFromPoolAsync`). No `/mp` round trip first. A failed start gets the
   session's one fresh re-resolve (`usedCachedUrl: true`), then Next moves on. Still fresh: no link,
   Cookie-bound / single-use host, or a readable expiry under 60 s. FB/V1 rows keep rule 3 (unknown
   expiry stays fresh; their soak tokens can be one-shot). The prewarmer skips MP chips that
   already have a link (it only started a second `POST /mp`).
9. **A switch that could not resolve is not a switch.** When the target's fresh resolve returns
   nothing, the target is marked tried this cycle ("Couldn't switch"), the index goes back to the
   playing row, and Next advances to the next untried row with "Couldn't switch to X - trying the
   next stream". Only with no untried row left does it stay ("... staying on the current stream").
   `[probe-timing] event=switch` (and its `switches=` count) is logged only when the new row shows
   video (`IStreamSwitchingService.PlayingConfirmed`); an index change logs `event=switch-requested`.
   The orchestrator says "Switch requested" / "Switching to next stream", never "Switched".

Platform limits: a channel switch still cuts over once the new URL is resolved, because replacing the
media source clears the picture. A playing-token refresh does not. Android keeps the same ExoPlayer and,
on that player's next playlist reload, fetches the new token URL (`PlaylistReloadRedirect`). The decoder
and the buffered segments stay. That reload drops a leading run of segment URLs already fetched
for this playlist path (query ignored) and advances `#EXT-X-MEDIA-SEQUENCE` by that many, so a
prepare does not play them again. The last segment stays when the whole window was already fetched.
Giving the same player a new media source is what blanks the screen.
Status text: Android toast, Windows stream-count line, Linux log only (no overlay).

Tests: `M3u8TokenExpiryTests`, `PlaybackUrlReusePolicyTests`, `StreamSwitchReuseBusinessRulesTests`
(Kernel); `WarmPlaybackUrlCacheTests`, `UpcomingStreamPrewarmerTests`, `SwitchPrewarmBusinessRulesTests`,
`StreamResolutionOrchestratorTests.Rule_NextOntoOneShotRow_DoesNotIssueBarePrefetchPlay`
(warm → ApplyWarmUnused) and `Rule_NextOntoOneShotRow_NoWarm_ClearsAndKicks` (Streaming);
`PlaybackUrlResolverWarmTests` (Hosting); `PlaybackSwitchMakeBeforeBreakTests`,
`PlaylistReloadRedirectTests`, `UnplayedPlaylistTests` (Playback). Rules 8-9:
`MpChipSwitchBusinessRulesTests` (Kernel), `MpChipSwitchPlaybackTests` (Playback),
`ProbeTimingLogTests.SessionTrace_FailedSwitchThatStaysOnPlayingStream_IsNotCounted` (Streaming).

## Playback URL route gate (Use VPN flips)

A playback URL and its segment tokens can be bound to the exit IP they were minted under (a
direct fetch of a tunnel-minted `/mp` chip gets 471). So a row's cached URL is never reused
across a Use VPN flip:

1. **Stamp.** Every `M3U8Response` built from LocalService carries `ResolvedUnderVpn`
   (`LocalLanPlayService`: the harvest's `WantsVpn` for `/mp`, the route the call went out under
   for `/play`). `EnrichedStreamM3U8Apply.Apply` and the resolver copy it onto
   `EnrichedStream.ResolvedUnderVpn`. A URL set from a bare string (orchestrator fallback, probed
   candidate) clears the stamp to `null` (route unknown). A switch-back keeps the stamp: it is
   remembered with the URL when the stream is left and put back with it, so the gate below still
   applies after a Use VPN flip. The stamp is **wish-based**: it
   records the route the Client *requested* (`LocalServiceConnection.WantsVpn`), not the
   tunnel's state. A harvest is retired when the wish flips, and its age bound
   (`V2HarvestSession.VerdictMemory`, 60s, counted from the end of the harvest) is the backstop
   if the stamp and the tokens ever disagree. See "A harvest is valid only for its route,
   LocalService and time" under the `/mp` harvest rules below.
2. **Gate.** `PlaybackUrlReusePolicy.PlanSwitch(current, now, currentWantsVpn)` returns
   `ResolveFresh` when the row has a URL, both routes are known and they differ - before any
   cached, unused-URL or probed-link branch. Unknown on either side is not gated, and a row
   with no URL stays `None`. Hosts pass `IStreamSwitchingService.CurrentWantsVpn`
   (`StreamSwitchingService` reads `LocalServiceConnection.WantsVpn`).
3. **Same rules as any fresh resolve.** The stream that is playing keeps playing while the
   fresh URL resolves (make-before-break); nothing is marked bad; no footage is replayed and no
   stale playlist is served.

Tests: `PlaybackUrlReusePolicyTests.PlanSwitch_*Route*` (Kernel),
`RouteGateSwitchBusinessRulesTests`, `SwitchBackRouteStampTests` (Playback), `LocalLanPlayServiceMpInfrastructureTests`
(`HarvestChip_IsStampedWith...`, `PlayResponse_IsStampedWith...`) and
`RefererHandlingTests.Apply_CopiesTheRouteTheResponseWasMintedUnder` (Streaming).

The same gate covers the other reuse paths: the warm pre-resolve cache drops an entry resolved under
the other route, and first play, Next preparation and the orchestrator's cached-URL path resolve again.
A bare URL from the API path is stamped with the route wanted when it was asked for. Tests:
`WarmPlaybackUrlCacheTests.Route_*`, `FirstPlayOpenStrategyTests.*OtherRoute*`,
`FirstPlayOpenBusinessRulesTests.Rule_ResolvedBeforeAUseVpnFlip_*`, `RouteGateContainerTests` (Hosting).

## Exit changes (Client#456)

Links and cookies can be tied to the address they were asked from.

1. **Exit generation.** `LocalServiceConnection.ExitGeneration` counts the ways out: a move to another
   server, a profile picked by hand, Use VPN on or off, another device's exit taken over, lost or
   moved. A blocked route is not one. The same server's tunnel started again is not one.
2. **Link reuse.** Every resolved link carries the generation it was asked under
   (`ResolvedUnderExit`). A cached, warmed, harvested or switch-back link from an earlier one is
   never attached, not even when the fresh resolve fails: that row is marked tried this cycle
   (nothing is reported or removed) and the next untried row is used, or the session says there is
   none. It ends for infrastructure reasons when the service cannot be asked.
   Moving on does not publish an index change (hosts attach on it), so the next row is resolved and
   attached once. An answer that arrives after the viewer has moved to another row is dropped.
   A watching device remembers the server it last watched through, so the same proxy leading to another
   server after a spell in the background counts as a new exit.
3. **The Find.** With no player open it is stopped and run again, and recent working and failed marks
   for hosts and pages are forgotten. A chain of starts, one row after another, counts as playing, so
   a move does not happen between a failed start and the next row.
4. **Exception to stable channel numbers: numbers may change, the order does not** (Jon,
   31 December 2026, Client#505). A game searched again after the exit changed, whether the Find was
   run again by itself or the viewer picked the match again, starts with an empty list and no tried
   rows, and follows the order its channels were listed in before (`StreamSwitchingService`):
   - Streams that were listed keep their order relative to each other, however quickly each answers.
   - One that has not come back leaves no gap.
   - One that was not listed goes after those that were, in the order found.
   - A stream is the same one by catalog page and chip, not by its link. A page that was hidden
     behind a channel takes that channel's place. When both answer on their own, the one the
     channel showed goes first.
   - Channels that merge take the earliest of their places, and a promoted duplicate keeps it.
   - A stream that answers late takes its old place, so the numbers after it move. The entry on
     screen stays current, its index is not published, and nothing is attached or reloaded. Next and
     Previous walk the numbers as they then stand.
   - A run stopped or empty does not lose the order. It is held for the last game searched only,
     while the app runs, and later searches of that game keep following it.
   - A search of the same game with no exit change in between is numbered as found, as before,
     unless that game is already following an order.
5. **An open player is not touched.** It is not stopped, reloaded or moved. The next switch or Next
   resolves afresh.
6. **Dropped streams are tested again with the player open** (Client#493). A row dropped from the pool
   whose link was asked through an earlier exit, whether it failed before or after the change, is asked
   for and probed again while the player stays open. Its tried and failed-feed marks are cleared. One
   that works rejoins the pool as a new number at the end, or in its listed place when the game is
   following an order (point 4), and nothing is attached or reloaded. One with no verdict is asked again
   as in the first pass, or rechecked while the CDN is unreachable. One that stays out is tested again at
   the next change. A VPN refusal stops the round without a status line; a row that was waiting for a
   CDN recheck and got no verdict keeps that recheck (also after a fault). With no player open the Find is
   run again instead (point 3).
7. **Switch-back asks for a new link** (Client#493). This is the one time option 2 asks LocalService
   for a link: when the watched stream's link is from an earlier exit, one is asked for before the next
   probe. The old link is not probed. With none to be had the stream counts as not answering and the
   schedule goes on. Good probes of the old link no longer count, also when the exit changes while the
   dwell runs out. A probe during which the exit changed counts as not answering too, so a 401/403/404/410
   from it does not cancel the return. Cancelling the watch (Next or a chip) cancels the link request. The pool
   row takes the new link only when the viewer is switched back. Known limit:
   played segments are remembered by host and path, so a new link on another host (or with its token in
   the path) is not trimmed against what was watched before the switch.

Tests: `DroppedStreamsAfterExitChangeTests` (Playback), `DroppedStreamRetestTests` (Streaming),
`SwitchBackAfterExitChangeEndToEndTests` (Hosting), `PlaybackUrlExitReuseTests` (Kernel), `PlaybackPoolCommandActionsTests`,
`SwitchBackRouteStampTests`, `ChannelOrderAfterExitChangeTests`, `ListedChannelOrderTests` (Playback), `ChannelOrderPoolMoveTests`, `ExitChangeSearchTests` (Streaming),
`VpnExitChangeEffectTests`, `VpnProfileSwitchTests` (Hosting).

## First play open + early Next capacity (`FirstPlayOpenStrategy`)

Cross-platform policy in Kernel (`FirstPlayOpenStrategy`). Android, Windows, and desktop
all execute it through `StreamResolutionOrchestrator` + `PlaybackUrlResolver` — do not fork
per OS. Tune the strategy type while experimenting.

The start row is the first healthy row (first come, first served). First play never waits for
other probes (Jon, 13 Nov 2026: "Yes, cut the startup drain and second /play"):

1. **Play the probed link.** When the row can play without a fresh `/play`
   (`PlaybackRacePolicy.NeedsFreshPlay` is false) or is already warm, the existing path runs.
   Otherwise, if `FirstPlayOpenStrategy.CanPlayProbedLink` (a link, not single-use, token not
   already expired), the start plays the link the find-phase probe returned
   (`StartKind.PlayProbedLink`): no second `/play`, no partner leg. A failed open re-`/play`s
   once (`PlayStreamAsync`).
2. **Fresh `/play` only when the link cannot be reused.** A cookie-bound or single-use-host
   link, or an expired token (`StartKind.ResolveRecommendedOpenFirst`): one Chromium `/play` (and
   playlist probe) for the start row; picture opens as soon as that leg is video or unverified.
   `StartPlaybackChain` pauses new finding starts at once (`NeedsFreshStart`,
   `ResolverRaceThrottle.BeginRace`) so this `/play` takes the next free slot; nothing is drained
   (`DrainOthersAsync` is no longer called).
3. **Next channel warms for Next.** On the fresh path, if the next channel in order also needs a
   fresh `/play`, it runs on the second slot into `WarmPlaybackUrlCache.PutUntil` and is **not**
   awaited for first picture. Immediate Next applies that warm as `UnusedResolvedUrl`
   (`PlanNextPrepare`) so every platform's `PlanSwitch` can `AttachCached`. After first play the
   prewarmer keeps the next `PrewarmDepth` rows in channel order warm
   (`IStreamSwitchingService.GetUpcoming`).
4. **Start empty / audio-only.** Report/remove as before. Prefer another pooled row that
   can play from cache; else await the partner warm leg and open that.
5. **Start infrastructure is terminal.** After `InfrastructureRetryPolicy` retries on the
   fresh start leg, LocalServiceUnavailable closes the start — do **not** `ReadyCachedRow` /
   partner-open as if empty/audio failed. Infrastructure is still not a stream verdict (no
   report/remove). Partner warm stays single-shot.
6. **Playback-priority window.** For `PlaybackPriorityTimeout` (30s) from first
   playback-chain start, `ResolverRaceThrottle.BeginPlaybackPriority` pauses find-phase
   `/play|/mp` only while a backup exists that the prewarmer still has to warm
   (`FirstPlayOpenStrategy.CountBackupsNeedingWarm`, `PlaybackPriorityHolds`). No backup at first
   play means finding carries on. Attach and prewarm use `MarkRaceLeg` so they still take slots.
   Logs: `[FirstPlayDelay] playback_priority_*`.
7. **Warm take order.** Always `TryTake` before `WaitForInFlight` (then take again) in
   orchestrator fresh resolve and `PlaybackUrlResolver` — a Kick must not block consuming
   a partner warm.
8. **Chromium stays capped at 2.** Same `ResolverRaceThrottle` as before.

Next, Previous, auto-advance and the prewarmer walk channel numbers in order (with wrap),
skipping only tried or failed rows. Tiers (High, Medium, finding) are for LocalService slot
scheduling only (docs/PROBE_SCHEDULING_RULES.md rule 1), not for which channel Next opens
(`StreamSwitchingService.GetUpcoming`, `PlaybackUrlReusePolicy.UpcomingInSwitchOrder`;
docs/PROBE_SCHEDULING_RULES.md rule 11). Channel numbers stay append-only, except as in "Exit changes".

`PlaybackRacePolicy` / `PlaybackUrlRacer` remain for playlist classification helpers
(`NeedsFreshPlay`, `PickPartner`, `LoserTakeBy`, `RaceLegState`). The blocking dual-leg
`RaceAsync` winner wait (and its 1.5s `RecommendedGrace`) is not used for first picture and has
no production caller.

Tests:
- Unit: `FirstPlayOpenStrategyTests` (PlanStart / DecideAfter / PlanNext / priority helpers)
- Business rules: `FirstPlayOpenBusinessRulesTests`, `StartupRaceBusinessRulesTests`
  (probed link plays without a second `/play`; single-use start takes one fresh `/play`;
  partner warm for Next; MP harvest; audio-only / empty fallbacks)
- Head start: `TopTierHeadStartTests`; timeline cases in `ProbeSchedulingScenarios` (rules 1, 11, 12)
- Warm take order: `PlaybackUrlResolverWarmTests.Bind_ExistingWarm_TakesBeforeWaitingOnInFlightKick`
- Also: `ResolverRaceThrottleTests`, `PlaybackRaceBusinessRulesTests`.

The first same-stream retry raises `PlaybackRecoverySignals.SameStreamRetryStarted` so the
prewarmer can refresh the next rows. That refresh takes a slot from the same cap.

---

## Same-stream recovery and infrastructure failures (31 Oct 2026)

Found in the 31 Oct 2026 Android TV and local-service logs (UK time): a 16:35:57 cascade that dropped and reported reachable streams; a techydeals row whose `/play` was sent twice (16:49:54 and 16:50:14) because our 20s timeout fired while the service was still resolving, then failed at 16:50:34; re-discovery from 16:51:43 to 16:53:03 after the endpoint was thrown away; and the same `working` sample sent twice (16:49:27 and 16:49:29).

### Error classes (`PlaybackPolicy.ClassifyPlaybackError`)

| Class | Examples | First step |
|---|---|---|
| `ConfirmedDead` | DNS failure (`UnknownHostException`), playlist 404/410, decoy or image segment, decoder init failure, "No m3u8 URL returned" | Report and switch now |
| `CdnUnreachable` | Connection refused, connect timeout (`SocketTimeoutException`), reset, TLS/SSL handshake, "network connection failed/timeout", HTTP 500/502/503/504, a Windows adapter source that did not build in time (`ManifestCreationTimedOut`; no same-stream retry, see "Windows attach") | Reload the same URL; when the budget is spent keep the row (see "CDN unreachable is never dead") |
| `TokenOrPlaylistInvalid` | 401/403/442, or a playlist body that is not HLS (`#EXTM3U` missing, manifest parse error). Windows often stamps `SourceNotSupported` for HTTP 403 (`0x80190193 Forbidden`) — classify as token reject, not format death. Soft live-HLS recover must **not** run when the cause chain carries these statuses (Bravia burned 5/5 BLW seeks on dying 442 segments). | **Malformed body + other healthy rows:** advance immediately (no fresh `/play` wait — Bravia 8 Nov 2026 Hadcrack closed to home after a black-screen scrape). **Sole row / 401/403/442:** one fresh `/play` (no same-URL reload). If that scrape is empty after a malformed body, advance immediately — do not burn multi-minute EmptyFreshPlay loops on a black screen |
| `Transient` | A bare "Source error", timeouts, segment 404 | Reload the same URL once, then a fresh `/play` |

Hosts must put the error-code name and cause chain into the Error message (`PlaybackPolicy.BuildEngineErrorMessage`); Android "Source error" alone classifies as Transient.

### Same-stream retry budget (`PlaybackSessionController`)

- Up to `MaxSameStreamRetries` (3) attempts per stream: attempt 1 of a transient error reloads the same URL; later attempts, and any token/playlist error, request a fresh `/play` (`RetryFreshResolve`) with backoff 0s / 1s / 3s.
- No `ReportFailed`, no pool removal and no advance while attempts remain. The snapshot shows `IsRecovering` and `SameStreamRetries`.
- The budget refills when the last retry was at least 90s ago (`SameStreamRetryWindow`). A recovered stream that flaps inside 90s keeps using the same budget.
- A health decline (buffering or bitrate window) gets one reload (`MaxHealthDeclineRetries`), then `ReportDeclined` and a switch.
- A burst of download failures uses one attempt, not the whole budget: the failure counter resets when a retry starts.
- An empty fresh `/play` during recovery of a stream that was already playing uses the normal budget plus `EmptyFreshPlayExtraAttempts` (2). A wedd/premium page often returns an unsigned playlist (no video bytes) and a signed one on the next scrape. When those attempts are used up the session moves on, clears the cached URL, and does not report or remove the row (1 Nov 2026: Liveverse was removed after two unsigned rejects). Exception: recovery started by a malformed non-HLS body (`#EXTM3U` / parsing manifest malformed) advances on the first empty scrape (4 Nov 2026 TV: four ~20s NotFound scrapes left a ~100s black screen).
- When the budget is spent, or the error is `ConfirmedDead`: report once, remove, advance. Close only when the healthy count (read live from the pool via `HealthyStreamCountProvider`) is zero.
- A stream that never started gets one fresh `/play` before it is dropped, unless the error is `ConfirmedDead`.
- A failed switch gets the same budget for its target before reverting to last-good (next section).
- User Next/Prev cancels recovery; the new stream starts with a full budget.

### Mid-play playlist reload strategy (14 Nov 2026)

A transitory mid-play playlist 503 (or a non-`#EXTM3U` body) used to be handed to the player as "this isn't a playlist", classified as `TokenOrPlaylistInvalid`, and — with another healthy row in the pool — advanced immediately (Hadcrack / 8 Nov Bravia rule). The same URL was often fine again a few seconds later.

Platforms already fetch playlists themselves (Android `UnwrappingDataSource`, Windows `AdaptiveMediaSource.DownloadRequested`, Linux `LinuxHlsLocalProxy`) before the player sees them. Recovery is therefore a shared strategy, not a player-engine change.

- Contract: `IPlaylistReloadRecoveryStrategy.Decide` on each mid-play playlist fetch (`status`, body, content-type, attempt). The coordinator (`PlaylistReloadCoordinator`) loops; platforms must not hand a rejected body to the player. A later option (temporary switch + auto-return) can be selected by name without changing those fetchers.
- Setting: `GamesApi:PlaylistReloadStrategy` (default `RetrySameUrl`). Unknown names fall back to option 1. Registered in `AddVardyParty`.
- **Option 1 (`RetrySameUrl`)**: mid-play only (the first attach of a URL is not retried). On HTTP 5xx or a non-`#EXTM3U` body, hold the player request and retry the same URL immediately, then after 1s (`PlaybackPolicy.SameStreamRetryBackoff`; the 3s slot is unused unless the cap is raised). Give up after `MaxSameStreamRetries` (3) consecutive bad reloads and surface a classified error (`CdnUnreachable` for 5xx / connect failure, `TokenOrPlaylistInvalid` for a persistent HTML/non-HLS body) so the existing session rules apply (`KeepCdnUnreachableAndMoveOn`, Hadcrack immediate-advance). 401/403/442 and playlist 404/410 give up at once — the same URL cannot help. Segments are unchanged.
- **Never re-show already-watched segments** (Jon, 14 Nov 2026: viewers call it "like the Matrix"). Prefer switching to another stream (option 2 keeps the left row recovering and can return, especially at higher resolution) over replaying a stale playlist or reloading a stuck one. Riding the live buffer forward until it runs out is fine; starting those segments again is not.
- Android, Windows, and Linux share the same mid-play abstractions: `IPlaylistReloadRecoveryStrategy` + `PlaylistReloadCoordinator` with `PlaylistReloadRequest.MidPlay`, and option 2 via `SwitchBackSession` / `SwitchBackLoop` / `SwitchBackRunner`. Only thin adapters differ (how each engine fetches or attaches). `MidPlay` never passes a last-good playlist and always uses the shared `PlaybackPolicy.PlaylistReloadHoldBudget` (2s). If the next retry delay would exceed that hold, the coordinator gives up as CDN-unreachable (`outcome=give-up (deferral budget)`) so the session can switch and option 2 can return. Across a session, give up after `PlaybackPolicy.PlaylistReloadGiveUpBudget` (12s) so a row of slow 503s is not retried by count alone.
- Prefer holding a fetch over failing the player while the live buffer can still play. Do **not** hold a player request long enough to stall it, and do **not** escape a stall by serving a last-good (stale) playlist (Jon, 14 Nov 2026: already-watched segments are "like the Matrix"). The 2s hold is short enough to avoid ExoPlayer `PlaylistStuckException` (TV 257 at 20:20:21: two 3–4s 503s stalled the picture for ~8s) and is well under the Windows AMS `DownloadRequested` engine deadline (`PlaybackPolicy.WindowsPlaylistDeferralBudget`, 8s). A mid-play Android `PlaylistStuckException` is escalated (not a MediaSource reload) so the session can switch; `BehindLiveWindow` still seeks forward to the live edge.
- Android must pass the real HTTP status, content-type and error body into the strategy. A 503 must not be logged as `status=0 content-type=n/a body=""`. `ManagedHttpDataSource` keeps the status (and a short error body) from the `HttpClient` response; `HttpStatusFromException` also reads `HttpRequestException.StatusCode` and "does not indicate success: 503" wording.
- Give-up and engine error messages keep `HTTP {code}` for 4xx/5xx so `ClassifyPlaybackError` remains a backstop if a bad body still reaches the player. A connection failure (`status=0`) or an empty 200/206 body is `CdnUnreachable` (`network connection failed` / no `#EXTM3U` parse wording). Platforms must not hand an empty or non-playlist body to the player on give-up — they throw / fail the request with that classified message.
- After give-up the player may keep playing from the live buffer for about `DesiredLiveOffsetSeconds` (25s) before surfacing an error (TV 257: give-up at 20:27:28, player error at 20:27:53). That gap is expected. If the eventual player error is a parse/`#EXTM3U` exception (Media3 retried the open and read an empty body), `ResolvePlayerErrorAfterPlaylistGiveUp` keeps the `CdnUnreachable` wording so `KeepCdnUnreachableAndMoveOn` retains the row for a recheck instead of `[Cycle] tried+failed`.
- Logs: `[playlist-retry] row="Match Wawes" attempt=N status=... content-type=... body="..." outcome=retry|serve|give-up` with a short sanitized body prefix (URLs and tokens stripped). `row` is the stream's overlay display name (platforms pass it into `PlaylistReloadSession`). Information only when `attempt>1` or `outcome` is not a first-try `serve`; a routine mid-play `attempt=1 status=200 serve` is Debug. A connection failure (`status=0`) is retried as `CdnUnreachable` and can recover on a later attempt.
- Tests: `PlaylistReloadRecoveryStrategyTests` (fake fetch + fake clock) and Linux `LinuxHlsLocalProxyTests` mid-play 503→200 / first-attach / three-503 cases.

### Mid-play switch-back (option 2, 14 Nov 2026)

When option 1 gives up, it is right to switch so video keeps playing. The left row stays in the pool with its channel number (CDN-unreachable is never tried+failed). Option 2 then re-probes **only that row's playlist** (no LocalService `/play`, except for a new link after an exit change, see "Exit changes"; a probe answering 401/403/404/410 cancels auto-return).

- Default combination: `GamesApi:PlaylistReloadStrategy` = `RetrySameUrlThenSwitchBack`. Set `RetrySameUrl` for option 1 only. Fetch-layer `Decide()` is always option 1.
- Probe schedule: 5s, 15s, then 30s / 60s / 120s backoff. After **2** consecutive `#EXTM3U` 200s, switch back automatically if this was the user-chosen / previous stream. Always switch immediately when its last known height is higher than the backup's; otherwise wait out a **30s** dwell on the backup (flap guard).
- Cancel auto-return if the user presses Next / Previous or picks another stream (`User next` / `User previous`). An automatic advance does not cancel it, whether the next channel's link is kept or asked for (Client#521): heads tell the shared code when the viewer pressed (`NotifyViewerNavigation`, or `MediaEngineEvent.UserNext`/`UserPrevious`). A kept link that is refused also leaves a pending same-stream retry running.
- There is nothing to return to once the left channel is on screen again: an advance that comes back round to it keeps its newer link, and the return is cancelled when it shows video on that link (Client#521; `SwitchBackLeftChannelTests`).
- Logs: `[switch-back] watching row="Match Wawes" after CDN unreachable`, `[switch-back] probing ...`, `[switch-back] returning to row="..." (better height 1080p>648p)`, `[switch-back] cancelled (User next)`.
- Tests: `SwitchBackSessionTests` (200→fail→switch→recover→switch back; flap/dwell guard; user Next cancels; loop attach).

### Overlay vertical resolution (14 Nov 2026)

The identity row / switch toast (`2/9 · V2 · Fubo US · 720p`) must never flash the previous stream's height after Next/Previous, a revert, or a retry. Playlist `RESOLUTION` (and catalog `Stream.Resolution`) is not a source for that label — those values can disagree with the picture.

- On any switch the host clears or ignores the last player-measured size immediately. The measured size is shown again only after the new attach confirms a picture (`OnVideoSizeChanged` / `NaturalVideoSizeChanged` / LibVLC `FormatGeneration`). `READY` alone is not enough: the player can still report the previous size.
- When LocalService hands the client a URL, the health check already HEADs (or ranged-GETs) a segment to decide Healthy. After a Healthy verdict, a sidecar reads the real height from the bitstream: one ranged GET of the first 64 KB (`SegmentPayload.ProbeBytes`) of the init (`EXT-X-MAP`) if present, otherwise the first media segment, then H.264 / HEVC SPS parse (`VideoBitstreamSize`). Bytes already fetched to classify image-wrapped / rejected bodies are reused and parsed immediately. Encrypted playlists (`#EXT-X-KEY` other than `NONE`) are skipped.
- This sidecar does **not** block the Healthy verdict or time-to-first-picture. It is one GET, no retry, and never changes health status. Finding still uses at most `MaxParallelStreams` (2) concurrent checks; the extra GET runs after the verdict, so it adds CDN traffic only for rows that already passed (typically a handful per game, not every failed find).
- During a switch the overlay may show the **target** row's probed height when one exists; otherwise nothing. Once the new picture is confirmed, the player-measured size replaces it.
- **Shared height settle:** `DecodedPictureSizeSettler` (`PlaybackPolicy.DecodedPictureSettle`, 1s) is used by Android, Windows, and Linux overlays. Windows `PlaybackSession.NaturalVideoWidth/Height` often reports 1920x1080 for 100–200ms (ExtremoTv and others) before the real decoded size arrives; the same first-sample flash is possible on the other engines. The host must not publish that first sample. Until a size stays unchanged for 1s, the overlay keeps the probed height (or shows nothing). A 1s tick covers the case where no further size event arrives. The settler is reset on every switch. Video confirmation (a picture exists) does not wait for settle.
- Logs: `[StreamHealthChecker] Probed bitstream size {Width}x{Height} for {Url}`.
- Tests: `VideoBitstreamSizeTests` (Annex B, MPEG-TS including a start code split across packets, fMP4 `avcC`, HTML rejected) and `StreamHealthCheckerBitstreamSizeTests` (HEAD path does not block, classify-bytes path parses in-hand prefix, encrypted playlists fetch no body, init MAP preferred). Chrome: `PlayerChromeTextTests` / `PlaybackChromePresenterTests` clear measured height on switch and show a probed target height. Windows settle: `DecodedPictureSizeSettlerTests` (1080p flash is not published; a size that stays for 1s is; reset clears).

### Failed switch: retry the target, keep it (31 Oct 2026)

At 20:26:04 and 20:26:20 UK on 31 Oct 2026, techydeals and 4Kstream were reported failed and dropped after one `#EXTM3U` blip during a switch. `FailSwitchAndRevert` used to report, clear and remove the target on any switch error. Rules (`PlaybackSessionController`; tests in `FailedSwitchRecoveryBusinessRulesTests`):

1. A switch error is classified like an established-stream error (`ClassifyPlaybackError`).
2. `Transient` or `TokenOrPlaylistInvalid`: the target gets the same-stream budget (attempt 1 of a transient reloads, others fresh `/play`). No report and no removal while attempts remain. The snapshot shows `IsRecoveringSwitch`.
3. Budget spent (including empty fresh `/play` results): revert to last-good with "Switch did not start - back to last good, stream kept." The target stays in the pool, unreported, and keeps its channel number. Its cached URL is cleared so the next visit runs a fresh `/play`.
4. `ConfirmedDead` at any point (first error or during a retry): report, clear, remove the target, and revert to last-good.
5. `LocalServiceUnavailable` during a retry: revert to last-good, no report, no removal, no Stop/Close.
6. Every revert also puts the pool index back on the last-good row (`IPlaybackCommandHost.RevertPoolIndexTo`, under index-switch suppression), so the channel shown matches what plays on every platform.
7. A first start (no last-good) is unchanged: fresh `/play` once, then drop and advance.

### Windows attach: bounded source create, failure classes and route (13 Dec 2026)

On Windows the engine does not take a playlist URL. `AdaptiveMediaSource` is built from the master playlist the managed client fetched, and the engine then downloads the variant and audio playlists itself. On 13 Dec 2026 a row whose variant playlists never answered (the machine could not reach that host directly, while the VPN exit could) held the switch lock for good, and every later Next queued behind it. Rules (`PlaylistAttachPipeline`, `BoundedAdaptiveSourceCreate`, `AdaptiveSourceRoutePolicy`, `ManagedPlaylistFetcher` in `VardyParty.Playback`; the Windows adapter only feeds them facts):

1. **One bounded create.** The master fetch, the cookie seeding and the source build run under one budget, and the attach always gets an answer inside it. `PlaybackPolicy.AdaptiveSourceBudget(anotherStreamIsPlaying)`: **15 s** (`AdaptiveSourceCreateTimeout`) for a first attach, **8 s** (`AdaptiveSourceSwitchCreateTimeout`) when another stream is already playing (a Next, Previous or chip pick), because the old picture stays up and a button that seems dead is worse than a quick give-up. Both stay under the 20 s Windows start failsafe. A create that blocks its thread, never completes, or finishes after the budget cannot hold the caller; a source that finishes late is released, not leaked. A newer switch (`IsStaleAttach`) abandons the create within one 200 ms poll.
2. **The switch lock is always released.** The Windows switch lock is held across the create, and the create always ends inside its budget, so a hung row costs at most its budget and the next switch runs.
3. **A timeout is CDN unreachable, never dead.** A create that does not finish in time raises `Adaptive source failed: ManifestCreationTimedOut`. `PlaybackPolicy.ClassifyPlaybackError` returns `PlaybackErrorKind.CdnUnreachable` for it (see "CDN unreachable is never dead"). It is not a malformed body (`IsMalformedPlaylistBody` is false), so it never arms the malformed-playlist recovery. A fresh `/play` names the same host, so there is **no same-stream retry and no fresh `/play`**:
   - **Switch** (another stream is playing): `RevertSwitchKeepingTarget`. The session returns to the playing stream at once; the target stays in the pool, keeps its channel number, and nothing is reported or removed. The pool index goes back to the playing row.
   - **First attach** (nothing established yet): `KeepCdnUnreachableAndMoveOn`. The row is kept and unreported (option 2 switch-back may return to it), its resolved URL is cleared, and the session advances to the next row. With no other row, or after a full lap with nothing playing, it closes with `PlaybackCloseReasons.CdnUnreachable`, which the orchestrator never reports.
4. **A parse failure is a malformed body.** `Adaptive source failed: ManifestParseFailure` means a playlist came back as something that is not a playlist (a 401 JSON, an HTML page). It classifies as `TokenOrPlaylistInvalid` and keeps the malformed-body rules: one fresh `/play`, never a same-URL reload, and a fresh URL identical to the one that just failed is not attached (`ShouldAcceptFreshAfterStartFailure`).
5. **Route rule: while the VPN carries playback, nothing for a stream leaves through another stack.** `AdaptiveSourceRoutePolicy.Choose(IVpnClientTransport.IsActive)` picks the route once, when a create starts. `IsActive` is also true for the fail-closed dialer, so a VPN that is down but still owed traffic counts as on.
   - **VPN on (`ManagedClient`):** the engine's own playlist requests are answered by `ManagedPlaylistFetcher` through `ManagedAdaptiveHttpFilter` and the Media client: the VPN, the shared cookie jar and the DoH-aware handler, like Android and Linux. **Fail closed:** an error is raised to the engine and is never retried through the engine stack. Only GET and HEAD are routed. `Accept-Encoding` is not forwarded (the managed handler negotiates and decodes gzip/deflate), and a body over 4 MiB (`ManagedPlaylistFetcher.DefaultMaxBodyBytes`) is refused. No cookie seeding is needed.
   - **VPN off (`EngineStack`):** the engine keeps WinRT networking, and `PlaylistCookieSeeder` copies the playlist host's session cookies from the shared jar (and the row's `Cookie` header) into the WinRT cookie store first. Seeded cookies expire after 10 minutes.
   - **Accepted window:** the route is not re-checked during a create. If the VPN comes up inside the 15 s or 8 s budget, that one source finishes on the engine stack. Every create after it, and every segment and mid-play playlist (`DownloadRequested`, always managed), is on the managed route. Re-checking and discarding a playable source for a window of seconds was weighed and not built.
   - **Cookies across routes:** `PlaybackCookieJar` is emptied whenever `IVpnClientTransport.Changed` fires (the VPN turned on or off, or its exit changed, including a watched exit moving server with the route left in place; see "Exit changes"), so a session cookie minted through one egress address is not replayed through another. A handler built with cookies off ignores the shared jar.
6. **Logs name a host and a short hash, never a URL.** Every attach, create, route and managed-fetch line is built by `AttachLogMessages`: `source=host/hash8` and `feed=hash8`, plus the switch id, channel, row and chip. No query, token, cookie name or cookie value; free text that may hold a URL goes through `LogRedaction.RedactUrls`. Tests: `AttachLogMessagesTests`.

```mermaid
flowchart TD
  attach[Attach: BeginAttach] --> lock[Switch lock]
  lock --> route{VPN transport IsActive?}
  route -->|yes| managed[ManagedClient: engine playlists via ManagedPlaylistFetcher, fail closed]
  route -->|no| engine[EngineStack: cookies seeded, WinRT networking]
  managed --> create[Bounded create: 15 s first, 8 s switch]
  engine --> create
  create -->|source built| ready[Hand source to the player, Ready on first picture]
  create -->|ManifestParseFailure| parse[Malformed body: one fresh play, never the same URL]
  create -->|ManifestCreationTimedOut| timeout{Another stream playing?}
  timeout -->|yes: switch| revert[Revert to playing stream, target kept, unreported]
  timeout -->|no: first attach| move[Keep row, unreported; advance or close CdnUnreachable]
  create -->|newer switch| abandon[Abandoned, source released]
  ready --> release[Release switch lock]
  parse --> release
  revert --> release
  move --> release
  abandon --> release
```

Tests: `BoundedAdaptiveSourceCreateTests`, `PlaylistAttachPipelineTests`, `AttachSwitchSequenceScenarioTests` (the 13 Dec log replayed over the real session controller), `ManagedRouteSwitchScenarioTests`, `ManifestCreationFailureBusinessRulesTests` (timeout classification, first attach vs switch, parse failure), `ManagedPlaylistFetcherTests` (fail closed, header and size rules), `AdaptiveSourceRoutePolicyTests`, `PlaylistCookieSeederTests`, and in Hosting `PlaybackMediaClientSessionGateTests` / `DualStackSocketsHttpHandlerTests` (shared jar, cleared on a route change).

### Audio-only streams (31 Oct 2026, v224)

On the Android TV on 31 Oct 2026 a premium261 feed played sound with no picture (0x0, a looping AAC segment). ExoPlayer raised READY, so the session reported it working and made it last good; every failure then reverted to it and Next kept landing on it. Rules (`PlaybackSessionController`, `PlaybackPolicy`; tests in `AudioOnlyLoopGuardBusinessRulesTests`):

1. **Video confirmation (every platform).** `EnableVideoConfirmation()` is on for Android, Windows, and Linux (same `PlaybackPolicy.NoVideoTimeout`, 8s). Ready alone is "established, not working". The host raises `MediaEngineEvent.VideoProbe(generation, hasVideo)` on Ready, on the first rendered frame or a non-zero video size, and on a periodic tick until confirmed. The first probe with video after Ready sends `ReportWorking` once and sets last good. Windows still has a separate 20s attach-to-Playing AMS failsafe; the 8s no-picture clock starts only after Playing/Ready.
2. **No picture = stream failure.** `NoVideoTimeout` (default 8 s, configurable) after Ready with no video fails the stream with `"No video (audio only)"`: reported failed (never working), its feed is marked failed, no same-stream retry. It reverts to an eligible last good on another feed, otherwise advances to an untried stream, otherwise stops.
3. **Apple keeps confirmation off.** Ready still reports working and sets last good on iOS/Mac Catalyst; those hosts do not raise `VideoProbe` yet. Vardy Party does not ship there.

On Android the player log also records `First frame sent to the surface` once per attach, and one `Picture snapshot` line about 8s after the first picture signal (Client#383). Neither shows that the viewer saw a picture, and neither changes playback.

### No loops (31 Oct 2026, v224)

1. **Revert eligibility.** Last good is only ever a stream that showed video (rule 1 above) and whose feed has not failed this cycle. A stream that fails clears last good when it is the last good stream or the same feed.
2. **Tried this cycle.** A stream that fails for a stream reason is marked in the pool (`IStreamSwitchingService.MarkTriedInCycle`) for `FailedInCycleTtl` (2 min). A failure that is not a token/playlist error also marks its **feed** (m3u8 identity key, including proven-mirror aliases), so every row resolving to it is skipped. Token failures mark the row only, so a promoted fallback with its own token still plays. Video confirmation clears the marks. Marks never remove a row or change a number.
3. **Resolved-URL identity (Rule 3).** After `/play` (or with a reusable cached URL), a target whose `M3u8IdentityKey` is a feed that failed this cycle is a duplicate: on auto-advance it is skipped and dropped inheriting the failure (`NotifyDuplicateOfFailed`, no extra report); on Next/Prev/chip it is marked, the index goes back to the playing row and the session moves on. A target resolving to the feed already playing on another row is skipped the same way (unless forced), whether the link was just asked for or was kept from earlier, on every host (Linux: Client#521), also when no row holds the playing address any more and the feed is the one on the row whose picture is up (Client#516).
4. **Next only goes to untried streams.** `SwitchToNextStream`/`SwitchToPreviousStream`/`GetNextHealthyStream`/`WouldWrapOnNext` skip marked rows; with no marks the index arithmetic (and wraparound) is unchanged. "Untried" means not failed or skipped this cycle; streams that played fine earlier stay eligible. A row left only as too slow is the exception for the viewer: their Next or Previous goes to it (`NoteViewerNavigation`, Client#551), and it is skipped again once they press on or it is left again. A press onto one whose link was cleared asks for a new one, and moves on if there is none.
5. **Nothing untried.** User Next/Prev stays on the current stream with the toast "No other working stream right now". Something is untried for Next or for moving on only when another numbered channel is: a duplicate or newer answer hidden behind the current channel is reached only by removing it, so it is never announced as a move (Client#517). A switch that fails with nothing untried puts the index back on the row whose picture is up, also when no row holds the playing address any more (`IStreamSwitchingService.RowOnScreen`, Client#471), so a newer answer for the failed channel is not shown without being attached. It does the same before moving on to another untried row, so the advance starts after the stream on screen and never attaches it again (Client#483). When no row holds the playing address, the channel of the row last handed to the player is used, even before it has shown video, and only then the row on screen (Client#517; `MovingOnReachesARowBusinessRulesTests`). A channel the session has already moved on from as CDN unreachable is not one to return to: moving on may reach it again, and with nothing untried and no picture up the session ends. Whether an address is already in the player is one shared decision (`PlaybackSessionController.IsInPlayer`), never true of such a channel, and its address is attached again without force. While nothing is in the player, a switch onto a channel holding no link asks for one, whatever playback headers it has (`PlaybackPoolCommandActions.PlanSwitch`). The return never attaches: it does not publish the pool index (`ReturnIndexTo`) (`FailedSwitchReturnsToPictureBusinessRulesTests`). An automatic advance with nothing untried goes back to an eligible last good, otherwise closes with `"No working stream right now — retrying in background"` (testing resumes). Back always closes the player.
6. **Infrastructure failures never mark or drop** a stream (unchanged).
7. Logs: `[Cycle] tried+failed: <channel url> feed=<bool> (<reason>)`, `[Cycle] Next: no untried stream`, `[NativeVideoActivity] Video confirmed (first frame|size WxH)`, `Skipping <channel>: Same feed as ...`.
### Local service (`LocalLanPlayService`, `LocalServiceEndpointCache`)

- `ResolveM3U8UrlAsync` returns `null` only when the service answered with no playlist (a stream failure). Infrastructure failures throw `LocalServiceUnavailableException` with `EndpointUnknown`, `CallTimeout` or `ConnectionFailed`.
- Exactly one `/play` (or `/mp`) per resolve. The old "invalidate and call `/play` again" path is gone.
- Single-flight per stream (url, stream name, strategy, source): concurrent callers share one call. One caller cancelling does not cancel the others; a caller arriving after the last waiter cancelled starts its own call.
- The endpoint is kept. After the 120s TTL the cache returns `Stale(lastGood)` and probes in the background; a failed probe keeps last-good. Only `Invalidate()` forgets it, after 3 consecutive connection failures. Any HTTP answer resets the count. `IsAvailableAsync` no longer invalidates; it probes for a moved service.
- Discovery misses are cached for 1s (was 5s) and discovery retries after 1s and 2.5s.
- A stream whose `/play` timed out is marked slow for 10 minutes and gets double the timeout (capped at 120s) next time. The base timeout is never below 65s (see "`/play` timeout budget").

### Resolver and orchestrator

- `StreamResolver` retries `LocalServiceUnavailableException` after 2s and 5s; then the row is `StreamResolutionStatus.Deferred` ("Waiting for local service...") with no siblings.
- `StreamResolutionOrchestrator` never reports a Deferred row and never waits on it for first play; it is re-queued after 5s and 15s. Rows still deferred set `StreamResolutionOutcome.DeferredStreamCount`; with no healthy stream the outcome is `LocalServiceUnavailable`, not "no working streams", or `LocalServiceSlow` when every such row only ran out our own wait on a service that still answers (Client#432).
- A `/v2` request still open after the re-queue passes is waited for beside the dead-end message, the sweep and the CDN rechecks, and its rows are asked again when it answers. A stream found meanwhile does not end the wait (it can still fail to open), and a player that gives up as CDN unreachable is rechecked without waiting for it. An answer that landed after the last ask is still read. A playback that ends because the local service gave no verdict (unavailable or slow) does end the wait and drops the open request, so the result is not held behind it. That applies in a live game too, where the sweep keeps the search open: its asking again is then the only way the page is read. A stream that starts before the lost playback is noticed keeps the answer wanted. The pool-row recheck and the CDN-deferred rechecks run side by side. While nothing plays they share one status line: the rows of both, and the nearer of their next checks. The pool-row recheck also covers a stream the sweep found later, and the rows of a second give-up join the recheck already running, at its current step of the back-off. A give-up after the game has left the live window is counted, not rechecked. Leaving the game cancels the request.
- Healthy rows are reported `working` (was `unknown`).

### Why a row is `Deferred` because of the local service

None of these is a verdict on the stream: the row is never `Failed`, never reported and never counted as tested.

| `StreamDeferReason` | When | Asked again |
|---------------------|------|-------------|
| `LocalService` | The service did not answer (restarting, timed out, refused connection, 5xx) | Yes: 2s and 5s in the resolver, then the orchestrator re-queue |
| `ServiceNotReady` | It answered a retryable 503 (browser still installing), or `/health` says `browserReady=false`, in which case `/play` is not sent | Yes: after the service's `Retry-After`, bounded to 1-30s (5s when it sends none); the status line says the service is starting |
| `VpnRefused` | It has no live VPN exit for a Client that wants VPN | No: the walk stops at the first one |
| `LocalServiceRefused` | It said no for good (V2 disabled or not registered, Client not authorised) | No |

`browserReady` is remembered per endpoint and dropped when that endpoint's health call fails; an older service that does not send it is treated as before.

### `/mp` harvest (`LocalLanPlayService`, `V2HarvestSession`)

- Only "the service answered and found no playlist" is a verdict (`null`): a 2xx with no URL, NDJSON `error` with a 4xx (e.g. 404 "M3U8 not captured from MP page."), or a plain 4xx other than 401/403.
- Infrastructure fails the harvest with `V2HarvestSession.Fail`, and waiters with no playlist throw `LocalServiceUnavailableException`. Labels that already have a playlist still get it. A failed harvest is never reused.
  - HTTP 5xx or NDJSON `error` with a 5xx (e.g. 500 "mp play execution failed") → `ServiceError`.
  - Our 330s harvest timeout → `CallTimeout` (or `ConnectionFailed` if `/health` is also down).
  - Connection failure → `ConnectionFailed`.
  - 401/403 → `Unauthorized` (also on `/play`).
  - 503 "V2/MP scrape disabled on this local service" → `MpDisabled`. The client remembers it per endpoint for 60s (`MpDisabledMemory`), so other MP rows in the sweep are answered locally without a POST. The row is "unavailable here", not dead. The client never turns V2/MP on.
- `MpDisabled` and `Unauthorized` are not retryable (`IsRetryable` false): the resolver defers them at once, without the 2s/5s retries.
- **One harvest per app (13 Nov 2026).** `ILocalLanPlayService` is a transient typed HttpClient, so the resolver, `ApiService` (switch re-resolve) and the prewarmer each had their own `LocalLanPlayService` and their own harvest; a second `POST /mp` for the same page got nothing from LocalService and failed "sent nothing for 30s". The `/mp` lane state lives in the singleton `V2HarvestHub`, so every instance joins the running harvest (`LocalLanPlayServiceMpInfrastructureTests.Rule_TwoClientInstancesSharingTheHub_JoinOneHarvest_OnlyOnePostMp`).
- **A harvest is valid only for its route, LocalService and time (15 Dec 2026).** A V2 harvest (chips, playlists, rewritten segment URLs and their tokens) answers only while all three hold: the same route (the VPN wish it started under), the same LocalService, and under `V2HarvestSession.VerdictMemory` (60s, counted from the **end** of the harvest; a harvest still running has no age bound until the 330s cap). Otherwise the next V2 ask retires it and does a fresh `POST /v2`: nothing is replayed, no stale playlist is served and nothing is marked dead (it only retires more than before).
  - The LocalService identity is app-wide, not per instance: `SharedLocalServiceState` on the `V2HarvestHub` singleton holds the endpoint cache, the instance id of the last **accepted** announcement and a loss epoch (repeated connection failures, a moved service, a rediscovery, a trust reset). Instances never compare private counters.
  - The instance id is recorded only after the endpoint policy accepts an announcement, so a pin-refused host, a cleartext-only reply or a second LAN host cannot flip the identity and retire a good harvest.
  - LocalService names itself by machine name and `/health` has no process marker, so a restart on the same endpoint that the Client never sees as a loss is bounded only by the 60s. No protocol marker is invented.
  - Cost: one extra Chrome scrape per page per 60s on the sweep path (the same trade as the confirmed-empty note below). Each reuse decision for a finished harvest is logged at Information (age, route, identity matched; no URLs or tokens).
  - Tests: `V2HarvestReuseDecisionTests` (decision table), `SharedLocalServiceStateTests`, `V2HarvestIdentityBusinessRulesTests` (two instances over one hub; refused, cleartext and second-host announcements; a same-endpoint restart through the real announcement parse; e2e against a fake LocalService on 127.0.0.1).
- **Confirmed-empty pages stop being re-asked (explicit exception, 4 Dec 2026).** See "Confirmed-empty `/mp` pages" below.
- **Late joiners get their own wait.** A chip waiter's stall deadline counts from `max(last progress, when it joined)`, so a caller arriving after a silence is not failed instantly (`V2HarvestSessionTests.WaitForAsync_NamedChip_JoiningAfterASilence_GetsItsOwnWait_NotAnInstantFailure`).

### Confirmed-empty `/mp` pages (4 Dec 2026)

While fewer than two streams work, the live asks (`PriorityAskV2PagesAsync`, `SweepNewlyOnlinePagesAsync`) re-ask every catalog page each `ScanFloor` (30s, shorter near kickoff), because a page can come online later (rule 15 in `docs/PROBE_SCHEDULING_RULES.md`). Once `V2HarvestSession.VerdictMemory` (60s) lapses, each ask is a fresh `POST /mp` headless-Chrome scrape. For a page that has no player at all (for example a match mirror showing "No Data") that repeated for the full 4h `GameStillOpen` window and `StartAsync` never reached "No working streams found".

**Exception to "a page that answered no playlist stays on the scan path".** A page is *confirmed empty* when LocalService loaded it cleanly and the `/mp` stream ended with `reason: "no-player"` (`V2PlayEvent.ReasonNoPlayer`), with no chips listed and no playlist captured. That is a verdict on the page, so neither live ask asks it again for the rest of the session.

The exception is deliberately narrow:

| Outcome | Class | Live asks |
|---------|-------|-----------|
| `no-player`, no chips, no playlist | **Confirmed empty** (Failed + `ConfirmedEmpty`) | Never re-asked this session |
| Captcha (`captcha-unsolved`, `captcha-run-cap`), plain "M3U8 not captured" 404 | Ordinary miss (Failed) | Re-asked on the normal scan path |
| CDN unreachable, HTTP 5xx, `CallTimeout`, `ConnectionFailed`, service unreachable | Transient / infrastructure (Deferred) | Unchanged: retried, rechecked on the CDN back-off, never dead |

Owned in Core/Streaming only; hosts and platform adapters learn nothing new:

```mermaid
flowchart LR
    LS["LocalService POST /mp<br/>error reason no-player"] --> H["V2HarvestSession<br/>IsConfirmedEmpty"]
    H --> L["LocalLanPlayService<br/>M3U8Response.ConfirmedEmpty"]
    L --> R["StreamResolver<br/>Failed + EnrichedStream.ConfirmedEmpty"]
    R --> O["StreamResolutionOrchestrator<br/>confirmed-empty set"]
    O --> P["LivePageRefreshPolicy.PagesToAskAgain<br/>(confirmedEmptyPages)"]
    P --> A["PriorityAskV2PagesAsync"]
    P --> S["SweepNewlyOnlinePagesAsync"]
```

- `V2HarvestSession.IsConfirmedEmpty` is true only for a finished, fault-free harvest whose reason is `no-player` and which has no chips and no playlist. `LocalLanPlayService.HandOverAsync` then answers with `M3U8Response.ForConfirmedEmptyPage()` instead of a bare `null`.
- `StreamResolver` keeps the row `Failed` (it is still reported `failed` as before) and marks `EnrichedStream.ConfirmedEmpty`.
- `StreamResolutionOrchestrator` records the page (by normalized URL) from the first pass, the re-queue passes, the priority ask and the sweep, and passes the set to `LivePageRefreshPolicy.PagesToAskAgain(..., confirmedEmptyPages)`, which mirrors `waitingOnCdnRecheck`.
- With nothing askable and nothing waiting on the CDN recheck, the sweep and the priority ask stop and `StartAsync` ends with "No working streams found". Other pages keep being asked as before.
- A new session (or a new `StartAsync`) asks the page again.

Tests: `V2HarvestSessionTests` (`IsConfirmedEmpty` cases), `LocalLanPlayServiceMpInfrastructureTests` (`V2NdjsonNoPlayer_*`, other misses and a 5xx are not flagged), `StreamResolverTests` (`..._ConfirmedEmptyPage_MarksFailedAndConfirmedEmpty`), `LivePageRefreshPolicyTests` (`PagesToAskAgain_*ConfirmedEmpty*`), `StreamResolutionOrchestratorTests` (`Sweep_ConfirmedEmptyV2Page_*`, `Sweep_PlainFailedV2Page_*`, `PriorityAsk_ConfirmedEmptyV2Page_*`).

### First start and in-player fresh `/play` (`ApiService`, `InfrastructureRetryPolicy`)

- `ApiService.GetM3U8UrlAsync` and `ResolveM3U8ForPlaybackAsync` rethrow `LocalServiceUnavailableException`. Other exceptions still return `null`.
- One rule for every host, `InfrastructureRetryPolicy` (Kernel): a retryable infrastructure failure on a fresh `/play` is asked again after 2s, 5s and 15s. Non-retryable failures skip the waits.
- First start (`StreamResolutionOrchestrator.PlayStreamAsync`): when the retries run out, on the fresh resolve or on the fresh retry after a failed cached URL, playback returns `PlaybackCloseReasons.LocalServiceUnavailable`, or `LocalServiceSlow` ("Local service has not answered yet") when what ran out was our own wait (`InfrastructureUnavailableException.IsServiceSlow`, worded by `PlaybackCloseReasons.For`). The orchestrator then sends no `failed` report, does not call `RemoveCurrentStream`, does not try the next row, and sets `StreamResolutionOutcome.LocalServiceUnavailable`, or `LocalServiceSlow` for the slow case.
- In the player (`PlaybackPoolCommandActions.RetryFreshResolveAsync`, used by the failed-start retry and same-stream recovery on Android, Windows, Linux, iOS and MacCatalyst): the same waits apply, and the retry is dropped if the viewer moves on. When the retries run out it calls `PlaybackSessionController.NotifyFreshResolveInfrastructureUnavailable`.
  - That method stops and closes the session with "Local service unavailable: ..." or "Local service has not answered yet: ...".
  - It sends no `ReportFailed`, does no removal, does not advance, and resets the same-stream budget.
  - It does not advance because the next row needs the same service, and a no-remove advance could bounce between rows.
- A Next-button resolve (`HandleNextStreamRequestedAsync`) that hits infrastructure shows "Switch failed - local service unavailable" (or "... has not answered yet") and keeps the current stream. The Android one-shot switch treats it like "no URL": it stays on the playing row and puts the index back.
- Prefetch and the prewarmer already swallow failures. They never report or drop a row.
- LocalService's own `/v2` time limit (status 504, reason `time-limit`, as an HTTP status or an `error` line) is the same as our wait running out: `CallTimeout`, so slow, not unavailable. Chips already sent stay usable.
- The Client sends `X-Vardy-V2-Progress: 1`. `progress` lines only change what the searching and waiting status shows (queued behind another search, or resolving) until the request is answered; they restart no seed or stall clock. A LocalService that sends none behaves as before.

### Known limitations

- `/play` 5xx is still a stream verdict (`null`), unless the body shows the CDN could not be reached (`LocalServicePlayFailure`: 504, a Chromium connect/TLS error, or media requests that failed to connect or never answered). LocalService passes the scrape plugin's status through, and also returns 500 for its own exceptions, so the client cannot otherwise tell the two apart. This needs a distinct LS status or an error code.
- Errors from remote compute (the paired relay) are not classified. They surface through `LastRemoteComputeError`.
- `/mp` 400s (bad pop/DoH headers) still count as a miss.

## CDN unreachable is never dead (31 Oct 2026)

From 19:02 to 19:44 UK time on 31 Oct 2026 the MSI's IP was blocked by the CDN. 27 lshls rows plus durrfity, 643t8a, nothintd and instreams were marked dead and reported; every one was Healthy again after 19:52. A host we cannot connect to says nothing about the stream. Rules (`CdnReachabilityPolicy` in Kernel; tests in `CdnReachabilityPolicyTests`, `CdnUnreachableBusinessRulesTests`, `CdnUnreachablePlaybackBusinessRulesTests`):

1. **CDN unreachable** = connect timeout, connection refused or reset, TLS failure, on the manifest or on a segment; a manifest HTTP status other than 2xx/404/410 (403, 5xx); or a LocalService `/play` that could not reach the CDN (`LocalServicePlayFailure`: HTTP 504, a `net::ERR_CONNECTION_*` / `ERR_TIMED_OUT` / `ERR_SSL_*` / `ERR_CERT_*` error, or a media-like `diagnostics.failedRequestHosts` entry with such an error or with requests still pending).
2. **Still dead** (Failed, reported, dropped): manifest 404/410 (`StreamHealthStatus.ManifestNotFound`), "M3U8 not Found" with no connect evidence, decoy or non-video segments and segment HTTP errors (`SegmentUnreachable`), empty or invalid manifests, and DNS `NAME_NOT_RESOLVED` / `UnknownHostException` (`HostNotResolved`). DNS stays dead by choice: a name that does not resolve is almost always a retired or fake host, and keeping it would recheck it all game.
3. Health check (`StreamHealthChecker`): transport exceptions go through `CdnReachabilityPolicy.ClassifyTransportFailure` (DNS → `HostNotResolved`, connect/TLS/timeout → `CdnUnreachable`); anything else keeps the old status. The caller cancelling is no verdict.
4. Resolver (`StreamResolver`): `CdnUnreachable` or `ManifestUnreachable` health, or `LocalServiceUnavailableException(CdnUnreachable)` from `/play`, makes the row `Deferred` with `DeferReason = CdnUnreachable` and the message "CDN unreachable, rechecking". No 2s/5s infrastructure retries (`IsRetryable` false).
5. Orchestrator (`StreamResolutionOrchestrator`, `CdnUnreachableRecheckLoop`): a CDN-deferred row is never reported and never dropped. It is rechecked after **2 min, then 5 min, then every 10 min** (`CdnReachabilityPolicy.RecheckDelays`) while the game is live; while the viewer has fewer than two playable streams the first **5** rechecks (`CdnReachabilityPolicy.NoBackupBurstAttempts`, 2.5 minutes in all) wait **30s** each, then the same 2 min / 5 min / 10 min ladder applies even with no backup (Jon, 13 Nov 2026, short first recheck; 2 Dec 2026, "Option B - bounded 30s burst then ladder", `CdnReachabilityPolicy.FirstRecheckWithoutBackup`; risk accepted: the 2-minute wait was chosen after the 31 Oct 2026 IP block, so a sooner recheck could prolong or trip a block, which is why the burst is capped and not 30s for the whole game; once a backup exists the ladder applies by attempt number) (`ShouldKeepRechecking`: not finished, and within 4h of kick-off). Rechecks run alongside playback. A row that comes back Healthy goes through the normal accept path: reported `working`, appended to the pool, stable channel number; if nothing is playing it starts playback. A recheck that now proves the row dead reports it as usual. With no healthy row at the end the status is "CDN unreachable, rechecking" (`StreamResolutionOutcome.CdnUnreachableStreamCount`).
6. Player (`PlaybackPolicy.ClassifyPlaybackError` → `PlaybackErrorKind.CdnUnreachable`): retried like `Transient` (reload first, then fresh `/play`). When the budget is spent, on an established stream or a first start, `PlaybackSessionController` keeps the row: no `ReportFailed`, no `RemoveCurrentFromPool`, its resolved URL is cleared, and the session advances to the next row. With one row, or after a full lap of the pool with nothing reaching Ready, it closes with `PlaybackCloseReasons.CdnUnreachable`. `PlaybackResult.IsLocalServiceUnavailable` is true for that reason, so every orchestrator and host path treats it as no verdict.
7. When the player gives up on its last row(s) as CDN unreachable (`PlaybackCloseReasons.CdnUnreachable`), the orchestrator puts every row still in the pool on the same background recheck (2 min, 5 min, then every 10 min while the game is live; the 30s first recheck does not apply here, since every pool row is failing at once, the pattern of an IP block). A row that comes back healthy is reported `working` and playback restarts on that same pool row (same channel number, fresh `/play`); a recheck that proves the row dead (404/410, decoy, DNS) reports and drops it; a row still unreachable waits for the next round. Nothing is reported or dropped for being unreachable. Tests: `CdnUnreachablePoolRecheckTests`.

## `/play` timeout budget (31 Oct 2026)

The client `/play` timeout must outlast LocalService's own final wait, or the client gives up (and asks again) while the service is still finishing. `LocalServicePlayBudget` (tests in `LocalServicePlayBudgetTests`):

- LocalService final wait = page.goto timeout 30s + settled-playlist wait 5s = **35s**.
- Margin 30s, so the base client timeout is **65s** (`MinimumPlayCallTimeout`). A configured `M3U8CallTimeoutSeconds` below that is raised to it; a larger one is kept.
- A stream that hit our timeout in the last 10 minutes gets double the base, capped at **120s** (`MaxPlayCallTimeout`). The slowest V1 path observed is about 70s, which the doubled timeout covers.
- `/mp` harvests keep their own 330s timeout.

## Scores ticker modes (19 Dec 2026)

The in-player ticker cycles four modes (Core `ScoresTickerPolicy` / `ScoresTickerText`; platforms only render). Every head builds its list with `ScoresTickerGames.ForTicker`.

- **In-play** (same league / all leagues) and **Upcoming** use the live API snapshot only.
- **Finished** means games the API listed today that have since finished with a score (`ScoresTickerPolicy.IsFinishedWithScore`: not postponed, no shootout in progress). The API drops a match when it finishes, so `TodaysApiGames` remembers every API-listed game for the day and `EnrichedGameService` keeps enriching dropped ones with BBC, so a late full time still gets its score. BBC fixtures the API never listed are never shown.
- **Day boundary:** the BBC window day (`BbcFixtureSchedule.GetWindowDay`): before 02:00 UK is still yesterday. The memory clears at rollover. A game from last night still listed by the API just after rollover counts as today's until the next one.
- **Dedupe:** a live row wins over a remembered one. Rows are the same match if the raw API pair or the BBC pair matches, so an API team relabel does not show a match twice.
- **In memory only:** a restart forgets earlier finishes.
- `FinishedGameGrace` (30 minutes) is homepage-only and does not affect the ticker.

## Known remaining work

| Item | Status |
|------|--------|
| Failed switch revert vs advance | Unified in session (locked by `PlaybackUnificationRulesTests`) |
| Soft decline / download-failure threshold | Session; Windows/Linux now raise Metrics |
| Health URL key (page vs M3U8) | Reporter prefers page via `ResolveReportUrl` |
| Dual entry Home vs `/player` | Removed with Blazor UI — single host path uses orchestrator pool |
| God-file chrome (overlay/ticker/keys) | Partial sheen; ticker filter/cycle is Core `ScoresTickerPolicy`; shared `PlaybackChromePresenter` binds Android/Windows/Linux; Linux composites LibVLC frames into Avalonia Image so MAUI chrome paints on the picture |
| Linux Avalonia playback chrome | Done — `LinuxHomePage` + `PlaybackChromePresenter` over composited `VideoHostView`; Close/match toast float on the picture |
| Linux host-window fullscreen | Done — Avalonia `WindowState.FullScreen` (or Maximized via `VARDYPARTY_LINUX_FULLSCREEN_AS_MAXIMIZED`); Escape: dismiss chrome → exit fullscreen → close; reserved Close/match-toast row kept |
| Linux stream audio (WSL + Ubuntu) | Hardened — default `--aout=pulse`, live/network caching from `PlaybackPolicy.LibVlcNetworkCachingMs` (4s desktop; 12s WSL test-host), SoundFlow yield-before-session + 75 ms attach-path handoff settle (`Task.Delay`), audio-track ensure + env diagnostics. **Field verify on WSL/Ubuntu still required** (see `LINUX_SUPPORT.md`). |

---

## Implementation backlog (suggested order)

1. ~~Freeze this doc; add unit tests for `PlaybackPolicy` decisions.~~
2. ~~Shared session controller; Android calls it from ExoPlayer listener.~~
3. ~~Windows/Linux call same controller; delete duplicated Recover* locals.~~
4. ~~Health reporter prefers catalog/page URL over M3U8.~~
5. Slim `NativeVideoActivity` / `WindowsVideoPlayerService` chrome into partials (overlay, ticker, keys). Linux composited chrome landed (`PlaybackChromePresenter` + LibVLC software frames).
6. ~~Align or retire `VideoPlayer.razor` failover behavior.~~ (deleted with Blazor)
7. Optional: dump session event JSON next to logcat for agent observation.
8. ~~Linux stream audio reliability (WSL + Ubuntu) — aout / SoundFlow yield / Pulse-PipeWire (Phase 3b).~~ Code hardened; field verify checklist in `LINUX_SUPPORT.md`.
9. ~~Linux fullscreen enter/exit with chrome overlays usable (Phase 3c).~~

---

## Source map

| Concern | Primary files |
|---------|----------------|
| Orchestration | `VardyParty.Streaming/Application/Orchestrators/StreamResolutionOrchestrator.cs` |
| Selection | `VardyParty.Streaming/Application/Orchestrators/StreamSelectionCoordinator.cs` |
| Resolve / probe | `VardyParty.Streaming/Infrastructure/Resolvers/StreamResolver.cs`, `VardyParty.Streaming/Infrastructure/Health/StreamHealthChecker.cs` |
| Pool / switch index | `VardyParty.Playback/Infrastructure/Services/StreamSwitchingService.cs` |
| Decline window | `VardyParty.Playback/Domain/StreamMetricsWindow.cs` |
| Switch guard | `VardyParty.Playback/Domain/SwitchingDecision.cs` |
| Android player | `VardyParty/Platforms/Android/NativeVideoActivity.cs` |
| Android bridge | `VardyParty/Platforms/Android/AndroidVideoPlayerService.cs` |
| Windows player | `VardyParty/Platforms/Windows/WindowsVideoPlayerService.cs` |
| Windows attach (bounded create, route) | `VardyParty.Playback/Domain/PlaylistAttachPipeline.cs`, `BoundedAdaptiveSourceCreate.cs`, `AdaptiveSourceRoute.cs`, `ManagedPlaylistFetcher.cs`, `AttachLogMessages.cs`; adapters `VardyParty/Platforms/Windows/ManagedAdaptiveHttpFilter.cs`, `WinRtPlaylistCookieStore.cs` |
| Crowd protocol | `docs/STREAM_HEALTH_PROTOCOL.md` |

## Finding: "Totalsportek row played the wrong stream" (27 Oct 2026)

Investigated from the 21:38:46 switch in the LocalService console log and the client log.

- The client applied the URL it was given for the row it switched to. The switch target at 21:38:46 was the **Vivoentv** row; the `uzhi` m3u8 came from the `/play` for `cabgrass.cfd/vivoentv-013/30.php`.
- The Totalsportek `/play` seen right before it was the **upcoming-row prefetch**, not the active switch. LocalService log lines have no timestamp or request id, so concurrent `/play` lines interleave and read as if Totalsportek returned the Vivoentv URL.
- Mirrors of the same match legitimately expose different players (premium35 cowedd, edgestream7, sporty-aoura), so "a different stream than last time" on a mirror is not by itself a bug.

Recommendations (not implemented; need a decision):

1. `/play?prefer=<identity>` hint so LocalService prefers the player/identity the row last played.
2. Client logs (or rejects) a fresh `/play` URL whose m3u8 identity differs from the row's known identity.
3. LocalService log lines carry a timestamp and a per-request id.
