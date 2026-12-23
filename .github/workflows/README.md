# GitHub Actions CI/CD for KOKT Karaoke Party

Automated build/test/release workflows for the KOKT Karaoke Party Godot C# project
(**Windows + macOS**). Full research and design rationale:
[`docs/ci-cd-research.md`](../../docs/ci-cd-research.md).

## Workflows

### 1. Build and Test (`build.yml`)

**Triggers**

- Push to **any branch** — so feature branches (e.g. `mac_os`) are validated without
  touching `main`/`develop`. A new push to the same branch cancels its in-progress run.
- Pull requests targeting `main` or `develop`.
- Manual runs: **Actions → Build and Test → Run workflow** (pick any branch).

**Jobs**

1. **Unit tests** (`ubuntu-latest`): runs the shared
   [`run-tests` action](../actions/run-tests) — `dotnet restore` / `build` /
   `test` (xUnit + coverlet), **plus** the GoDotTest suite headlessly in Godot
   (`KOKTKaraokeParty.Tests` is a hybrid project — `dotnet test` only runs the
   xUnit half). Test results are uploaded as the `test-results` artifact.
2. **Export** (runs only if tests pass) — a **build check only**: runs the
   shared [`godot-export` action](../actions/godot-export); the output proves
   the export pipeline works and is deliberately never uploaded (see Artifacts).
   Matrix:
   - **Windows x64** (`windows-latest`) — headless Godot 4.4.1 export, preset
     `Windows Desktop` → `.exe` + `.pck` + assemblies folder.
   - **macOS universal** (`macos-latest`) — preset `macOS` → zipped `.app` with a
     universal (x86_64 + arm64) binary, ad-hoc signed (no certificate needed).
     The csproj strips the Windows VLC libraries from macOS exports
     (~479 → ~203 MB; research doc §13.4).
   - Linux is commented out in the matrix (the preset is named `"Linux"`, not
     `"Linux/X11"`; it uses `embed_pck=true`). Re-enable once a Linux target is tested.

**Artifacts**

- `test-results` — every run (a few MB: coverage + test output).
- **Nothing else.** Export output is never uploaded: a full build's assets
  (~390 MB for Windows + macOS after the libvlc strip; ~670 MB before) eat a
  large share of the account-wide artifact storage quota (500 MB on the Free
  plan, shared across every run and repo), so uploads would risk failing
  mid-run and turning CI red (research doc §9, §13). Shippable builds come
  from the Release workflow.

### 2. Release (`release.yml`)

**Trigger:** push of a version tag `v*.*.*`:

```sh
git tag v1.2.3
git push origin v1.2.3
```

**What it does**

1. Runs the same shared test action as CI — xUnit **and** GoDotTest (so a tagged
   build is always fully tested).
2. Builds both platforms via the same shared `godot-export` action as CI (same
   matrix) — the release-specific part is only the package/upload tail.
3. Packages:
   - **Windows**: ZIP of the whole export directory — the `.exe` needs the `.pck` and
     the `data_KOKTKaraokeParty_windows_x86_64` folder next to it (`embed_pck=false`).
   - **macOS**: the ZIP of the `.app` that Godot produces directly.
4. Assembles a GitHub Release **without using artifact storage** (the asset set
   exceeds the Free-plan quota — research doc §9) and leaves it as a **draft**:
   - a small job creates a **draft** release once tests pass,
   - each platform job uploads its ZIP straight onto the draft
     (`gh release upload --clobber`),
   - a final job verifies the asset count and swaps the placeholder notes for
     the real install instructions (incl. the macOS Gatekeeper caveat). Tags
     containing `-` (e.g. `v1.2.3-beta1`) are prereleases.
5. **You publish it yourself**: Releases → the draft → *Publish release*. The
   workflow never un-drafts, so nothing ships until you've reviewed it
   (research doc §12).

## Shared actions (composite)

GitHub's equivalent of Azure DevOps **step templates** (its *pipeline templates*
are reusable workflows — a whole-job mechanism that doesn't fit here, research
doc §10.2). Both workflows call the same files, so CI and the release path
cannot drift apart:

- [`.github/actions/run-tests`](../actions/run-tests) — the full test gate
  (setup .NET → NuGet cache → restore/build → xUnit → GoDotTest in Godot).
  Inputs: `collect-coverage` (CI only), `dotnet-version`, `godot-version`.
- [`.github/actions/godot-export`](../actions/godot-export) — the export
  pipeline (setup → import → restore/build → export → verify output). Inputs:
  `identifier`, `preset`, `suffix`, plus version/export-name overrides.

Conventions:

- The caller checks out the repo first (required anyway to resolve local
  actions); the actions never check out or upload anything themselves.
- Composite actions don't inherit a workflow's `defaults.run.shell`, so every
  step pins `shell: bash` explicitly.
- Tool versions (Godot 4.4.1, .NET 8.0.x) live as input defaults on the actions —
  bump them there, not in the workflows.

## Installing a build

- **No .NET installation required** — exports are self-contained (`--self-contained`
  is baked into Godot's C# export); the .NET runtime is bundled.
- **Windows**: extract the ZIP completely, then run `KOKTKaraokeParty.exe`.
- **macOS**: the app is ad-hoc signed but **not notarized**, so Gatekeeper blocks the
  first launch: right-click (or Control-click) the app → **Open** → **Open** again, or
  run `xattr -dr com.apple.quarantine "KOKT Karaoke Party.app"`.

## Known-benign CI noise

- Godot 4.4.1's `_ExportEnd()` may print a `DirectoryNotFoundException` **after a
  successful** export (known bug, [godotengine/godot#117746](https://github.com/godotengine/godot/issues/117746)).
  The exit code stays 0 and the output is unaffected.
- `"Timer was not added to the SceneTree"` warning during import/export — pre-existing,
  unrelated to CI.
- Headless export can exit 0 even when the internal `dotnet publish` fails, so both
  workflows verify the produced files explicitly instead of trusting the exit code.

## Maintenance notes

- Artifact storage is **account-wide** (500 MB on the Free plan, 1 GB on Pro) and
  shared with GitHub Packages; when it's full, *every* upload fails (including
  `test-results`) until GitHub recounts (6–12 h after cleanup). Keep CI artifacts
  small and never upload export output (research doc §9).
- Export output paths must be **absolute** (`$GITHUB_WORKSPACE/builds/...`): Godot
  resolves relative `--export-release` paths against the `--path` project dir, not the
  CWD (research doc §8.1).
- Bumping the engine means changing the `godot-version` input defaults in both
  composite actions **and** the `Godot.NET.Sdk` version in
  `KOKTKaraokeParty/KOKTKaraokeParty.csproj` together (they must match).
- The macOS export uses built-in ad-hoc signing (`codesign/codesign=1` in
  `export_presets.cfg`) — no Apple Developer secrets are involved. Proper notarization
  would need a Developer ID + notary credentials in repo secrets (out of scope).