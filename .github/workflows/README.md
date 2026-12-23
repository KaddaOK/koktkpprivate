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

1. **Unit tests** (`ubuntu-latest`): `dotnet restore` / `build` / `test` (xUnit +
   coverlet), **plus** the GoDotTest suite run headlessly in Godot
   (`KOKTKaraokeParty.Tests` is a hybrid project — `dotnet test` only runs the xUnit
   half). Test results are uploaded as the `test-results` artifact.
2. **Export** (runs only if tests pass), matrix:
   - **Windows x64** (`windows-latest`) — headless Godot 4.4.1 export, preset
     `Windows Desktop` → `.exe` + `.pck` + assemblies folder.
   - **macOS universal** (`macos-latest`) — preset `macOS` → zipped `.app` with a
     universal (x86_64 + arm64) binary, ad-hoc signed (no certificate needed).
   - Linux is commented out in the matrix (the preset is named `"Linux"`, not
     `"Linux/X11"`; it uses `embed_pck=true`). Re-enable once a Linux target is tested.

**Artifacts**

- `test-results` — every run.
- `windows-build` / `macos-build` — **only** for pushes to `main`/`develop` and manual
  runs, because each is ~500 MB (retention: 3 days). To download a build from a feature
  branch, run the workflow manually on that branch.

### 2. Release (`release.yml`)

**Trigger:** push of a version tag `v*.*.*`:

```sh
git tag v1.2.3
git push origin v1.2.3
```

**What it does**

1. Runs the same unit tests — xUnit **and** GoDotTest (so a tagged build is always
   fully tested).
2. Builds both platforms (same export matrix as `build.yml`).
3. Packages:
   - **Windows**: ZIP of the whole export directory — the `.exe` needs the `.pck` and
     the `data_KOKTKaraokeParty_windows_x86_64` folder next to it (`embed_pck=false`).
   - **macOS**: the ZIP of the `.app` that Godot produces directly.
4. Creates a GitHub Release with both ZIPs attached via
   `softprops/action-gh-release@v3`. Tags containing `-` (e.g. `v1.2.3-beta1`) are
   marked as prereleases. The release body includes install instructions and the
   macOS Gatekeeper caveat.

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

- Export output paths must be **absolute** (`$GITHUB_WORKSPACE/builds/...`): Godot
  resolves relative `--export-release` paths against the `--path` project dir, not the
  CWD (research doc §8.1).
- Bumping the engine means changing `GODOT_VERSION` **and** the `Godot.NET.Sdk` version
  in `KOKTKaraokeParty/KOKTKaraokeParty.csproj` together (they must match).
- The macOS export uses built-in ad-hoc signing (`codesign/codesign=1` in
  `export_presets.cfg`) — no Apple Developer secrets are involved. Proper notarization
  would need a Developer ID + notary credentials in repo secrets (out of scope).