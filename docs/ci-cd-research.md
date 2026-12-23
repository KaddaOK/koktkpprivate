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

---

## 10. Shared steps as composite actions (2026-12-23)

User question (Azure DevOps background): GitHub Actions has child YAML
templates; the export/test logic was duplicated between build.yml and
release.yml, so something could pass the build YAML but fail in the release
YAML purely because the two files drifted apart.

### 10.1 The mechanisms

- **Reusable workflows** (`on: workflow_call`, invoked with `uses:`) ≈ Azure
  *pipeline templates* — granularity is a whole **job**.
- **Composite (local) actions** (`.github/actions/<name>/action.yml`, invoked
  with `uses: ./.github/actions/<name>`) ≈ Azure *step templates* —
  granularity is **steps inside the caller's job**.
- There is no cross-file YAML include: anchors don't work across files; each
  workflow is parsed standalone.

### 10.2 Why composite actions won here

A job using `uses:` **cannot also have `steps:`**. If export were a reusable
workflow, release.yml couldn't package + `gh release upload` after the shared
export in the same job. The alternatives were:

1. move the release tail into the shared workflow — release logic leaking into
   CI, plus explicit `secrets:` passing (reusable workflows receive nothing
   implicitly), or
2. hand the ~470 MB zip back via an artifact between jobs — reintroducing the
   §9 quota problem this doc just eliminated.

A composite action runs inline in the caller's job, on the same runner and
filesystem, so the release-specific tail (package → upload) simply stays as
steps after the action call, and CI's export job calls the same action and
stops.

### 10.3 What was extracted

- `.github/actions/run-tests` — the test-job steps (setup .NET → NuGet cache →
  restore/build → xUnit → GoDotTest in Godot). The coverage-collection flag
  became a boolean input (`collect-coverage`): CI passes `'true'`, release
  omits it. The `test-results` upload stays in build.yml (the caller).
- `.github/actions/godot-export` — the export steps (setup → import →
  restore/build → export → verify). Matrix values are passed as inputs
  (`identifier`, `preset`, `suffix`); packaging/upload stay in release.yml.

Drift found and resolved during extraction (evidence the concern was real):
build.yml's *Verify export output* step listed zip contents (`unzip -l`);
release.yml's didn't. Both now run the one implementation, listing included.

### 10.4 Constraints worth remembering

- Local actions need the repo on disk first — every caller job checks out
  before invoking them (both already did).
- Composite actions do **not** inherit a workflow's `defaults.run.shell`; every
  `run:` step pins `shell: bash` explicitly.
- Composite steps *can* read the caller's `env:` context, but that couples the
  action to whatever the caller happens to define; versions instead became
  action inputs with defaults (`4.4.1` / `8.0.x`) — self-contained and the
  single source of truth. The workflow `env:` blocks shrank accordingly
  (release.yml keeps `EXPORT_NAME` for its packaging/publish tail).
- `actionlint` resolves local `uses:` paths and validates the action schema, so
  the pre-push gate still covers everything.

---

## 11. First CI run of the reworked pipeline (run #12, `c91a335`, 2026-12-23)

First full CI run after the quota rework (predates the composite-action
extraction, which was still uncommitted at the time):

| Job | Conclusion | Notes |
|---|---|---|
| Unit tests | ✅ success | xUnit **and** GoDotTest both green on CI (first time); `test-results` artifact uploaded. |
| Export Windows x64 | ✅ success | The absolute-path fix (§8) works on CI; `Upload build artifact` correctly **skipped** on a non-main branch — the quota guard behaves as designed. |
| Export macOS (universal) | ❌ cancelled | Job **never started**: no steps ran, no runner assigned; it sat in the macOS runner queue for ~15 minutes and was then cancelled. Not a code failure — the macOS export pipeline is proven locally (§8: exit 0, 479 MB zip). |

