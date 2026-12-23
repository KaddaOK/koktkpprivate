# Running KOKT Karaoke Party on macOS

What was found when getting this Godot 4.4 C# project to run on macOS, what was
changed, and how to run it.

---

## TL;DR

The project could not run on macOS for three independent reasons — plus a
fourth, platform-independent bug that silently broke all local playback:

1. **Video embedding was Windows-only** — the player set `MediaPlayer.Hwnd`
   (a Windows concept) and guessed the target window from
   `DisplayServer.GetWindowList().Skip(1)`. On macOS this means no video at all.
2. **The native `libvlc` libraries were never loaded** — `Core.Initialize()` was
   never called, so the first `new LibVLC()` on macOS threw. The LibVLCSharp /
   LibVLC native packages were also stale versions that don't match LibVLCSharp
   3.10.x's search paths.
3. **The `deno` download URL was hardcoded to `x86_64`** for macOS — wrong on
   Apple Silicon.
4. **A scene/C# node name mismatch broke AutoInject binding** (all platforms) —
   the display-screen scene named its shader node `"Pulsing background"` while
   the C# property is `PulsingBackground`; Chickensoft AutoInject looks up
   `%PulsingBackground`, fails, and leaves the property null, so every playback
   path died on a null reference before starting VLC.

All four are fixed. The project builds cleanly (`dotnet build` → 0 errors) and
a standalone smoke test confirmed the libvlc loading path works end-to-end on
macOS. See [How to run](#how-to-run-on-macos).

The Karafun remote-control integration was debugged in a second phase after
playback was working (settings fetch blocked by an F5 JS challenge, resume
using a non-existent protocol message, skip not propagating for remote queue
items). That phase also removed the deprecated `ItemType.KarafunWeb`, made
failed Karafun playback pause-and-ask instead of skipping silently, and
updated Karafun seeking for the player's new `<input type="range">` scrubber.
See [Karafun remote control (phase 2)](#karafun-remote-control-phase-2).

---

## Requirements

| Item | Requirement |
| --- | --- |
| macOS | Intel or Apple Silicon (verified on Intel x86_64) |
| Godot | 4.4.x **mono** editor — the standard build cannot run C# projects |
| .NET | SDK 8.0+ with `dotnet` on `PATH` — the Godot editor shells out to `dotnet` to build the C# assemblies; if it can't find `dotnet` the project won't load |

---

## What was broken (analysis)

### A. Video embedding was Windows-only (`Local/VlcMp4Player.cs`)

The original player:

- Set `vlcMediaPlayer.Hwnd = <handle>` — `Hwnd` is the Win32 window handle
  property. LibVLCSharp ignores it on macOS (and it's meaningless there), so
  the video surface was never attached to anything.
- Guessed which window to embed into with
  `DisplayServer.GetWindowList().Skip(1)` — i.e. "the second window in the
  list". That is fragile (order-dependent) and, combined with `Hwnd`, never
  worked on macOS anyway.

Each platform needs a different native handle and property:

| Platform | Godot handle type | Native handle | LibVLCSharp property |
| --- | --- | --- | --- |
| macOS | `DisplayServer.HandleType.WindowView` | `NSView*` | `MediaPlayer.NsObject` |
| Windows | `DisplayServer.HandleType.WindowHandle` | `HWND` | `MediaPlayer.Hwnd` |
| Linux (X11) | `DisplayServer.HandleType.WindowHandle` | X11 window | `MediaPlayer.XWindow` (`uint`) |

(Verified against Godot 4.4 docs: `WINDOW_HANDLE` = 1, `WINDOW_VIEW` = 2; on
macOS `WINDOW_VIEW` returns the `NSView*` of the window. LibVLCSharp 3.10.2
compiles `NsObject` under `#if APPLE || DESKTOP` and `Hwnd`/`XWindow` under
`#if DESKTOP`, so all three are available in a plain `net8.0` build.)

### B. `libvlc` was never loaded on macOS

- `Core.Initialize()` was never called anywhere. The Godot project targets plain
  `net8.0`, so LibVLCSharp uses its *desktop* code path, which requires an
  explicit `Core.Initialize()` before the first `new LibVLC()`. On macOS nothing
  else loads `libvlc.dylib`, so every `new LibVLC()` threw.
- The package versions were stale and mutually inconsistent:
  `LibVLCSharp 3.9.1` + `VideoLAN.LibVLC.Mac 3.1.3.1` +
  `VideoLAN.LibVLC.Windows 3.0.21`. LibVLCSharp 3.10.x searches for the native
  libraries under `<app dir>/libvlc/<platform>-<arch>/lib` (e.g.
  `libvlc/osx-x64/lib`), and the current LibVLC packages place their files
  exactly there. LibVLCSharp 3.10.x also enforces a major-version match between
  the managed assembly and the native libvlc.

### C. Arch-specific `deno` download (`Web/YtDlpProviderNode.cs`, `DownloadDeno`)

The macOS branch hardcoded
`https://github.com/denoland/deno/releases/latest/download/deno-x86_64-apple-darwin.zip`.
That works on Intel macOS but is wrong on Apple Silicon, which needs
`deno-aarch64-apple-darwin.zip`. (`yt-dlp` was already fine — it ships a
universal binary and the `chmod +x` handling is correct.)

### D. Scene/C# node name mismatch broke AutoInject binding (all platforms)

`DisplayScreen.tscn` named the pulsing-shader node `"Pulsing background"`
(with a space), while the C# property is `PulsingBackground`. Chickensoft
AutoInject binds owner-unique nodes by Pascal-casing the property name and
prefixing `%` (`AutoConnector.ConnectNodes` looks up `%PulsingBackground`).
The node has `unique_name_in_owner = true`, but the space in the name meant
the lookup failed. The failure chain:

- `AutoConnector.ConnectNodes` calls `GD.PushError` ("AutoConnect: Node at
  '%PulsingBackground' does not exist…") and throws
  `InvalidOperationException` — the only ERROR in the run log.
- The throw escapes the `NotificationEnterTree` dispatch, but Godot dispatches
  `NotificationReady` separately, so `OnReady()` still runs and VLC is
  created — only `PulsingBackground` stays null (it is the last of the eight
  `[Node]` properties).
- `PlayLocal` then dies on `PulsingBackground.Visible = false` **before**
  `VlcMp4Player.Start(...)` — no video and no "Embedding video into window"
  output.
- `ShowEmptyQueueScreen` dies on `PulsingBackground.Visible = true` **before**
  `ShowDisplayScreen()` — the display window never becomes visible, so
  `RootController.OnProcess`'s `!DisplayScreen.Visible` guard stays true and
  re-triggers `ShowEmptyQueueScreenAndBgMusic()` every frame (1000+ "Queue is
  empty" prints in one run).
- `OnProcess` is `async void`, so the null-reference exceptions are swallowed
  by the async state machine, and Godot does not log exceptions escaping
  engine callbacks in this setup either — which is why the log shows exactly
  one error and nothing else, despite two crash sites firing every frame.

---

## What was changed

### 1. `KOKTKaraokeParty/KOKTKaraokeParty.csproj` — package upgrades

| Package | Before | After |
| --- | --- | --- |
| `LibVLCSharp` | 3.9.1 | **3.10.2** |
| `VideoLAN.LibVLC.Mac` | 3.1.3.1 | **3.1.3.2** |
| `VideoLAN.LibVLC.Windows` | 3.0.21 | **3.0.24** |

Notes:

- 3.10.x is needed for the current `libvlc/osx-<arch>/lib` search paths and
  proper Apple Silicon support.
- `VideoLAN.LibVLC.Windows 3.0.24`'s MSBuild targets copy the Windows natives to
  `libvlc\win-x64\...`, matching LibVLCSharp 3.10.2's search paths — which also
  means **Windows now needs the explicit `Core.Initialize()` too**. The new
  bootstrap below calls it unconditionally, so both platforms are covered.

### 2. `KOKTKaraokeParty/Local/VlcMp4Player.cs` — rewritten

- **New `EnsureLibVlcInitialized()`** — static, idempotent (double-checked lock +
  flag). Calls `Core.Initialize()`; if that fails, retries with an explicit
  arch-aware path: `<AppContext.BaseDirectory>/libvlc/<folder>/lib` where
  `<folder>` is `osx-x64` / `osx-arm64` / `win-x64` / `win-x86` / `win-arm64`
  based on `RuntimeInformation.ProcessArchitecture`. Called before **every**
  `new LibVLC()` (`GeneratePluginsCache`, `InitializeVlc`, `Start`).
  No `NativeLibrary.SetDllImportResolver` fallback is needed — see
  [smoke test](#smoke-test) below.
- **Target window is now passed in** via a constructor parameter
  (`VlcMp4Player(Window targetWindow)`), instead of being guessed at playback
  time.
- **New `EmbedVideoInTargetWindow()`** — resolves the native handle at play time
  with `DisplayServer.WindowGetNativeHandle(...)` and assigns the
  platform-correct property (`NsObject` / `Hwnd` / `XWindow`, per the table
  above). Guards against a missing target window and a zero handle, logging an
  error instead of crashing. The `GetWindowList().Skip(1)` hack and the
  unconditional `Hwnd` are gone.
- The playback-start debug print now reports the player's actual `IsPlaying`
  state after playback has started.

### 3. `KOKTKaraokeParty/Controls/DisplayScreen/DisplayScreen.cs`

`DisplayScreen` is itself a `Window`, so it now hands its own window to the
player:

```csharp
// before: VlcMp4Player = new VlcMp4Player(); // TODO: this properly
VlcMp4Player = new VlcMp4Player(this);
```

The display screen is already visible when playback starts (the Next-up
countdown flow shows it before `PlaybackCoordinationService` defers
`_displayScreen.PlayLocal(item)`), so the handle is valid at embed time.

### 4. `KOKTKaraokeParty/Web/YtDlpProviderNode.cs` — arch-aware deno URL

```csharp
var appleDarwinArch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
downloadUrl = $"https://github.com/denoland/deno/releases/latest/download/deno-{appleDarwinArch}-apple-darwin.zip";
```

### 5. `KOKTKaraokeParty/Web/YtDlpProviderNode.cs` — ffmpeg auto-install

yt-dlp needs `ffmpeg` to merge separate video+audio formats (e.g. the AV1+opus
`313+251` selection YouTube serves). Without it the download "completes" with
no usable file and playback shows nothing. The provider now installs ffmpeg
into the same `user://yt-dlp` directory as yt-dlp/deno during `CheckStatus`,
on **every** platform:

- Source: [eugeneware/ffmpeg-static](https://github.com/eugeneware/ffmpeg-static)
  latest-release standalone binaries (`ffmpeg-win32-x64`, `ffmpeg-linux-x64`,
  `ffmpeg-linux-arm64`, `ffmpeg-darwin-x64`, `ffmpeg-darwin-arm64`) — no
  archive extraction needed, and Apple Silicon is covered (evermeet.cx, the
  usual macOS source, ships Intel-only and is not being extended to ARM).
- `DownloadFromUrl` passes `--ffmpeg-location <yt-dlp dir>` to yt-dlp, so the
  bundled binary is found without a system-wide install or `PATH` changes.

### 6. `Controls/DisplayScreen/` — pulsing background disabled during playback

The display screen's pulsing-background `ColorRect` runs a voronoi shader
that re-renders every frame. While a video/CDG is playing this competes with
playback for GPU time and is very expensive on macOS. `PlayLocal` now hides the
node for the duration of playback; `ShowNextUp` / `ShowEmptyQueueScreen` bring
it back. (A settings toggle for the shader on idle screens was added later —
see section 14.) The scene node was named `"Pulsing background"`; it is
renamed in section 7 to fix the AutoInject binding from
[D](#d-scenec-node-name-mismatch-broke-autoinject-binding-all-platforms).

### 7. `Controls/DisplayScreen/DisplayScreen.tscn` — node renamed (binding fix)

`"Pulsing background"` → `"PulsingBackground"`, matching the C# property name
so AutoInject's `%PulsingBackground` lookup succeeds. `unique_name_in_owner`
stays `true`; nothing else referenced the old name (verified by grep). This is
the fix for [D](#d-scenec-node-name-mismatch-broke-autoinject-binding-all-platforms)
and also stops the per-frame "Queue is empty" spam — once the empty-queue
screen can actually become visible, `OnProcess`'s guard stops re-triggering.

### 8. `Controls/DisplayScreen/DisplayScreen.cs` — display screen shown for VLC playback

The `Youtube` and `LocalMp4` branches of `PlayLocal` now call
`ShowDisplayScreen()` before `VlcMp4Player.Start(...)`, matching the CDG
branch. VLC embeds its video output into the display window, so when the window
was hidden (e.g. dismissed during the next-up countdown) the song previously
played as audio-only into an invisible window.

### 9. `Web/YtDlpProviderNode.cs` — bundled deno passed to yt-dlp explicitly

yt-dlp only searches `PATH` for JavaScript runtimes, so the deno it installs
next to itself was invisible to it ("No supported JavaScript runtime could be
found" warning in the download log). `DownloadFromUrl` now appends
`--js-runtimes "deno:<path>"` when the bundled deno exists, so YouTube player
challenges can be solved without a system-wide deno/node install.

### Not changed (verified OK for macOS)

- `NAudio` usage is decode-only (no WASAPI/DirectSound dependencies).
- `PuppeteerSharp` (Chromium), `KarafunRemoteClient`, `BackgroundMusicService`
  are cross-platform.
- `yt-dlp` download logic (universal binary).

---

## Karafun remote control (phase 2)

After playback was working, the Karafun remote-control integration was debugged
end-to-end on macOS. With the fixes below, the app connects to a Karafun room
(verified with room 558891) and drives play / pause / resume / skip over the
room's WebSocket. Sections E–F are findings; sections 10–14 are the changes.

### E. karafun.com is behind an F5 Distributed Cloud JS challenge

Connecting to a room needs the room's `kcs_url` — the WebSocket endpoint plus
an auth token — which is embedded in the room page as a `const Settings = {...}`
block. A plain HTTP client (system curl, `HttpClient`) never sees it:
karafun.com serves an F5 "client challenge" shell to anything that doesn't
execute JavaScript, and the real page only appears after the challenge resolves
in a real browser. The room page is therefore fetched through the app's managed
Puppeteer Chromium (change 10). For offline protocol analysis, headless
Chromium's CLI (`--headless=new --dump-dom --virtual-time-budget=15000`) also
breaks the challenge directly — that is how the wire protocol below was
verified against Karafun's own client code.

### F. Karafun's WebSocket protocol has no "resume" message

Verified by reading Karafun's own room-page code (`webkcs.min.js` and the room
app bundle, both fetched past the challenge):

| Action | Wire message | Payload |
| --- | --- | --- |
| Play / resume | `remote.PlayRequest` | `{}` |
| Pause | `remote.PauseRequest` | `{}` |
| Skip | `remote.NextRequest` | `{}` |

Karafun's own remote UI does exactly this — `play()` sends
`remote.PlayRequest`, `pause()` sends `remote.PauseRequest`, `next()` sends
`remote.NextRequest`, all with empty payloads, JSON wire format. Two
consequences:

- **There is no `remote.ResumeRequest`.** The message registry contains no such
  type, and the server *silently ignores unknown message types* — no error, no
  response. The client was sending `remote.ResumeRequest` when resuming, which
  explains the run-log sequence `PauseResponse` → `State=Paused` →
  `State=Playing` with nothing logged for the resume attempt: pause worked,
  resume was a no-op. Fixed in change 11.
- **There is no seek/position message either** — the registry has Pitch /
  Tempo / TrackVolume / SongMod but nothing that moves the playhead. Dragging
  the progress bar therefore cannot seek a remote Karafun song at the protocol
  level; only `KarafunAutomator.Seek`, which drives the player UI in the
  launched Karafun web player page, can seek (section 17).

### 10. `Web/BrowserProviderNode.cs` + `Web/KarafunRemoteClient.cs` — settings fetch through a real browser

- New `IBrowserProviderNode.FetchPageHtmlAsync(url)` — spins up a dedicated
  transient **headless** Chromium with its own profile dir
  (`user://headless_fetch_profile`, so it doesn't fight the status-check or
  playback browsers over Chromium's profile lock), serialized by a semaphore
  so fetches don't overlap. Navigates with `WaitUntilNavigation.Networkidle2`
  and tolerates `WaitTaskTimeoutException` / `NavigationException` (network
  idle may never settle past the challenge), then returns the page content.
- `KarafunRemoteClient` no longer hardcodes an HTTP fetch: it takes a settable
  `PageHtmlFetcher` (`Func<string, CancellationToken, Task<string>>`) and uses
  it when set. The provider wires it in `Initialize()`:
  `PageHtmlFetcher = (url, ct) => BrowserProvider.FetchPageHtmlAsync(url, ct)`.
  The injection keeps the client unit-testable without a browser.
- Note: the `kcs_url` embeds the auth token (`?t=...`), so it is deliberately
  not logged in the new code paths.

### 11. `Web/KarafunRemoteModels.cs` — resume sends `remote.PlayRequest`

`KarafunMessageTypes.ResumeRequest` / `ResumeResponse` now map to
`"remote.PlayRequest"` / `"remote.PlayResponse"` (with a comment explaining
why, per finding [F](#f-karafuns-websocket-protocol-has-no-resume-message)).
`ResumeAsync` keeps its shape; the server answers with `remote.PlayResponse`
and the state change arrives through the usual `remote.StatusEvent`.

### 12. `RootController.cs` — skip now propagates for remote Karafun items

Songs added from the search tab are queued as `ItemType.KarafunRemote` (the
Karafun song ID lives in `Identifier`), but the skip button's guard only
matched `ItemType.KarafunWeb` — so `NextRequest` was never sent and Karafun
kept playing the skipped song underneath (most visible when the skipped song
was the last in the queue). The guard now matches the type actually in use:

```csharp
if (nowPlaying?.ItemType == ItemType.KarafunRemote
    && KarafunRemoteProvider.IsConnected)
```

### 13. `RootController.cs` — Karafun errors surfaced in the log

`IKarafunRemoteProviderNode.ErrorOccurred` (server-side errors plus
validation failures such as an empty or malformed room code) was not consumed
anywhere. `SetupStartTab` now subscribes and logs every error via `GD.PrintErr`,
so silent failures show up in the log file.

### 14. Pulsing-background settings toggle

The `// TODO: make this a settings toggle` on the display screen's shader is
done:

- `Settings.PulsingBackgroundEnabled` (default `true`), persisted with the
  rest of the settings.
- New checkbox in the setup tab ("Pulsing background on display screen while
  idle: Enabled"), following the `BgMusicEnabledCheckBox` pattern (`[Node]` +
  `[Signal]` + a `SetPulsingBackgroundUIValue` using `SetPressedNoSignal`).
- `IDisplayScreen.SetPulsingBackgroundEnabled(bool)` gates the shader on the
  next-up and empty-queue screens and applies immediately if an idle screen is
  currently showing. The shader stays hidden during playback regardless —
  that is the GPU-cost decision from section 6, not the toggle.
- `RootController.SetupStartTab` wires the signal (save + apply) and seeds
  both the checkbox and the display screen from the saved setting at startup.

### 15. Deprecated `ItemType.KarafunWeb` removed entirely

The legacy "Karafun via browser automation" queue type is gone. It reared up
as an unintentional fallback: `PlayKarafunRemoteAsync` fell back to browser
playback using `item.PerformanceLink`, which the search tab builds as
`https://www.karafun.com/karaoke/{songId}/` — a URL that 404s (real Karafun
performance URLs need the full slug, and the remote queue path is the intended
one). When the remote wasn't connected (or queueing failed), the app silently
navigated the controlled browser to that dead URL.

Removed:

- `ItemType.KarafunWeb` enum member. The remaining members now carry **explicit
  values** (`KarafunRemote = 1` … `LocalMp4 = 5`) because `queue.json` stores
  the enum as a number; renumbering would silently reinterpret old saved
  queues. A stale `0` entry deserializes to an unknown type and is skipped
  with an error log.
- `PlayKarafunAsync`, `PlayKarafunViaBrowserAsync`, and the three fallback
  calls in `PlayKarafunRemoteAsync`.
- The `KarafunWeb` branches in the play/pause/resume/seek switches
  (`PlaybackCoordinationService`), the skip guard and indeterminate-progress
  gate (`RootController`), and the required-services switch
  (`SessionPrepWizardState`).
- Dead chain left behind: `IKarafunRemoteProviderNode.QueueSongFromUrlAsync`
  (+ `ExtractSongIdFromUrl`), `IBrowserProviderNode.PlayKarafunUrl` /
  `PauseKarafun` / `ResumeKarafun`, and `IKarafunAutomator.PlayKarafunUrl` /
  `PauseKarafun` / `ResumeKarafun`.

Behavior change: when a `KarafunRemote` item can't play (remote not connected,
invalid song ID, or the queue command fails), the item is no longer "rescued"
by the browser fallback — and (superseding the interim skip-on-failure
behavior) it is no longer silently skipped either: the app now **pauses the
queue, tells the user, and retries the item when they press resume** (section
16). The unknown-type default branch in `PlayBasedOnTypeAsync` still fires
`PlaybackFinished` so a stale/corrupt entry can never stall the queue
(previously it logged and left `NowPlaying` set forever) — a permanently
unknown type deliberately does **not** get the pause-and-retry treatment.

Kept on purpose: the **Launch Karafun Web Player** button (wizard Step 5 +
setup tab) and `BrowserProviderNode.LaunchKarafunWebPlayer` /
`KarafunAutomator.MonitorKarafunWebPlayer` — launching the player page is part
of the remote-mode setup flow and is unrelated to the removed item type, as is
the `KarafunWebPlayerLaunched` wizard flag. `KarafunAutomator.Seek` also stays;
it was rewritten for the new player markup (section 17).

### 16. Karafun play failures pause and ask instead of skipping silently

Previously a failed Karafun playback attempt was logged and the item dropped
from the queue without the user ever being told. Now the failure is surfaced
and recoverable:

- **New event:** `PlaybackCoordinationService.PlaybackFailed(QueueItem, string
  message)`. All three failure paths in `PlayKarafunRemoteAsync` fire it —
  invalid song ID, remote not connected, and a queue-command failure — and
  **return without firing `PlaybackFinished`**. That is deliberate: the item
  stays `NowPlaying`, and the play loop in `RootController.OnProcess` is
  guarded by `!IsPaused && NowPlaying == null`, so nothing else can start
  while the failure is unresolved.
- **`QueueSongAsync` is now wrapped in try/catch** — `SendMessageAsync` can
  throw if the socket drops between the connection-state check and the send;
  that counts as a failed attempt, not a crash.
- **`RootController.OnPlaybackFailed`** records the item in
  `_playbackRetryItem`, shows a "Playback problem" dialog with the message,
  and calls `_queueManagement.Pause()`.
- **Resume retries:** the play/pause button handler checks
  `_playbackRetryItem == NowPlaying` when resuming. If so it calls the new
  `PlaybackCoordinationService.RetryPlaybackAsync`, which re-runs only
  `PlayBasedOnTypeAsync` — no countdown or background-music step, since the
  item was already announced when it first tried to play. Otherwise resume
  behaves as before (`ResumeCurrentPlaybackAsync`).
- **Skip abandons:** pressing skip on a failed item clears `_playbackRetryItem`,
  calls `Skip()` (cancels any retry still in flight) **and** `Resume()` (the
  pause was caused by this failure; staying paused would stall the next item),
  then defers `FinishedPlaying` + row removal. No Karafun `NextRequest` is
  sent — the song never made it into the room's queue.
- `_playbackRetryItem` is cleared on finish, pause, skip, and retry, so a
  non-null value always means "the queue is paused because this item failed
  to start" — which is what makes the resume-retry and skip-abandon checks
  safe.

### 17. Karafun seek updated for the new web player markup

Karafun's player page (`karafun.com/web/discover/`, opened by **Launch Karafun
Web Player**) now exposes its scrubber as an `<input type="range">`; the old
`.player__audio__bar` element is gone, so the previous DOM write could no
longer seek.

The page has **two** `<input type="range">` controls — the seek scrubber and
the volume control — and neither has a semantic class or id. Picking the wrong
one would drag the volume instead of the song position, so `Seek` identifies
the scrubber structurally:

- The transport strip is the element whose ancestor chain contains **both**
  `tabular-nums` time labels (elapsed + remaining); the seek bar is the range
  input inside it, while the volume control sits in the top bar, nowhere near
  those labels. `SeekScrubberScript` walks up each range input's ancestors and
  picks the input whose first "≥2 time labels" ancestor is **closest** (fewest
  hops). Stray `tabular-nums` elsewhere on the page are ignored and the volume
  control can never be selected. The seek input only exists while a song is
  playing, so a missing scrubber is reported, not guessed at.
- The lookup **and** the seek happen in one page evaluation
  (`SeekScrubberScript`), removing the re-query race between finding the input
  and acting on it.
- It prefers a **trusted click** at the proportional position on the scrubber's
  box (`Mouse.ClickAsync` — the browser moves the thumb natively and fires the
  right events). If the scrubber has no clickable box, the same script falls
  back to setting the value via the native setter and firing `input`/`change`
  events so framework-controlled sliders pick it up. The whole path is in
  try/catch with `GD.PrintErr` logging.
- `BrowserProviderNode.SeekKarafun` now targets `_karafunWebPlayerPage` (the
  headed-browser page where the player lives) instead of `_page`. `Seek`
  null-checks its page argument, so a non-launched player is a no-op.
- The Karafun remote protocol has **no seek or position message**, so this DOM
  manipulation is the only way to seek Karafun playback, and it requires the
  player page to be open alongside the remote connection.
- `MonitorKarafunWebPlayer`'s `.select-none.tabular-nums` time selector was
  left as-is — there was no evidence it changed and progress reporting was
  not reported broken.

---

## Verification

### Build & tests

```
dotnet build KOKTKaraokeParty/KOKTKaraokeParty.csproj
→ Build succeeded. 0 Error(s), 2 Warning(s)

dotnet test KOKTKaraokeParty.Tests/KOKTKaraokeParty.Tests.csproj
→ Passed! Failed: 0, Passed: 78, Skipped: 0, Total: 78
```

The 2 warnings are pre-existing and unrelated (`CS0693` ×2 in
`Web/WebAutomatorBase.cs`).

The native libraries are copied into the build output as expected:
`.godot/mono/temp/bin/Debug/libvlc/` contains `osx-x64`, `osx-arm64`, `win-x64`,
`win-x86`, `win-arm64`, each with `libvlc.dylib`/`libvlccore.dylib` (and the
`vlc/plugins` set for macOS).

### Smoke test

A throwaway `net8.0` console app (not part of this repo) referencing
`LibVLCSharp 3.10.2` + `VideoLAN.LibVLC.Mac 3.1.3.2`, verified on macOS:

1. Package copies `libvlc/osx-x64/lib/` **and** `libvlc/osx-arm64/lib/` to the
   output. ✔
2. `Core.Initialize()` with **default** search paths succeeds (the
   `<basedir>/libvlc/osx-<arch>/lib` convention matches). ✔
3. `new LibVLC()` succeeds — i.e. LibVLCSharp's internal `DllImport("libvlc")`
   resolves correctly after the libraries are dlopen'd by `Core.Initialize`.
   **No `DllImportResolver` fallback needed.** ✔
4. `MediaPlayer` creation succeeds (exercises more P/Invokes). ✔

Source-level checks that backed this up (LibVLCSharp 3.10.2 / Godot 4.4):

- LibVLCSharp desktop `Core.Initialize()` = load natives → `EnsureVersionsMatch()`;
  there is **no** `DllImportResolver` anywhere in the desktop path.
- `ComputeLibVLCSearchPaths` uses `<base>/libvlc/osx-<arch>/lib` (and the
  `win-*` equivalents), matching the new packages' layouts.
- Godot 4.4 `Window.GetWindowId()` returns `int`;
  `DisplayServer.WindowGetNativeHandle(long handleType, long windowId)` accepts
  it. `HandleType.WindowView` → `NSView*` on macOS.

### ffmpeg & AV1 playback verification

Verified on macOS (x86_64 and arm64 plugin sets are identical in this respect):

1. The ffmpeg-static `releases/latest/download/ffmpeg-darwin-x64` URL downloads
   cleanly (75 MB), runs after `chmod +x`, and reports `ffmpeg version 6.1.1` —
   i.e. the app's auto-install path produces a working binary. ✔
2. The bundled libvlc (3.0.24) loads its plugins by recursively scanning
   `vlc/plugins` when `plugins.dat` is absent (the NuGet packages ship no
   `plugins.dat` on any platform; 412 modules load via the scan). ✔
3. An AV1+opus Matroska file (the `313+251` merge yt-dlp selects on YouTube)
   plays end-to-end through `LibVLCSharp 3.10.2`: `mkv` demuxer, **`dav1d`
   decodes the `av01` stream**, `opus` audio decodes, `EndReached` fires. So
   once ffmpeg is present and yt-dlp merges the formats, the result is
   playable — no H.264-only format pinning needed. ✔

### In-app run notes (from the run logs)

- The `Loading .../libvlc/osx-x64/lib/libvlc{,core}.dylib` lines are
  **LibVLCSharp's own diagnostics** from `Core.Initialize()` (the 3.10.2
  assembly contains exactly one `"Loading "` format string; the app code has
  no such print). They appear while session preparation runs VLC init in
  parallel with the yt-dlp/deno/ffmpeg check, and they prove the **default**
  search path (`<basedir>/libvlc/osx-<arch>/lib`) resolves on macOS — the
  explicit-path fallback in `EnsureLibVlcInitialized()` was not needed here
  (neither "Core.Initialize() failed" nor "Retrying" appears in the log).
- The "audio but no video" runs predate the shader-hide change (no AutoConnect
  error in those logs): embedding worked, but without ffmpeg yt-dlp had
  downloaded the raw `f251` Opus stream — audio-only — instead of merging
  video+audio. With ffmpeg in place, yt-dlp merges `137+251` into an MKV and
  playback has video (see the AV1 verification above).
- The first run *with* the shader-hide change showed the full failure chain
  from [D](#d-scenec-node-name-mismatch-broke-autoinject-binding-all-platforms):
  one AutoConnect error, then "Queue is empty" every frame and no playback.
  The scene rename (section 7) is the fix.

---

## How to run on macOS

1. Install the Godot 4.4 **mono** editor (godotengine.org download — pick the
   **.NET** build; on macOS it is a `.app` bundle).
2. Make sure the .NET 8 SDK is installed and `dotnet` is on your `PATH` (the
   official installer from dotnet.microsoft.com handles both).
3. Open the Godot editor → **Import** → select the `KOKTKaraokeParty/` folder
   (the one containing `project.godot`). The editor restores and builds the C#
   assemblies.
4. Run the project (F5 / the Play button).

What to expect: session preparation initializes VLC (this is where the old code
threw); playing a local MP4 now embeds the video into the Display Screen window;
the deno/yt-dlp/ffmpeg tools download during session prep (ffmpeg is needed by
yt-dlp to merge separate video+audio formats).

---

## Notes & follow-ups (not applied)

- **Apple Silicon:** verification was done on Intel macOS; the arch fixes (deno
  URL, `libvlc/osx-arm64` paths) are what make an M-series Mac work. Everything
  needed for that is now in place.
- **Export presets:** `KOKTKaraokeParty/export_presets.cfg` only defines a
  Windows preset. A macOS export preset will be needed to ship a `.app`.
- **Tests project:** `KOKTKaraokeParty.Tests/KOKTKaraokeParty.Tests.csproj`
  uses `Godot.NET.Sdk 4.3.0` while the main project uses `4.4.1` — worth
  aligning before running the test project.
- **Linux X11 branch:** the `XWindow` embedding path was kept conservative;
  Godot 4.4's X11 backend native-handle semantics were not verified here.
- **Empty-queue spam guard (optional polish):** with the binding fixed the
  spam resolves itself, but `RootController.OnProcess` still re-invokes
  `ShowEmptyQueueScreenAndBgMusic()` every frame until the window becomes
  visible; a one-shot debounce guard would make that robust against any future
  exception in that path.
- **`IVlcMp4Player` indirection:** the `// TODO: this properly` comment on
  `DisplayScreen`'s field remains — the interface could be dropped once the
  player is only ever used concretely.