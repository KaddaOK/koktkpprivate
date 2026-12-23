# CI/CD Research Notes — GitHub Actions for KOKT Karaoke Party

Research log for reviving automated build/package/release workflows (Windows + macOS).
Last updated: 2026-12-23. All source-level claims verified against the **Godot 4.4.1-stable**
tag unless noted.

---

## 1. Why the previous CI attempt failed

The old workflows (branch `github-actions-temp`, Nov 2025, and the current copies on
`mac_os`) had several independent problems:

1. **`actions/create-release@v1` is deprecated and dead.** It was archived in 2022 and no
   longer works on modern runners. The release job could never have succeeded.
2. **Manual `curl` asset uploads were broken.** The loop posted to
   `uploads.github.com/.../assets?name=...` using the *create-release output id*, but that
   action never produced output (it was already dead), and the upload API requires the
   `Content-Type: application/octet-stream` + `?name=` combination against the
   *upload_url returned by the release API* — fragile and unmaintained.
3. **Windows-only matrix.** macOS/Linux entries were commented out "once deployment
   targets are tested" — they never were.
4. **Triggers limited to `main`/`develop`.** Feature branches (e.g. `mac_os`) never
   exercised the workflows, so breakage went unnoticed.
5. **Stale action majors.** The old files pinned `actions/checkout@v4`,
   `setup-dotnet@v4`, `upload-artifact@v4` (current: v7 / v6 / v7 respectively — see §5).

What *was* right: the export step itself. The old workflow ran `dotnet build` and then
`godot --headless --export-release`, which looks redundant but is actually fine — see §2.

---

## 2. How Godot 4.4.1 C# export actually works (source-verified)

Verified in `modules/mono/editor/GodotTools/GodotTools/Export/ExportPlugin.cs`,
`Build/BuildManager.cs`, `Build/BuildSystem.cs`, `Internals/GodotSharpDirs.cs`
(all @ 4.4.1-stable).

### 2.1 Headless export builds the C# code automatically

During `--export-release`, the mono export plugin calls
`BuildManager.PublishProjectBlocking(...)` which runs, **per target architecture**:

```
dotnet publish <sln> -c ExportRelease -r <rid> --self-contained true <publishDir> ...
```

Key facts:

- **Configuration is `ExportRelease`** (not `Release`). A standalone
  `dotnet build --configuration Release` does *not* feed the export; the export performs
  its own fresh publish. The standalone build is only a fast compile-check/cache-warmer.
- **`restore: true`** is baked into the publish — NuGet restore happens automatically
  during export. A separate `dotnet restore` step is still useful for the test job and
  for faster incremental publishes.
- **Self-contained: `--self-contained true` is hardcoded** (`BuildSystem.cs`
  `BuildPublishArguments`). The exported app **bundles the .NET runtime** — end users do
  NOT need .NET installed. (The old release notes claiming ".NET 8.0 Runtime required"
  were wrong.)
- Runtime identifiers per platform:
  - Windows Desktop x86_64 → `win-x64`
  - macOS universal → **two publishes**: `osx-x64` + `osx-arm64`
  - Linux x86_64 → `linux-x64`

### 2.2 Solution/csproj discovery

`GodotSharpDirs.DetermineProjectLocation()`:

- Assembly name: project setting `dotnet/project/assembly_name` → `KOKTKaraokeParty` ✔
- Solution: `dotnet/project/solution_directory` + `{assembly_name}.sln`.
  Our `project.godot` has `project/solution_directory="../"` →
  repo-root `KOKTKaraokeParty.sln` ✔ (this setting is **required**; without it Godot
  looks for the .sln next to `project.godot` and export fails with
  "no solution file was found").
- csproj: always expected next to `project.godot` → `KOKTKaraokeParty/KOKTKaraokeParty.csproj` ✔

### 2.3 Where the assemblies land (`embed_build_outputs`)

`ExportPlugin.cs` line ~217:

