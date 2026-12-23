# Running KOKT Karaoke Party on macOS

What was found when getting this Godot 4.4 C# project to run on macOS, what was
changed, and how to run it.

---

## TL;DR

The project could not run on macOS for three independent reasons:

1. **Video embedding was Windows-only** — the player set `MediaPlayer.Hwnd`
   (a Windows concept) and guessed the target window from
   `DisplayServer.GetWindowList().Skip(1)`. On macOS this means no video at all.
2. **The native `libvlc` libraries were never loaded** — `Core.Initialize()` was
   never called, so the first `new LibVLC()` on macOS threw. The LibVLCSharp /
   LibVLC native packages were also stale versions that don't match LibVLCSharp
   3.10.x's search paths.
3. **The `deno` download URL was hardcoded to `x86_64`** for macOS — wrong on
   Apple Silicon.

All three are fixed. The project builds cleanly (`dotnet build` → 0 errors) and
a standalone smoke test confirmed the libvlc loading path works end-to-end on
macOS. See [How to run](#how-to-run-on-macos).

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

### Not changed (verified OK for macOS)

- `NAudio` usage is decode-only (no WASAPI/DirectSound dependencies).
- `PuppeteerSharp` (Chromium), `KarafunRemoteClient`, `BackgroundMusicService`
  are cross-platform.
- `yt-dlp` download logic (universal binary).

---

## Verification

### Build

```
dotnet build KOKTKaraokeParty/KOKTKaraokeParty.csproj
→ Build succeeded. 0 Error(s), 3 Warning(s)
```

The 3 warnings are pre-existing and unrelated (`CS0693` ×2 in
`Web/WebAutomatorBase.cs`, `CS0219` in `Web/KarafunAutomator.cs`).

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
the deno/yt-dlp tools download during session prep.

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
- **`IVlcMp4Player` indirection:** the `// TODO: this properly` comment on
  `DisplayScreen`'s field remains — the interface could be dropped once the
  player is only ever used concretely.