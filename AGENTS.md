---
description: A pure Jellyfin plugin (C#/.NET) that turns Jellyfin into a URL-driven download manager — share an SVT Play / YouTube / magnet / .torrent link and it downloads and files it with metadata-matchable names. Companion Android app in android/.
---
# JellyFetch — Jellyfin download-manager plugin

A **pure Jellyfin plugin** (C#/.NET class library, no sidecar) that turns Jellyfin into a
URL-driven download manager: share an SVT Play / YouTube / magnet / .torrent link from a phone,
the plugin downloads it and files it into the library with metadata-matchable names.

**Monorepo**: the companion Android app lives in `android/` (owned by `android-share`; the old
separate jellyfetch-android repo is archived). Everything else in the repo is the plugin.
Remote: `https://github.com/lohnn/jellyfetch` (private, branch `master`).

**Android app is Jetpack Compose** (Material3, fuchsia theme) as of the Views→Compose rebuild —
it is no longer classic Views. Toolchain: AGP 9.2 / Kotlin 2.2.10 / `compileSdk 36` / Compose BOM
`2026.06.00` / JDK 17. Two arm64-Linux build facts (do not re-derive — see `android/README.md`):
(1) stock `aapt2` is x86-64-only and the Debian arm64 `aapt2` segfaults on API 36, so an arm64
build **requires** `-Pandroid.aapt2FromMavenOverride=<native-arm64-aapt2>` (CLI flag only, never in
`gradle.properties`). (2) Compose Preview **screenshot tests** exist (`@PreviewTest` under
`app/src/screenshotTest/`), but the render step uses layoutlib, which has **no arm64 build** — it
runs on x86-64 only, via the `render-screenshots` CI job (`workflow_dispatch`), which uploads the
PNGs as the `jellyfetch-android-screenshots` artifact. On arm64 the previews compile but cannot
render locally.

## Verified ground truth (2026-07-02)

- Target server: **Jellyfin 10.11.x** (current stable 10.11.11). **TFM: net9.0**.
- NuGet: `Jellyfin.Controller` + `Jellyfin.Model` **10.11.11** with `<ExcludeAssets>runtime</ExcludeAssets>`.
  The NuGet pin follows the *server* version you target — the official template's pin lags, don't copy it.
- Plugin shape: `BasePlugin<PluginConfiguration>` + `IHasWebPages`; ctor `(IApplicationPaths, IXmlSerializer)`.
- DI + background services: `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)`
  (parameterless ctor); register `IHostedService` there for the job-queue pump.
- API controllers: plain `ControllerBase` with route attributes, discovered automatically from the
  plugin assembly. Requires `<FrameworkReference Include="Microsoft.AspNetCore.App" />`.
- Auth policy: `[Authorize(Policy = "RequiresElevation")]` (string literal; `DefaultAuthorization`
  was removed in 10.9). Jellyfin API keys are elevated.
- Server JSON: PascalCase property names; we serialize enums to strings explicitly in DTOs.

## Build

```bash
export PATH=/usr/local/dotnet:$PATH   # this dev host; SDK 9.0.x
dotnet build Jellyfetch.sln           # compile
./build.sh                            # release build → dist/
```

`./build.sh [version]` emits, into `dist/`: `jellyfetch_<version>.zip` (the plugin payload),
`version-entry.json` (the single manifest version-entry fragment the release workflow merges), and a
standalone single-entry `manifest.json` (for **local** install/testing only — the *published*
accumulating manifest lives on gh-pages, see [Distribution & releases](#distribution--releases)).

Plugin GUID: `3ed77eb2-77c8-49c9-8a14-8cfcb86cb6f3`.

## Architecture

```
Submission (REST) ──► DownloadJobManager (queue, concurrency, persistence)
                         │  CanHandle → first matching IDownloadHandler
                         │  ResolveAsync (state Resolving; 1..N items; N>1 ⇒ fan out into child jobs)
                         │  ExecuteAsync (state Downloading; staging dir; IProgress<JobProgress>)
                         │  IMediaPlacer.PlaceAsync (state Processing; move staging → library root)
                         └► ILibraryMonitor.ReportFileSystemChanged(finalPath)  (scoped scan)
```

- Job state persists to `<jellyfin-data>/jellyfetch/jobs.json` (atomic write, throttled ~3 s).
  On restart: mid-flight jobs → `Failed` ("Interrupted by server restart", retryable); `Queued` resumes.
- Every handler call is exception-wrapped: a failing backend produces a `Failed` job, never an
  unhandled exception in the Jellyfin process.
- Staging: `<data>/jellyfetch/staging/<jobId>/`, deleted after placement/cancel/failure.

## Naming & placement

**The `PreLaidOut` contract is the design, not an unfinished step.** Each download backend owns its
own naming/layout logic and lays the finished tree out *within staging*, then returns
`DownloadResult.PreLaidOut = true`. The shared placer (`NaiveMediaPlacer`) then moves that subtree
**verbatim** under the correct library root, preserving the backend's staging-relative structure —
after a write-permission pre-flight (`PlacementPermissions.EnsureWritable`, W-049 / SNG-032). The
placer's own Series/Movie/Other scheme is a correct **fallback**, applied only to non-pre-laid-out
inputs (bare files + metadata, no tree).

Three layout paths exist on purpose, because they encode genuinely different logic:

| Path | Owner | What it does |
|---|---|---|
| `WebMedia/MediaOrganizer.cs` | media-downloader | yt-dlp/svtplay-dl output → playlist/series fan-out layout; returns a pre-laid-out staging tree |
| `Torrents/SeasonPackChildBuilder.cs` + `ReleaseNameParser.cs` | torrent-engine | scene release-name parsing → season-pack `{Series}/Season NN/{Series} - SxxEyy.ext` tree; also emits `DownloadResult.Children` (see below) |
| `NaiveMediaPlacer` fallback scheme | jellyfin-plugin | Series/Movie/Other layout for non-pre-laid-out inputs |

This is a **deliberate choice, not a pending consolidation.** Playlist fan-out and scene-name
parsing are different enough that a single shared placer would be a leaky abstraction; each backend
is well-tested in isolation. Adding a fourth source means one new backend that either lays out its
own tree (`PreLaidOut=true`) or leans on the fallback — not touching the others.

**One thing IS shared across all three: occupied-slot detection and routing policy** (`Media/`,
owned by `jellyfin-plugin`). Whatever produced the tree, the placer asks the same question before
moving anything — *is this `(season, episode)` slot already taken in the destination root?* — and
applies the same answer: an unattended **download** reroutes the whole payload into a sibling
`{Series} (2)` / `(3)` folder, while a user-initiated **re-file** refuses `400` and moves nothing
(`docs/api.md` → "Occupied episode slots" for why the two dispositions differ).

Read the boundary precisely, because it is narrow: **detection and routing policy are shared;
layout is not.** What a file is *called* and which folders it sits in stay per-backend — that is
the split above and it is not softening. The shared piece only decides *whether the destination is
already claimed and where the payload goes instead*, which must be one implementation because a
slot is a fact about a library root, not about the backend that happened to fill it: two backends
disagreeing about occupancy is how the same episode gets written twice. Do not read this as licence
to consolidate `MediaOrganizer`, `SeasonPackChildBuilder` and the fallback scheme.

**The shared side imposes exactly one requirement on the per-backend side: a derived series folder
name must not contain an episode designator** (`Show S01E01/` → `Show/`). Two mechanisms depend on
it — Jellyfin resolves series identity from the **folder**, never the filename (I-241), so that name
is the one nothing downstream can recover from; and occupied-slot detection buckets collisions by
exactly that folder name. Leave the token in and every episode of one show derives a *different*
folder, so nothing ever collides and the routing above **silently never runs** — it reads as working
while never engaging (that was WebMedia's real state before `EpisodeDesignator.cs`). Each backend
enforces this in its own naming code (`WebMedia/EpisodeDesignator.cs`,
`Torrents/ReleaseNameParser.cs`); the invariant transfers, the rule set does not — run your own
input language through it before borrowing a parser (W-113).

**Season-pack fan-out (`DownloadResult.Children`).** A multi-episode torrent resolves to one *group*
parent job plus born-terminal `Completed` child rows, one per episode. torrent-engine emits each
child with a **library-root-relative** `RelativePath` and per-episode metadata; the manager resolves
it against `PlacementResult.LibraryRootUsed` (`Path.Combine`) after the verbatim `PreLaidOut` move —
a 1:1 mapping, no guessing. Single-file/movie torrents (and packs resolving to one episode) emit no
children and stay a flat job. Children reload `Completed` across a restart (not resurrected
mid-flight). Wire truth: `DownloadModels.cs` (`DownloadChild`, `DownloadResult.Children`).

## Contracts (owned by jellyfin-plugin — changes are breaking, announce via HIVEmind)

1. **REST API** — `docs/api.md` (consumed by `android-share`). Wire truth: `Api/DownloadsController.cs` + `Api/JobDto.cs`.
2. **`IDownloadHandler`** — `src/Jellyfetch.Plugin/Download/IDownloadHandler.cs` + `DownloadModels.cs`
   (implemented by `media-downloader` and `torrent-engine`).
3. **The declared-category seam** — `DownloadRequest.CategoryHint` is a user **DECLARATION**, not a
   suggestion, and it outranks every automatic classification. Three links, all in the core:
   (a) after `ResolveAsync` the manager **stamps** it onto every resolved `DownloadItem.Category` when it
   is not `Auto`, so backends receive it by contract rather than by each backend remembering to copy it —
   and handlers are expected to **read** it in `ExecuteAsync`; (b) it is passed to
   `IMediaPlacer.PlaceAsync(result, staging, libraryId, declaredCategory, ct)` where it outranks
   `result.Metadata.Category` for the library root *and* the fallback layout; (c) `job.Category` is the
   **effective** category (`declaration else detection`) while `job.DeclaredCategory` preserves what the
   user asked for. Rationale: an ordinal-only file name is irreducibly ambiguous between "episode N of a
   series" and "item N of a box set", so the declaration selects the **kind** and the backend's parser
   supplies the **number** — a guess gated by a declaration is safe, the same guess ungated mis-files box
   sets. Wire truth: `Download/DownloadModels.cs`, `Download/IMediaPlacer.cs`, `Jobs/DownloadJobManager.cs`,
    `tests/DeclaredCategorySeamTests.cs`. (Before this, `DownloadItem.Category` was **write-only** and a
    submitted `{"Category":"Series"}` was inert.)
4. **The classification-ambiguity contract** — how a LOW-CONFIDENCE automatic classification is
   represented and resolved. `docs/api.md` ("Classification ambiguity") is the detail; the rules a
   backend or client must not re-derive:
   - **PLACE, never HOLD.** An ambiguous item is filed immediately on the guess and **marked**. There is
     no held/limbo job state. Holding a completed multi-GB payload creates a state with no natural
     expiry, and it is merely "require a declaration" deferred to the worst moment. This trade is only
     correct *because* re-filing is now non-destructive (`SafeFileMove` + disk-seeded episode numbers) —
     the conservatism that once justified refusing to guess died with the data-loss bug.
   - **`DownloadResult.Ambiguity` → `job.CategoryAmbiguity` → `JobDto.CategoryAmbiguity`** (nullable
     object: `Reason`/`Summary`/`Evidence[]`/`Alternatives[]`/`Confidence?`). Its **presence IS the
     "ambiguous" boolean** — no companion flag, and deliberately **not derivable** from the category
     fields: "no declaration + a category" is true of *every* automatic classification including the
     confident ones, so deriving it would mark everything and the marker would become wallpaper.
   - **Two invariants the CORE enforces** (so backends needn't): a non-null `DeclaredCategory` **drops**
     any backend ambiguity (a declaration is never presented back as uncertain — so a backend may set
     `Ambiguity` unconditionally on thin evidence); and for post-download fan-out the marker attaches to
     the **group parent only**. `Summary` must be one renderable human sentence — a blank one is dropped,
     `Evidence` is truncated to 8, `Auto` is stripped from `Alternatives`.
   - **Resolution is JOB-scoped, not item-scoped**: `POST /Jellyfetch/Downloads/{id}/Reclassify`
     (202, returns the *same* `ConvertTypeResultDto` as `ConvertType`, so clients reuse their by-PATH
     poll-rebind unchanged) and `POST /Jellyfetch/Downloads/{id}/ConfirmCategory` (200, idempotent, moves
     no files). One download can become N library items, so keying the correction on the **operation**
     rather than the artifacts makes it ONE validated plan — episode numbering comes out E01/E02/E03 and
     a rejection has moved nothing. `Reclassify` is also the post-download **manual override** and works
     on any completed job, flagged or not. Wire truth: `Api/DownloadsController.cs`,
     `Api/JobDto.cs` (`CategoryAmbiguityDto`), `Api/LibraryMetadataService.cs` (`ReclassifyJobAsync`),
     `Jobs/DownloadJobManager.cs` (`NormalizeAmbiguity`/`ApplyReclassification`/`ConfirmCategory`),
     `tests/ClassificationAmbiguityTests.cs`.

### Never overwrite: `Download/SafeFileMove.cs`

**Every** path that moves a file into a library goes through `SafeFileMove.Move(source, target, policy)`
— the download placer and the library re-ingest/type-conversion layout alike. Policies are `Fail`,
`UniqueSuffix`, `SkipIfExists`; there is deliberately **no `Overwrite`**. Do not hand-roll a move.

The bug that made this shared: `File.Move(src, dst, overwrite: false)` throws `IOException` for **two**
unrelated reasons — a cross-device rename **and** "target already exists". A `catch (IOException)`
commented as the cross-device fallback that then does `File.Copy(…, overwrite: true)` silently
**destroys** the existing file. `SafeFileMove` tells them apart by probing `File.Exists(target)` inside
the catch (present ⇒ collision, throw `FileCollisionException`; absent ⇒ real cross-device, copy with
`overwrite: false`). Verified by reproducing the loss on pristine HEAD with real payloads and watching it
disappear after the fix (`tests/ConvertTypeDataLossRegressionTests.cs`,
`tests/TypeConversionSafetyTests.cs`). Related: sequence numbers (episode ordinals) must never come from
a loop index local to one call — see the ConvertType section of `docs/api.md` for the authority order.

## Directory ownership (pre-settled — do not edit outside your area)

| Path | Owner |
|---|---|
| repo root, `Plugin.cs`, `PluginServiceRegistrator.cs`, `Api/`, `Jobs/`, `Configuration/`, `Download/*.cs` (contract files + NaiveMediaPlacer), `docs/`, `build.sh`, `ci/` (release/merge/version scripts), `.github/workflows/plugin-ci.yml` + `plugin-release.yml`, packaging | **jellyfin-plugin** |
| `src/Jellyfetch.Plugin/Media/` — shared media primitives (`EpisodeSlots.cs`, `OccupiedSlotRouting.cs`, `EpisodeNfoBody.cs`) | **jellyfin-plugin** |
| `src/Jellyfetch.Plugin/Download/WebMedia/` | **media-downloader** |
| `src/Jellyfetch.Plugin/Download/Torrents/` | **torrent-engine** |
| `android/`, `.github/workflows/android-ci.yml` | **android-share** |

> **`Media/` is CONSUMED BY EVERYONE, OWNED BY ONE.** `Api/`, `Download/`, `Download/WebMedia/` and
> `Download/Torrents/` all call into it — reference it freely, but changes to it are `jellyfin-plugin`'s.
> It holds cross-cutting policy (what counts as an occupied episode slot, where a rerouted download
> goes), so a backend editing it to suit its own case silently changes the other two backends' behaviour.
> This row exists because its absence already caused one ownership violation: an unlisted directory
> reads as unowned, and the honest inference from a table that doesn't mention your file is "nobody
> owns this", not "ask first". If you add a shared directory, add its row in the same change.

Shared-file exceptions: backends each add **one registration line** in the marked section of
`PluginServiceRegistrator.cs`, and may add their own `<PackageReference>` (e.g. MonoTorrent) to
`Jellyfetch.Plugin.csproj`. Nothing else outside your directory. The `IMediaPlacer` registration
stays `NaiveMediaPlacer` — that is deliberate, not pending (see [Naming & placement](#naming--placement)):
naming/layout lives in the backends, and the shared placer moves their pre-laid-out trees verbatim.

## Config keys (PluginConfiguration — part of the shared contract)

The **complete** set, as in `Configuration/PluginConfiguration.cs`:
`StagingPath` (empty ⇒ data-dir default), `YtDlpPath` (default `yt-dlp`), `SvtPlayDlPath` (default
`svtplay-dl`), `ToolRoutingOverrides` (string[]), `MaxConcurrentDownloads` (default 2),
`TorrentListenPort` (default 6881). Read live via `Plugin.Instance.Configuration` — config changes
apply without restart (values are read per-use, not cached at startup).

> **There are NO library-path config keys.** `SeriesLibraryPath`, `MovieLibraryPath` and
> `FallbackLibraryPath` were **REMOVED** by library-driven placement and do not exist in
> `PluginConfiguration` — do not reintroduce them, and do not model placement as "configured paths".
> Destination roots are resolved **live from the user's own Jellyfin libraries** via
> `Download/LibraryRootResolver.cs`: an explicit `LibraryId` on the submission targets that library's
> primary folder, otherwise the category picks the first matching-type library in Jellyfin's own
> ordering (`Series` → `tvshows`; `Movie` **and** `Other` → `movies`). `docs/api.md`
> ("Library-driven placement") is the contract detail. This paragraph exists because the stale key list
> made capabilities that (correctly) read AGENTS.md first build a false model of where files go — it
> cost real time more than once.

### Config page directory picker (`Configuration/configPage.html`)

`StagingPath` — the only path field left on the page — keeps an editable text box **and** a "Browse"
button (the same picker still serves any future path field). Jellyfin 10.11's native
`directorybrowser` component is bundled as an **internal webpack module (numeric id, no AMD/string
import)** and is **not reachable from an embedded plugin page** — the classic
`require(['components/directorybrowser/directorybrowser'])` no longer resolves. So the page ships a
small self-contained picker dialog built on the stable **public ApiClient methods** the native
dialog uses under the hood: `ApiClient.getDrives()`, `ApiClient.getDirectoryContents(path, {includeDirectories:true, includeFiles:false})`,
`ApiClient.getParentPath(path)` (→ `/Environment/Drives`, `/DirectoryContents`, `/ParentPath`;
all return `[{Name,Path,Type}]` or a parent string). Styled with theme CSS variables so it inherits
the skin. Don't reach for the native component again without re-verifying it's importable — it wasn't
in 10.11.

**Mobile gotchas (fixed after a field bug where the dialog showed no folder list on phones):**
(1) the page **must** declare `<meta name="viewport" content="width=device-width, initial-scale=1">`
— without it a mobile browser lays the config page out at a ~980px layout viewport and a
`position:fixed` overlay sized to that inflated box pushes its scrollable list off the real screen.
(2) the dialog is sized to the visual viewport (`100dvw`/`100dvh`, `vw`/`vh` fallback),
`max-width:560px`, so it fits narrow screens; the scrollable list uses `flex:1 1 auto` **plus a
`min-height`** so it neither collapses to zero nor overflows the dialog. (3) a failed/empty
`getDrives()`/`getDirectoryContents()` shows a visible message row (and a manual `/` root), never a
blank dialog. Verified live in real Chromium at desktop + iPhone/Pixel viewports — when touching
this dialog, re-run an actual mobile-viewport browser check; CSS-only reasoning missed this once.

## CI

GitHub Actions, **three workflows** in `.github/workflows/` — path-filtered / dispatch-scoped so
plugin, stable-release, and Android concerns are independent:

- `plugin-ci.yml` (owned by **jellyfin-plugin**) — the **DEV channel**: triggers on push to
  `master` / PR / `workflow_dispatch` for `src/**`, `tests/**`, `Jellyfetch.sln`, `build.sh`,
  `docs/**`. Runs `dotnet test` (the live-tool tests self-skip in CI), then `./build.sh`, and
  uploads `dist/jellyfetch_*.zip` + `manifest.json` as the `jellyfetch-plugin` artifact (30-day
  retention). On push to `master` (not PRs) it also publishes a **rolling prerelease** on the
  fixed tag **`plugin-latest`** (via `softprops/action-gh-release@v2`, needs
  `permissions: contents: write`). This is bleeding-edge, NOT what users subscribe to.
- `plugin-release.yml` (owned by **jellyfin-plugin**) — the **STABLE channel**: manual
  `workflow_dispatch` only. Cuts a real `v<version>` release and updates the permanent gh-pages
  `manifest.json`. Full mechanics in **[Distribution & releases](#distribution--releases)** below.
- `android-ci.yml` (owned by **android-share**): path-filtered to `android/**`; publishes the
  equivalent rolling APK release under tag **`android-latest`** (separate release by design). Also
  carries a **`render-screenshots`** job (`workflow_dispatch`-only, x86-64 runner) that renders the
  Compose `@PreviewTest` previews to PNGs and uploads them as the `jellyfetch-android-screenshots`
  artifact — the layoutlib renderer is x86-64-only, so this is the way to *see* the UI (e.g. from an
  arm64 dev host: `gh workflow run android-ci.yml --ref <branch>` then `gh run download <run> -n
  jellyfetch-android-screenshots`).

If you fix something shared-shaped in one workflow (trigger shape, artifact settings), mirror it
in the sibling. CI provisions .NET via `actions/setup-dotnet` — the `/usr/local/dotnet` PATH shim
mentioned under Build is a dev-host-only shim (guarded inside `build.sh`).

## Distribution & releases

**End users subscribe to ONE permanent URL** and get one-click updates from Jellyfin's Catalog:

```
https://lohnn.github.io/jellyfetch/manifest.json      # <owner>.github.io/<repo>/manifest.json
```

That URL is a Jellyfin **plugin-repository catalog** (`manifest.json`) hosted on the `gh-pages`
branch via GitHub Pages. The catalog is small JSON only — the plugin **zips ship as GitHub Release
assets**, referenced by each version entry's `sourceUrl`. The end-user-facing side of this lives in
[README.md](README.md#install--update); this section is the maintainer source of truth.

### Two channels

| Channel | Workflow | Trigger | Tag | Prerelease | Users subscribe? |
|---|---|---|---|---|---|
| **Stable** | `plugin-release.yml` | manual `workflow_dispatch` | `v<version>` | no | **yes** (gh-pages manifest) |
| **Dev** | `plugin-ci.yml` | every `master` push | `plugin-latest` (rolling) | yes | no (bleeding-edge grab) |

### The manifest schema (net-new knowledge — Jellyfin plugin-repo format)

`manifest.json` is a **JSON array** of plugin objects. Each plugin object carries identity fields
(`guid`, `name`, `description`, `overview`, `owner`, `category`, `imageUrl`) and a `versions` array.
Each **version entry** is:

```json
{
  "version": "1.2.0.0",
  "changelog": "freetext from the dispatch input",
  "targetAbi": "10.11.0.0",
  "sourceUrl": "https://github.com/lohnn/jellyfetch/releases/download/v1.2.0.0/jellyfetch_1.2.0.0.zip",
  "checksum": "<md5 of the zip>",
  "timestamp": "2026-07-04T14:01:03Z"
}
```

- **`checksum` is MD5** (Jellyfin verifies the downloaded zip against it — keep MD5, not SHA).
- **`sourceUrl` MUST be the real release-asset URL**, never localhost. The original distribution bug
  was exactly this: the CI-published manifest pointed `sourceUrl` at `http://localhost:8000`, so every
  repository install failed. The workflow now substitutes `github.repository` into the release URL and
  a merge-step sanity check fails the release if `sourceUrl` isn't a `…/releases/download/…` URL.
- **`targetAbi` is `10.11.0.0`.** An ABI mismatch on server 10.10+ silently *skips* the plugin (no
  crash, no error) — so a wrong bump here means "plugin invisible", not "plugin broken". Keep in sync
  with the server line (see Verified ground truth).
- The `versions` array is **accumulated, newest-first** — see below.

### How to cut a stable release

1. GitHub → **Actions → "Plugin Release (stable)" → Run workflow**.
2. Pick **`bump`**: `patch` (default) / `minor` / `major`. There is **no manual version typing** — CI
   computes it (next section).
3. Optionally fill **`changelog`** (freetext) — it lands in the version entry's `changelog` and the
   GitHub Release body. Quotes/newlines are JSON-escaped by `build.sh`.
4. Run. The workflow then:
   - resolves the next version (`ci/next-version.sh`, read from the gh-pages manifest ledger),
   - passes it **explicitly** to `./build.sh <version>` and mirrors it into the working-tree csproj
     `<Version>` as an **ephemeral runner-only edit** (so `meta.json` + assembly version match) — this
     edit is **never committed or pushed**,
   - `dotnet test` + `./build.sh <version>` (produces the zip, MD5, and `dist/version-entry.json`),
   - **appends** that entry to the gh-pages `manifest.json` (`ci/merge-manifest.sh`), substituting the
     real release-asset `sourceUrl`,
   - creates the `v<version>` GitHub Release with the zip attached (`softprops/action-gh-release@v2`,
     `prerelease: false`, `permissions: contents: write` — the **I-110** must-haves, but a real tag),
   - force-pushes the updated catalog to `gh-pages` (orphan branch = manifest + a redirect `index.html`
     + `.nojekyll`, no build-history bloat).

   **Manifest-only versioning (no master round-trip):** the workflow deliberately does **not** commit
   the version bump back to `master`. The gh-pages `manifest.json` is the authoritative version ledger
   (`next-version.sh` reads the highest shipped version from it), so writing the bump into the source
   tree was redundant round-tripping that forced a `git pull` after every release. The csproj
   `<Version>` is now purely a **first-release fallback** for `next-version.sh`.

### How auto-versioning resolves "last released version"

`ci/next-version.sh <bump> <manifest.json> <csproj-fallback>`:

1. **Preferred:** the **highest** `version` across the plugin's `versions[]` in the *committed gh-pages*
   `manifest.json` (robust even if the on-disk array were unsorted) — the authoritative record of what
   actually shipped.
2. **Fallback:** the csproj `<Version>` (bootstrap / first-ever release, when gh-pages doesn't exist).

Versions use Jellyfin's 4-component `major.minor.patch.build`. Bump keeps `.build` at 0:
`patch → M.m.(p+1).0`, `minor → M.(m+1).0.0`, `major → (M+1).0.0.0`.

### One-time GitHub Pages enablement (repo settings)

The first stable release **creates** the `gh-pages` branch (the workflow force-pushes an orphan
branch). After that first run, enable Pages **once**:

- **Settings → Pages → Build and deployment → Source: "Deploy from a branch"**,
  **Branch: `gh-pages` / `/ (root)`**, Save.

Then `https://lohnn.github.io/jellyfetch/manifest.json` serves the catalog. (`.nojekyll` is included
so Pages serves the JSON verbatim.) Repo Actions also need **Settings → Actions → General → Workflow
permissions: Read and write** (the workflow declares `permissions: contents: write`, but the repo-level
setting must allow it).

### build.sh vs. workflow split (who owns what)

- **`build.sh`** owns the *build artifacts for one version*: the `dist/jellyfetch_<version>.zip`
  (payload = every DLL `dotnet publish` emits + `meta.json`; **the host-assembly leak guard stays —
  W-048, never add a DLL name-filter**), its **MD5**, and a single **`dist/version-entry.json`**
  fragment (with a `SOURCE_URL_PLACEHOLDER`). It also still emits a standalone single-entry
  `dist/manifest.json` for *local* testing, with `sourceUrl` defaulting to the release-asset shape
  (override with `BASE_URL` to point at a local `python3 -m http.server` zip).
- **The workflow** owns *accumulation & publication*: merging the fragment into the committed
  `manifest.json` and rewriting `sourceUrl` to the real release-asset URL.
- **`ci/merge-manifest.sh`** does the merge: locate the plugin by `guid`, **replace-if-same-version
  else append** (idempotent), sort `versions` **newest-first**. Prior versions are preserved for
  history/rollback (append-not-overwrite — the fix for the old single-entry overwrite).

**Test the merge/version logic locally** (no server needed):

```bash
./build.sh 1.0.0                                   # produces dist/version-entry.json + zip + md5
ci/merge-manifest.sh /tmp/absent.json dist/version-entry.json \
    https://github.com/lohnn/jellyfetch/releases/download/v1.0.0/jellyfetch_1.0.0.zip /tmp/m.json
ci/next-version.sh minor /tmp/m.json 0.1.0.0       # -> 1.1.0.0 (from manifest, not csproj)
```

Re-running the merge with the same version replaces (never duplicates) that entry; a lower version
merged after a higher one still sorts newest-first. Both are covered by the local desk-check above.

## Testing / smoke test

Compiling proves nothing about a plugin that loads. Smoke test = run a real Jellyfin 10.11 server
with the built plugin in `<data>/plugins/JellyFetch/` and hit `/Jellyfetch/Ping` with an API key.
Report honestly what was verified live vs compile-only.

### Use the `jellyfin-*` wrappers — never hand-roll process management

Three scripts are installed **on PATH** at `/usr/local/bin/` (there is no `bin/` in this repo, so
grepping the tree for them finds nothing). Read their header comments; they document the traps in
full. They exist because hand-rolled restarts have now wedged sessions across **two** work items.

```bash
jellyfin-restart                        # returns IMMEDIATELY; does not wait for readiness
jellyfin-wait up [SECS]                 # bounded health poll (default 60)
jellyfin-wait scan [SECS]               # waits for "Scan Media Library Completed" (default 300)
jellyfin-wait plugin JellyFetch         # asserts the plugin actually LOADED
jellyfin-install-plugin <zip> <Name> [literal]   # verify artefact → install → restart
```

Defaults: `JF_URL=http://127.0.0.1:8096`, log at `/tmp/jellyfin.log`, data `/var/lib/jellyfin/data`.

**This failure disguises itself.** All three restart traps below produce a *normal graceful
shutdown* in the log, so it reads as "the server crashed" when the truth is "my own command killed
it" — and you go debugging the wrong system. If Jellyfin looks like it crashed, first check whether
you killed it.

1. `pkill -f /opt/jellyfin/jellyfin` matches the **agent's own command line** (the pattern appears
   verbatim in the command being run) and kills the session mid-command. Use `pkill -x` (exact
   process name) — `jellyfin-restart` does. Same hazard for any broad `pkill -f dotnet`, which also
   takes out your own test run.
2. The Bash tool kills the whole **process tree** on timeout, taking the daemon with it.
   `setsid --fork` re-parents to PID 1 and breaks that lineage; plain `nohup … &` is **not** enough.
3. Without `> log 2>&1 </dev/null` the tool waits on the inherited pipe even though the process is
   detached, so the command hangs anyway.

Consequences for how you invoke them:

- Run `jellyfin-restart` and `jellyfin-wait` as **separate** Bash commands. Chaining them
  reintroduces trap #2. Never add a `sleep`/`curl` poll to a launch command.
- `jellyfin-wait scan` timing out is **not** failure. A refresh queues behind other scheduled tasks;
  a scan was once observed completing ~6s after a 120s wait gave up. Re-run, or grep the log — do
  not conclude your code is broken.

### Two things that decide whether your live test means anything

- **Always pass the third `literal` argument to `jellyfin-install-plugin`, and make it a fresh
  string literal from your change** — never a method or class name. It greps the DLL with
  `strings -el`: user string literals are UTF-16LE, whereas method/metadata *names* are UTF-8 and
  will **false-pass on a stale binary** if the name predates your change. A live test against a
  stale build looks exactly like a real result; it has cost a full session. The script stages to a
  temp dir and verifies *before* swapping, so a failed check leaves the running server untouched.

  **The script only checks the half that proves nothing.** It confirms the literal is *present in
  the new build*; freshness is the half that matters, and it is **not** checked. Before trusting a
  probe, grep the **currently-installed** DLL and confirm the literal is **absent**:

  ```bash
  strings -el /var/lib/jellyfin/data/plugins/JellyFetch/Jellyfetch.Plugin.dll | grep -cF -- "<probe>"
  # 0 = genuinely fresh.  >0 = it would false-pass against the stale binary.
  ```

  The trap is that the most natural probe is the *subject* of your change, which is exactly the
  string most likely to already exist. Adding `LibraryId` to one DTO looked like an ideal probe and
  was already in the old binary 3× (UTF-16LE), because two sibling requests had carried that
  property for months.

  **Some correct changes add no new literal at all** — a DTO property, threading a parameter
  through, doc comments, markdown. There is nothing to probe with, and reaching for a plausible
  string is how you get a fictional result. Use the **version string** instead (bump it, then probe
  it): it is guaranteed to differ between builds and is trivially checkable against the old DLL.
- **`jellyfin-wait plugin JellyFetch` is not optional.** A plugin failing its ABI check is **skipped
  silently while the server stays perfectly healthy** — so "the server is up" proves nothing about
  your plugin being loaded.

### Disable metadata providers for any test of your own output

If you are verifying that *our* code produces some value on disk, an enabled metadata provider can
silently refill what your code drops and the test passes anyway — you measured the provider, not the
plugin. A Movie→Series conversion once destroyed episode names on disk and the live test still
passed for exactly this reason. Use **providers disabled** plus a **non-matchable series name**
(e.g. `Qzzyx Grumblewood Chronicles`). The tell: if you cannot name which byte of your own output
the assertion reads, you have a coincidence, not an oracle.

Assert file survival by **content hash**, not `File.Exists` — and prove a fix by reproducing the
**failure** in the same run, same inputs. "Safe after" alone is weak; "broken before AND safe after"
is what settles it.

## Deployment runbook — directory permissions (self-hosted)

The jellyfin **service user** must be able to write **every** directory the plugin touches. This
bites in two separate places that present as two different failures (both verified on a real
self-hosted Debian arm64 box, both non-obvious):

**1. Plugin install dir — server white-screens on boot.**
- Symptom: after a manual unzip, Jellyfin fails to start (white screen / "issue starting it up").
- Cause: unzipped files are owned by `root`; on startup `PluginManager` rewrites `meta.json`
  (`SaveManifest`) and the permission-denied throws `UnauthorizedAccessException` in `FindParts()`
  → **fatal, whole server down**. Misleading: all assemblies load fine first, so it looks like a
  plugin-load/packaging bug but is purely ownership.
- Fix:
  ```bash
  sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/JellyFetch
  sudo chmod -R u+rwX /var/lib/jellyfin/plugins/JellyFetch
  sudo systemctl restart jellyfin
  ```
- Avoid it: install via the plugin **repository** (`manifest.json`) rather than a manual unzip —
  the installer sets ownership correctly.

**2. Staging + library target dirs — server runs, downloads fail.**
- Symptom: server healthy, but every download fails at the staging/placement step.
- Cause: a directory the plugin must write isn't writable by the jellyfin user — either the
  `StagingPath` dir, or (now that roots come from Jellyfin, not config) **the primary folder of a
  Jellyfin library** the download is being placed into. The repository installer does **not** help
  here: staging is user-chosen and the library folders are the user's own media dirs.
- Fix (per failing path — the error message names the exact directory):
  ```bash
  sudo chown -R jellyfin:jellyfin /path/to/dir && sudo chmod -R u+rwX /path/to/dir
  ```
- The plugin **pre-flights** writability (`PlacementPermissions.EnsureWritable`) and fails with the
  `chown`/`chmod` fix in the message rather than after a long download; it never changes permissions
  itself. Same check now also guards the **source** side of a convert/change-library move, where a
  denial is reported as a non-fatal `Warning` on the (successful) result.

**Folder-name collision:** keep exactly one plugin folder, canonical name **`JellyFetch`**. Having
both `plugins/jellyfetch/` (lowercase) and `plugins/JellyFetch/` can confuse `PluginManager`.