```csharp
bool embedBuildResults = ((bool)GetOption("dotnet/embed_build_outputs")
                          || platform == Android) && platform != MacOS;
```

- Our presets set `dotnet/embed_build_outputs=false`, and on macOS embedding is
  **impossible anyway** (hard-excluded).
- With embedding off, every published file is added via `AddSharedObject(...)` into a
  `data_{ProjectName}_{platform}_{arch}/` directory inside the export:
  - **Windows** (`embed_pck=false`): `Game.exe` + `Game.pck` +
    `data_KOKTKaraokeParty_windows_x86_64/` (assemblies + bundled runtime) — the whole
    folder must ship together. Copying just the .exe produces the well-known
    *"Unable to find the .NET assemblies directory"* error.
  - **macOS**: everything lives inside the `.app` bundle under
    `Contents/Resources/data_KOKTKaraokeParty_macos_{x86_64,arm64}/`.
- **Consequence for CI:** artifact upload must capture the *entire* output directory
  (Windows) or the produced `.zip` (macOS), never a single file.

### 2.4 Windows `embed_pck` setting

Windows preset has `binary_format/embed_pck=false` → .pck stays a separate file next to
the .exe. That's fine as long as the release ZIP contains exe + pck + assemblies folder
together. (The Linux preset uses `embed_pck=true` → single binary.)

---

## 3. macOS export & code signing (source-verified)

Verified in `platform/macos/export/export_plugin.cpp` @ 4.4.1-stable.

- `codesign/codesign` enum (from the source `switch`):
  - `0` = disabled
  - **`1` = built-in ad-hoc signing** ← what our preset uses. No certificate needed;
    signs with `codesign -s -`. Works on CI runners with Xcode CLT (all GitHub macOS
    runners have it).
  - `2` = `rcodesign` — **rejected for C# projects** ("doesn't support signing
    applications with embedded dynamic libraries (GDExtension or .NET)").
- `export/distribution_type`: our preset = `1` (Distribution).
- `notarization/notarization=0` → **no notarization**. Gatekeeper will quarantine the
  app when downloaded; users must right-click → Open (or
  `xattr -dr com.apple.quarantine KOKT*.app`) on first launch. This must be documented
  in the release notes. Proper notarization would need an Apple Developer ID +
  `secrets` (notary credentials) — out of scope for now.
- The preset's `export_path` is a `.zip` (`../../temp/export/macos/test.zip`); the CLI
  `--export-release "macOS" <path>` overrides it. Passing a path ending in `.zip`
  produces a zipped `.app` — exactly what we want for releases.
- `binary_format/architecture="universal"` → Godot publishes both arches and the
  template produces one Universal 2 binary. **Buildable on any macOS runner** (arm64 or
  x86_64); `macos-latest` (Apple Silicon) is fine.

---

## 4. Runner & toolchain facts

