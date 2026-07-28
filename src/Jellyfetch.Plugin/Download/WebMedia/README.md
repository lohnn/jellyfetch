# WebMedia backend — owned by `media-downloader`

This directory belongs to the **media-downloader** capability. It implements
`Jellyfetch.Plugin.Download.IDownloadHandler` (`Kind == "webMedia"`) for http(s) URLs:
yt-dlp / svtplay-dl subprocess orchestration, playlist/series expansion in `ResolveAsync`,
progress parsing into `JobProgress`, and Jellyfin-matchable naming.

Registration: add exactly one line in `PluginServiceRegistrator.RegisterServices`
(see the marked section there).

Config available via `Plugin.Instance.Configuration`:
`YtDlpPath`, `SvtPlayDlPath`, `ToolRoutingOverrides`. Library placement roots are **no longer**
configured here — under library-driven placement (docs/api.md "Library-driven placement (v2
contract)") the shared placer resolves the library root from the user's Jellyfin libraries
(`ILibraryRootResolver`); this backend only emits the resolved `MediaCategory` and a root-relative
layout, never a root path.

Contract details: `../IDownloadHandler.cs`, `../DownloadModels.cs`, and `docs/api.md`.

## The derived SERIES NAME is a key, not a label

A series folder name must not contain an episode designator. This is an **invariant shared by all
three layout paths**, even though the code that enforces it is deliberately not shared:

- Jellyfin resolves series identity from the **FOLDER**, never the filename (I-241), so a folder
  carrying `S01E01` cannot be recovered from no matter how correct the file inside it is.
- WI-050's occupied-slot router (`Media/OccupiedSlotRouting.PlanRerouting`) buckets collisions by
  that same folder name, and its design **assumes** the name has been stripped (I-247). A backend
  that leaves the designator in does not merely produce an ugly folder — it makes two episodes of
  one show derive two different series names, so they never collide and the router silently never
  engages. That was the state of this backend before `EpisodeDesignator.cs` existed.

`Torrents/ReleaseNameParser` enforces the same invariant for scene names and is **not** reused here,
for measured reasons (W-113 — see the class comment on `EpisodeDesignator`): run over real web
titles it turns `"Sverige! 2024"` into a movie called `"Sverige!"` and `"1080p Test Pattern"` into
the empty string, and its looser `SxxEyy` regex reads `"Bus1 E20 route"` as season 1 episode 20 of a
series called `"Bu"`. Only the high-precision `SxxEyy` rule transfers, and it transfers stricter.

If a fourth layout path appears, honour the invariant; do not assume this implementation's *rule set*
transfers to your input language without running your own corpus through it first.