**Resolved — not manual, and not repo-specific.** The user confirmed nobody
cancelled it; the signature matches a known GitHub-wide issue with hosted
macOS (arm64) runners: jobs sit in the queue for ~15 minutes, then are
auto-cancelled with zero steps executed, annotated *"The job was not acquired
by Runner of type hosted even after multiple attempts"* / *"Due to capacity
constraints…"*. Tracked in
[actions/runner#4833](https://github.com/actions/runner/issues/4833) with
community reports (discussions #211885, #212069, #214701); ongoing since early
Nov 2026. Nothing in the workflow can fix it — the remedy is to re-run the job
or push again and hope for runner capacity. The next run will also be the
first to exercise the composite actions (§10).

## 12. Release stays a draft — manual publish (2026-12-23)

The workflow used to flip the draft to a published release automatically
(`gh release edit "$tag" --draft=false`). Changed per user request: the
workflow now **never un-drafts**. Flow after the change:

```
test → create-draft → build (×2, upload straight onto the draft) → verify
```

The final job (renamed `publish` → `verify`) still:

- checks exactly 2 assets landed on the draft (fails the workflow if one is
  missing, so an incomplete release is never silently left for publishing),
- replaces the placeholder notes with the real install instructions
  (`gh release edit --notes-file`, **no** `--draft` flag — draft state is
  preserved).

Publishing is then a deliberate manual step: Releases → the draft → *Publish
release*. Rationale: a tag push is a build trigger, not a release decision —
keeping the last step human means a green workflow **and** reviewed assets are
both required before anything is public. Re-runs stay safe: `create-draft`
resets an existing release back to draft, uploads use `--clobber`, and the
concurrency group (`release-${{ github.ref }}`, `cancel-in-progress: false`)
prevents two runs racing on the same tag.

## 13. Release asset size: universal-binary mechanics & the libvlc bloat (2026-12-23)

User question: would per-architecture macOS builds shrink the consumer
download? Measured from the local 479 MB export (`builds/macos/KOKTKaraokeParty.zip`,
unzipped and inspected):

### 13.1 The macOS `.app` is 1.1 GB — and ~602 MB of it is Windows VLC

`Contents/Resources` is 979 MB, split into **two complete per-arch data
folders** (that's what a universal export ships):

| Piece | Size |
|---|---|
| `data_KOKTKaraokeParty_macos_x86_64` | 490 MB |
| `data_KOKTKaraokeParty_macos_arm64` | 483 MB |
| `KOKTKaraokeParty.pck` + icon | ~6 MB |
| `Contents/MacOS` (fat Godot template binary) | 173 MB |

Each data folder contains a `libvlc` dir:

- arm64 folder: 380 MB = win-x64 107 + win-x86 104 + win-arm64 90 + **osx-arm64 78**
- x86_64 folder: 392 MB = win-x64 107 + win-x86 104 + win-arm64 90 + **osx-x64 90**

So **~602 MB of the 1.1 GB app is Windows VLC libraries** — pure dead weight on
macOS. Root cause: `KOKTKaraokeParty.csproj` references both
`VideoLAN.LibVLC.Windows` (3.0.24) and `VideoLAN.LibVLC.Mac` (3.1.3.2). The
Windows package's `.targets` copies **all three** Windows arch trees as
`Content` whenever `Platform` is x64/AnyCPU/ARM64 — i.e. on *every* publish
regardless of target OS — but offers opt-out properties
`VlcWindowsX64Enabled` / `VlcWindowsX86Enabled` / `VlcWindowsArm64Enabled`
(defaulting to `true` only when unset, verified in the package's build
targets). The Mac package's `.targets` is RID-aware (copies its `osx-*` tree
only when `RuntimeIdentifier` matches, or when portable), which is why each
data folder only got its own `osx-*` tree.

### 13.2 Universal-export mechanics (why one arm64 runner builds for both chips)

- `macos-latest` runners are arm64 (Apple Silicon), but the export compiles no
  engine code on the runner: Godot copies the official **universal** export
  template — a fat binary (`lipo -info` on the local export's main executable
  confirms `x86_64 arm64`) — and injects the data.
- Godot's C# export (`ExportPlugin.cs`) runs `dotnet publish` **once per
  architecture** (`publishConfig.Archs`: universal → x86_64 + arm64), so both
  IL slices are produced on the silicon runner from arch-agnostic IL plus
  per-RID NuGet runtime packs. An arm64 runner produces a universal build fine.
- Single-arch preset values (`x86_64` / `arm64`) are documented for 4.4, but
  4.4.1's exporter never thins the universal template — a single-arch export
  fails with *"Requested template binary godot_macos_release.x86_64 not
  found"* (godotengine/godot#121170). The architecture selector (PR
  godotengine/godot#119708, merged 2026-10-09) landed **after** 4.4.1, so
  per-arch macOS builds would need a Godot bump or a post-export
  `lipo -thin` + re-sign hack.

### 13.3 Size projections (zip ≈ 0.41 × app, from the current 479/1156 ratio)

| Option | macOS zip | Notes |
|---|---|---|
| Today (universal, as-is) | ~479 MB | both data folders + 602 MB Windows VLC |
| **Strip Windows libvlc** (universal kept) | ~230 MB | removes 602 MB uncompressed; works on 4.4.1 today |
| Per-arch only | ~240 MB **each** (2 zips) | needs Godot > 4.4.1; asset count 2 → 3 |
| Strip + per-arch | ~110–130 MB **each** | smallest downloads; both changes |

Key insight: per-arch *alone* barely helps — the dominant cost is the Windows
VLC trees either way, and two per-arch zips total ≈ today's one universal zip
(individual downloads shrink, but release storage doesn't). **Stripping is the
cheap, high-impact win**; per-arch is optional polish on top.

Strip implementation options (decision in §13.4):

1. **csproj MSBuild properties** — set `VlcWindows*Enabled=false` conditioned
   on `$(RuntimeIdentifier.StartsWith('osx'))` so macOS exports (and nothing
   else) skip the Windows trees. Cleanest; affects local builds too; needs a
   verification export.
2. **Post-export cleanup in the `godot-export` composite action** — `rm -rf`
   the `libvlc/win-*` dirs before zipping. CI-only, zero csproj risk, but runs
   after Godot's ad-hoc signing, so the bundle seal breaks (may need a
   `codesign --force --sign -` re-sign — adds CI fragility).

Windows export (~189 MB zip) not yet inspected locally; by the same `.targets`
logic it likely carries all three `win-*` VLC trees (~301 MB uncompressed) —
worth confirming against a real artifact before proposing a Windows-side strip.

### 13.4 Decision & verification: csproj strip (2026-12-23)

**Decision: option 1 (csproj MSBuild properties), universal build kept** — the
near-term fix only; the bigger packaging pass is explicitly queued (§14).

Implementation in `KOKTKaraokeParty.csproj`: a property group keyed on the
exact RIDs Godot's exporter publishes with (`osx-x64` / `osx-arm64`) sets
`VlcWindowsX64Enabled` / `VlcWindowsX86Enabled` / `VlcWindowsArm64Enabled`
to `false`, so the Windows VLC package's `.targets` skip copying the three
`win-*` trees. Windows exports and plain builds don't match the condition
and are untouched.

Local verification (2026-12-23), full headless macOS export:

| Check | Before | After |
|---|---|---|
| macOS zip | 479 MB | **203 MB** (better than the ~230 MB projection) |
| `.app` size | 1.1 GB | 550 MB |
| `win-*` trees in app | 6 (3 × 2 data folders) | **0** |
| Per-arch data folders | own `osx-*` + 3 × `win-*` | own `osx-*` only (78/90 MB) |
| Main executable | fat (x86_64 + arm64) | fat — unchanged |
| `codesign --verify --deep` | valid | **valid** (export pipeline signs after packing) |
| Plain (no-RID) build | 5 VLC trees, 470 MB | 5 VLC trees, 470 MB — unchanged |

Note: `Godot.NET.Sdk` redirects MSBuild output to
`KOKTKaraokeParty/.godot/mono/temp/bin/` (not `bin/`), which is where VLC
copy targets land for plain builds.

## 14. Future work: the "real" packaging pass (2026-12-23, user-directed)

Explicitly **not** the current goal — queued until this version is published
and verified on Windows + macOS, and a Linux environment is stood up for Linux
support. Planned contents of that pass:

- **Upgrade to .NET 10 and Godot 4.8.** 4.4.1's single-arch export limitation
  (§13.2, godot#121170) is fixed upstream (PR #119708), so a 4.8-era editor
  supports per-architecture export presets natively.
- **Windows: x64-only target + strip the non-x64 VLC trees.** The Windows zip
  (~189 MB) likely carries the same three `win-*` trees; the same
  `VlcWindows*Enabled=false` mechanism applies, gated on the Windows RID.
- **macOS: per-architecture builds** (arm64 + x86_64 zips, ~110–130 MB each
  after the strip), replacing the universal export. Requires bumping the
  asset-count gate in `release.yml`'s `verify` job (2 → 3) and the
  release-notes table.
- **Linux support:** export preset already exists (commented out in both
  matrices). The VLC Windows/Mac packages won't cover Linux — needs a Linux
  `libvlc` strategy (bundled `linux-x64` natives or distro-provided). The
  csproj strip condition already carries a comment marking where `linux-*`
  RIDs slot in.

## 15. First release run: `gh` needs a git checkout (run #2, tag `v0.2612.2301`, 2026-12-23)

First run of the reworked pipeline, triggered by tag `v0.2612.2301` on
commit `995c598` ("refine pipeline" — the first commit carrying the
composite-action extraction, draft-only flow, and libvlc strip):

- **Unit tests ✅** (xUnit + GoDotTest green on the release path too).
  **`create-draft` ❌** → `build`/`verify` skipped.
- **Failure:** `failed to run git: fatal: not a git repository (or any of
  the parent directories): .git` — from `gh release create` in the
  `create-draft` job, which (unlike `test` and `build`) had **no
  `actions/checkout` step**: the runner's working directory had no `.git`.
  Job API confirms the step list (Set up job → Create draft release →
  Complete job). The tag existed but had no release yet (API 404 on
  `releases/tags/v0.2612.2301`), so the `view` probe failed silently and
  `create` ran.
- **Mechanism:** `gh`'s release commands resolve the tag/commitish through
  git. `GH_TOKEN` + `GITHUB_REPOSITORY` tell gh *which repo*, but it still
  shells out to git to resolve the *tag* — and dies outside a checkout.
  Well-established pattern with the identical fix: pytest-dev/pytest#13891
  ("ci: `gh release create` needs a checkout"), aakshintala/fiber#3056,
  ezkimo/dto-xml-serializer#16.
- **Fix:** `actions/checkout@v7` added to both `create-draft` and `verify`.
  `verify` had the same flaw (`gh release view`/`edit` with no checkout) and
  would have been the next failure. Repo contents are never used in either
  job — the checkout exists purely for gh's context.
- **No stray state:** the release was never created (404), no assets
  uploaded, zero artifact quota consumed.
- **Recovery note:** re-running the failed run reuses the workflow file from
  the *original* commit (`995c598`) — the fix only takes effect once it is
  committed and pushed, and the tag must then point at the fixed commit.
  Either bump the tag (`v0.2612.2302`, matching this repo's same-day
  `.2301 → .2302` convention) or delete and re-push `v0.2612.2301` after
  re-tagging the fix commit. **Chosen: bump to `v0.2612.2302`.**
- **Decision: release.yml stays tag-trigger-only** (2026-12-23). A manual
  `workflow_dispatch` trigger (retry without re-tagging) was considered and
  declined: the tag-bump convention already handles retries, and a dispatch
  would build from the dispatched branch while the release points at the
  tag's commit — a mismatch tag-triggered runs never have.