| Item | Fact |
|---|---|
| `macos-latest` | Apple Silicon (arm64); as of mid-2026 the label tracks the newest stable image (macos-26 per actions/runner-images#14167). Xcode CLT incl. `codesign` preinstalled. |
| `windows-latest` | Windows Server, x64. Godot mono Windows build runs fine headless. |
| `ubuntu-latest` | Used for the test job only (tests are pure .NET; verified locally they pass without a Godot binary). |
| Godot 4.4.1 macOS builds | Only a **universal** build exists for 4.4.1 (per-arch builds start at 4.8-beta1). `setup-godot` handles this automatically. |
| Export templates | `include-templates: true` on setup-godot installs the **mono** templates (required for C# export). The mono tpz is ~1.1 GB; setup-godot caches it. |
| .NET | Project targets `net8.0` (Godot.NET.Sdk 4.4.1). `DOTNET_VERSION: 8.0.x` is correct for tests; the export's publish uses whatever SDK the runner has (8.0.x is fine — SDK 8 can build net8.0). |
| Local dotnet quirk | On this dev machine dotnet lives at `/usr/local/share/dotnet` and is **not on PATH**; export needs `DOTNET_ROOT` + PATH set (CI's setup-dotnet handles this). |

---

## 5. Action versions (checked 2026-12-23 via GitHub API)

| Action | Old pin | Latest | Notes |
|---|---|---|---|
| `actions/checkout` | v4 | **v7.0.1** | `lfs: true` still supported |
| `actions/setup-dotnet` | v4 | **v6.1.0** | |
| `actions/upload-artifact` | v4 | **v7.0.2** | |
| `actions/download-artifact` | v4 | **v8.0.2** | `merge-multiple: true` flattens dirs |
| `actions/create-release` | v1 | — | **DEAD — remove** |
| `softprops/action-gh-release` | — | **v3.1.0** | Replacement: creates release + uploads `files:` in one step. (v2.6.2 was the last v2; v3 runs on Node 24.) |
| `chickensoft-games/setup-godot` | v2 | **v2.5.0** | Current major is v2; `use-dotnet` defaults to true, `include-templates` defaults to false (we set true). Adds `GODOT`/`GODOT4` to PATH. |

---

## 6. Design decisions for the new workflows

1. **build.yml** — CI on push/PR to `main`, `develop`, **and all branches** (so feature
   branches like `mac_os` get validated), plus `workflow_dispatch` for manual runs.
   - Job 1: tests on `ubuntu-latest` (restore/build/test, upload results).
   - Job 2: export matrix — Windows Desktop + macOS (universal), each uploading the
     full output as an artifact. Linux stays commented (preset name is `"Linux"`, not
     `"Linux/X11"`, if re-enabled; `embed_pck=true` there).
   - Keep the standalone `dotnet build -c Release` as a fast fail + cache warmer, but
     the export's own `ExportRelease` publish is what produces shippable bits.
2. **release.yml** — on `v*.*.*` tags:
   - Same matrix build jobs → artifacts.
   - One `create-release` job downloads all artifacts
     (`actions/download-artifact@v8`, `merge-multiple: true`) and publishes with
     `softprops/action-gh-release@v3` (`files: release-assets/**/*`).
   - Release body documents: self-contained builds (no .NET install needed), macOS
     Gatekeeper right-click→Open caveat, Windows = extract ZIP then run .exe.
3. **Packaging**: Windows → ZIP of the whole export dir (exe+pck+assemblies folder).
   macOS → the preset already produces a ZIP of the .app; upload as-is.
4. **No signing secrets needed**: macOS uses built-in ad-hoc signing (`codesign=1`),
   which requires no certificates.

---

## 7. Local verification log (macOS, Godot 4.4.1.stable.mono)

- `dotnet build --configuration Release` → ✅ succeeds.
- `dotnet test --configuration Release --no-build` → ✅ 81/81 pass.
- Export templates: mono tpz (1.1 GB) downloaded from godotengine/godot 4.4.1-stable
  release and installed to
  `~/Library/Application Support/Godot/export_templates/4.4.1.stable.mono/`.
- `godot --headless --path KOKTKaraokeParty --import` → ✅ exit 0 (one benign runtime
  warning: "Timer was not added to the SceneTree" — pre-existing, unrelated to export).

### 7.1 Headless macOS export test — ✅ PASSED (2026-12-23)

```
godot --headless --path KOKTKaraokeParty \
  --export-release "macOS" /tmp/.../export-test/KOKTKaraokeParty.zip
```

- **Exit code 0**; output `KOKTKaraokeParty.zip` = **502 MB** (dual-arch self-contained
  .NET runtime + `include_debug_symbols=true` accounts for the size).
- Zip structure verified (`unzip -l`, 3745 files):
  - `KOKT Karaoke Party.app/Contents/MacOS/KOKT Karaoke Party` — `lipo -info`:
    **x86_64 + arm64** (true universal binary) ✔
  - `Contents/Resources/data_KOKTKaraokeParty_macos_x86_64/` and
    `..._macos_arm64/` — per-arch published C# assemblies + bundled runtime ✔
  - `Contents/Resources/KOKT Karaoke Party.pck` (~4.6 MB) ✔
  - `_CodeSignature/CodeResources` present ✔
- Code signing verified (`codesign -dv`): `Signature=adhoc`,
  `flags=0x10002(adhoc,runtime)`, `Identifier=com.kokt.party`, `TeamIdentifier=not set`.
  Ad-hoc signing needs **no certificate** — works on CI runners out of the box.
- Export log shows the expected two `dotnet publish ... -c ExportRelease` invocations
  (`osx-x64` + `osx-arm64`), ad-hoc signing steps ("Entitlements Modified",
  "Code signing bundle"), and the zip step.
- **One benign error at the very end**: `System.IO.DirectoryNotFoundException` in
  `_ExportEnd()` deleting `~/.local/share/godot/godot-publish-dotnet/<pid>-ExportRelease-osx-x64`
  (the temp dir was already consumed). Occurs **after** the zip is written; exit code
  stays 0 and output is intact. Matches known Godot issue
  [godotengine/godot#117746](https://github.com/godotengine/godot/issues/117746)
  (same stack trace, same 4.4.1 path; closed as not-planned — 4.4.1 is EOL).
  → CI must **tolerate** this (not grep-fail on it) and verify artifacts by their
  presence instead.

### 7.2 Extra findings from the verification round

1. **Exit code is not trustworthy for export success.** Godot's headless export can
   log a failing internal `dotnet publish` ("Failed to build project") yet still exit
   0 (forum-confirmed). → CI export steps must end with an explicit check that the
   expected output file exists (and optionally that no "Failed to build" line appears).
2. **`setup-godot`'s `use-dotnet: true`** selects the **mono editor build** of Godot;
   it does *not* install the .NET SDK. A separate `actions/setup-dotnet` step is still
   required (the old workflows had this right).
3. **Old-workflow bug (for the record):** the pre-export `mkdir -p builds/...` ran in
   PowerShell (default shell on `windows-latest`), where `mkdir -p` is invalid —
   another latent failure in the old CI.
4. **Artifact permissions:** `upload-artifact` does not preserve file permissions. For
   the macOS ZIP this is fine (it's an archive, not the .app itself). Never upload the
   raw `.app` as a default-zipped artifact and expect it to stay runnable.
5. **Windows export_path ends in `.exe`** → `--export-release` CLI override must also
   target a `.exe` path (presets bake that in); Windows output is a *directory*, so the
   workflow zips the whole directory for upload.

### 7.3 Post-mortem: first real CI run failed (2026-12-23, push of `mac_os` @ 3272939)

Both `Build and Test` and `Release` runs appeared and failed instantly with **zero
jobs**. The run pages showed `Invalid workflow file: ... (Line: N): Required property
is missing: runs-on`.

- **Root cause:** the matrix jobs (`export` in build.yml, `build` in release.yml)
  carried `runner: windows-latest|macos-latest` inside their `matrix.include` entries
  but were missing the job-level `runs-on: ${{ matrix.runner }}`. Fixed in both files;
  both now pass `actionlint` (v1.7.12) cleanly — actionlint flags exactly this error
  (`"runs-on" section is missing in job "export"`), so it should be part of the local
  workflow before every push.
- **Why "Release" ran without any tag being pushed:** it wasn't a trigger match. When a
  push modifies `.github/workflows/*`, GitHub validates the files and records failed
  zero-job runs for invalid ones regardless of their trigger filters (the run entry's
  `event: push` / `head_branch: mac_os` and its display of the commit title gave this
  away). Once the files are valid, `release.yml` only runs on `v*.*.*` tag pushes.
- **Release-safety design check (concern: "release ran even though build failed"):**
  `release.yml` is self-contained — its `create-release` job has `needs: build`, and
  `build` has `needs: test`. It re-runs the unit tests and both exports from the tagged
  commit, so a bad tag can never produce a published release. There is (and natively
  can be) no cross-workflow dependency on `build.yml` runs; the tag-triggered pipeline
  re-verifies everything itself.

---

## 8. Second-run post-mortem (2026-12-23, run of `mac_os` @ `217f97b`)

The run after the `runs-on` fix: **Unit tests job PASSED**; both export jobs failed at
the export step with:

```
ERROR: Export: Target folder does not exist or is inaccessible: "builds/macos"
```

### 8.1 Root cause: relative `--export-release` paths resolve against the project dir

- Godot resolves **relative** `--export-release` output paths against the project dir
  given via `--path` (`KOKTKaraokeParty/`), **not** the process CWD. So
  `--path KOKTKaraokeParty --export-release "macOS" "builds/macos/KOKTKaraokeParty.zip"`
  targeted `KOKTKaraokeParty/builds/macos/` — which does not exist. The
  `mkdir -p builds/...` step had created the dir at the repo root (wrong location
  relative to Godot's resolution rule).
- **Reproduced locally:** relative path → the same error; absolute path
  (`$PWD/builds/macos/KOKTKaraokeParty.zip`) → exit 0, **479 MB** zip at the repo root.
- **Fix (build.yml + release.yml):** absolute paths everywhere —
  `mkdir -p "$GITHUB_WORKSPACE/builds/<id>"`, the same absolute path passed to
  `--export-release`, and the Verify step checks that same path.

### 8.2 GoDotTest wiring (the Unit tests job was only half-testing)

- `KOKTKaraokeParty.Tests` is a **hybrid** project: 81 xUnit tests (discovered by
  `dotnet test`/vstest) + 63 GoDotTest tests (need the Godot runtime). CI's
  `dotnet test` only ran the former.
- Verified CI invocation — matches chickensoft-games/GoDotTest's own `tests.yaml`,
  all with `working-directory: KOKTKaraokeParty.Tests`:
  1. `godot --headless --build-solutions --quit || exit 0` — generates `.godot`
     metadata from a fresh checkout; `|| exit 0` mirrors upstream (the real compile
     gate is the next step).
  2. `dotnet build KOKTKaraokeParty.Tests.csproj` — Debug build →
     `.godot/mono/temp/bin/Debug/KOKTKaraokeParty.Tests.dll` (where Godot loads test
     assemblies from).
  3. `godot --headless --run-tests --quit-on-finish` — runs the suite.
     `--quit-on-finish` is required both to terminate and to propagate failures as a
     non-zero exit code (GoDotTest exits `reporter.HadError ? 1 : 0` via
     `SceneTree.Quit`).
- Verified locally with a fresh-checkout simulation (`.godot` moved aside): all three
  steps behaved as expected, including **exit 1 on an injected failure**. The RID-leak
  warnings at exit are benign.
- Added to the Unit tests job in `build.yml` **and** the test job in `release.yml`
  (the release path re-verifies everything from the tagged commit, tests included).

### 8.3 Stale GoDotTest failure surfaced by the wiring (fixed)

Once the suite actually ran, `QueueManagementServiceTests.Initialize_LoadsQueueFromDisk_AndFiresQueueLoadedEvent`
failed (62 passed / 1 failed): expected `QueueCount == 3` right after `Initialize`,
got 0.

- Root cause: the test asserted **pre-refactor** behavior. `QueueManagementService`
  now uses a preview → wizard → apply flow:
  - `Initialize` → `LoadQueueFromDiskIfExists()` deserializes the saved queue into
    `_savedQueuePreview` only (feeds the session-prep wizard's restore prompt,
    `RootController.cs:186`), leaves `_queue` empty and fires no `QueueLoaded`.
  - `ApplySavedQueueRestoreOption(QueueRestoreOption)` populates the live queue and
    fires `QueueLoaded` (`RootController.cs:226`).
- Fix: replaced the stale test with four tests asserting the current intended flow:
  preview-only `Initialize`; `YesAll` restores all + fires the event;
  `YesExceptFirst` skips the first item; `StartFresh` starts empty + fires the event.
- Local re-run: **66 passed / 0 failed, exit 0**.

### 8.4 State after these fixes (all verified locally)

- xUnit: 81/81 (`dotnet test --no-build`, Release).
- GoDotTest: 66/66 (`godot --headless --run-tests --quit-on-finish` from
  `KOKTKaraokeParty.Tests`).
- macOS export with absolute output path: exit 0, 479 MB zip.
- Both workflows pass `actionlint` v1.7.12.

---

## 9. Artifact storage quota — CI no longer uploads builds (2026-12-23)

User challenge while CI was running: *"the purpose of build.yml is to confirm the
code compiles and the unit tests run and pass… I'm under the impression that the
artifact storage limit is 500 MB total… our macOS artifact is ~430 MB and the
Windows one ~189 MB — doesn't that cause us a problem?"* Both points confirmed.

### 9.1 The quota facts

- Artifact storage is **account-wide** — shared across every repository and GitHub
  Packages: **500 MB on the Free plan** (1 GB on Pro). Not per-repo, not per-run.
- When full, every upload fails with `Failed to CreateArtifact: Artifact storage
  quota has been hit. Unable to upload any new artifacts.` — failing the job (red
  CI). After cleanup, GitHub only recounts the quota every **6–12 hours**, so even
  small uploads (`test-results`) stay blocked for half a day.
- `retention-days` does **not** mitigate this: the quota is enforced at upload
  time, and a single run's assets already exceed it.

### 9.2 The math

- Measured/known sizes: macOS zip **479 MB** (local export), Windows **~189 MB**
  → **~668 MB per full build**, before Linux (~+180 MB when re-enabled).
- `build.yml`'s old conditional upload (main/develop/dispatch only) reduced
  frequency but not the per-run overflow: one run on `main` = 668 MB > 500 MB →
  the second upload fails → red CI. Unviable on Free. (Runs on feature branches
  were safe only because they didn't upload.)
- `release.yml` had the **same bug**: `asset-windows` + `asset-macos` artifacts
  (~668 MB, retention 7 days) downloaded by `create-release` would blow the quota
  mid-release — the first tag pushed would have failed the release.

### 9.3 Decisions (user-approved)

- **build.yml** — keep the export jobs as a per-push **build check** (they catch
  export_presets/template regressions early), but **never upload**: output dies
  with the runner. Removed the `Upload build artifact` step and the now-unused
  `artifact-path`/`upload-archive` matrix fields. The small `test-results`
  artifact stays.
  - Compile-check parity: the root `KOKTKaraokeParty.sln` contains both projects,
    so the test job's `dotnet build` already compiles the whole game — the export
    jobs' `dotnet build` steps are warm-ups, not the only compile gate.
- **release.yml** — restructured to **zero artifact storage**:
  1. `create-draft` (after tests): `gh release create --draft` (prerelease flag
     for `-` tags; if a release already exists for the tag — workflow re-run after
     a failure — it resets the existing one to draft instead of failing).
  2. Platform jobs: export + package as before, then `gh release upload <tag>
     <zip> --clobber` straight onto the draft.
  3. `publish`: verifies exactly 2 assets, writes the release notes to a file,
     and `gh release edit <tag> --draft=false --notes-file …`.
  - `gh` is preinstalled on GitHub-hosted runners; auth via
    `GH_TOKEN: ${{ github.token }}` with job-level `permissions: contents: write`
    (the test job stays read-only).
  - Drops `softprops/action-gh-release` and `actions/download-artifact` from the
    release path entirely; the release body (download table, Windows/macOS install
    instructions, Gatekeeper caveat) is unchanged.

### 9.4 Verification

- `actionlint` clean on both workflows.
- The gh flow could not be exercised locally (`gh` not installed; a real test needs
  a tag push). The commands used are the documented `gh release` CRUD set
  (create/edit/view/upload); first real exercise will be the next tag push. If
  anything misbehaves, the failure mode is visible in the `create-draft` /
  `Upload asset` / `publish` step logs — and a stray draft can simply be deleted
  on the Releases page (it costs no quota).