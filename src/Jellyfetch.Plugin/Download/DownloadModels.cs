using System;
using System.Collections.Generic;

namespace Jellyfetch.Plugin.Download;

/// <summary>
/// CONTRACT models shared between the core job queue and download backends.
/// All types here are persisted as JSON — keep them POCO and backwards-compatible.
/// </summary>
public enum MediaCategory
{
    /// <summary>Not yet classified / let the backend decide.</summary>
    Auto,

    /// <summary>Episodic content — placed under the series library root.</summary>
    Series,

    /// <summary>A movie — placed under the movie library root.</summary>
    Movie,

    /// <summary>Unclassifiable content (e.g. one-off YouTube video) — placed under the fallback root.</summary>
    Other
}

/// <summary>
/// Why an automatic classification is uncertain. Closed-ish vocabulary serialized as a stable
/// PascalCase string on the wire; clients must tolerate an unrecognized value (fall back to
/// <see cref="ClassificationAmbiguity.Summary"/>). Backends that need a new member should propose one
/// rather than overloading an existing meaning — <see cref="Unknown"/> is the honest escape hatch.
/// </summary>
public enum AmbiguityReason
{
    /// <summary>Files are numbered (001, 002, …) — "episode N of a series" or "item N of a box set"?</summary>
    OrdinalNumbering,

    /// <summary>Several similarly-named videos arrived in one payload with no structural evidence of kind.</summary>
    MultipleSimilarFiles,

    /// <summary>Looks episodic, but no trustworthy series name could be established to build a tree from.</summary>
    NoSeriesEvidence,

    /// <summary>No listed reason fits; the human <see cref="ClassificationAmbiguity.Summary"/> carries the meaning.</summary>
    Unknown
}

/// <summary>
/// A backend's admission that it GUESSED the media category and could be wrong — the "we're not
/// confident" fact, deliberately distinct from both the user's declaration and the effective result.
///
/// <para>WHY A SEPARATE FACT. It cannot be derived from the categories: "no declaration + a category"
/// is true of EVERY automatic classification, including confident ones (a clean <c>S01E03</c> scene
/// release is not ambiguous). Deriving it would flag everything, and a marker that is always on is a
/// marker nobody reads. "What we chose" and "how sure we are" are different facts, so they get
/// different fields — the same judgment that split <c>DeclaredCategory</c> from <c>Category</c>.</para>
///
/// <para>WHY IT EXISTS AT ALL. It is what makes a smarter <see cref="MediaCategory.Auto"/> safe.
/// Guessing on thin evidence used to be reckless because correcting a mis-file destroyed data;
/// now that re-filing is non-destructive (<c>SafeFileMove</c> + disk-seeded episode numbering) the
/// honest trade is: guess, place it immediately, MARK it as a guess, and make correcting it one
/// API call. See docs/api.md "Classification ambiguity".</para>
/// </summary>
public class ClassificationAmbiguity
{
    /// <summary>Gets or sets the machine-readable reason. Defaults to <see cref="AmbiguityReason.Unknown"/>.</summary>
    public AmbiguityReason Reason { get; set; } = AmbiguityReason.Unknown;

    /// <summary>
    /// Gets or sets ONE complete, self-contained human sentence, phrased as the question the user must
    /// answer — e.g. <c>"3 similarly-named video files numbered 001-003 - episodes of a series, or a
    /// numbered box set?"</c>. CONTRACT: clients render this VERBATIM. A token, code or fragment
    /// (<c>"ORDINAL_AMBIGUOUS"</c>) is a contract violation: the consuming app deliberately keeps no
    /// classification vocabulary of its own, so wording that drifts from the backend would drift
    /// unnoticed. Authored by the backend that made the guess.
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets short concrete observed facts, one per entry — ideally the file names themselves
    /// (<c>"001 - Wayside.mp4"</c>). Rendered verbatim as bullets under <see cref="Summary"/>. The core
    /// truncates this to <see cref="MaxEvidence"/> entries at the persistence boundary, so a backend may
    /// emit generously. May be empty.
    /// </summary>
    public IReadOnlyList<string> Evidence { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the other plausible categories, best-first, EXCLUDING the one that was chosen —
    /// this is what the client's one-tap fix offers. For an ordinal pack guessed as
    /// <see cref="MediaCategory.Series"/> that is <c>[Movie]</c>. May be empty (client then offers all).
    /// </summary>
    public IReadOnlyList<MediaCategory> Alternatives { get; set; } = Array.Empty<MediaCategory>();

    /// <summary>
    /// Gets or sets the backend's own confidence score, 0..1, or null when it has no number.
    /// DIAGNOSTIC ONLY — no client renders it. It exists so a parser's existing score is not thrown
    /// away at the stage boundary (I-119), which is what makes later threshold tuning possible.
    /// </summary>
    public double? Confidence { get; set; }

    /// <summary>The maximum number of <see cref="Evidence"/> entries persisted/served.</summary>
    public const int MaxEvidence = 8;
}

/// <summary>A user submission as it enters the system. Exactly one of SourceUrl / TorrentFileBase64 is set.</summary>
public class DownloadRequest
{
    /// <summary>Gets or sets the submitted URL: http(s) or magnet: URI. Null for .torrent file uploads.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Gets or sets the raw .torrent file content, base64-encoded. Null for URL submissions.</summary>
    public string? TorrentFileBase64 { get; set; }

    /// <summary>
    /// Gets or sets the user's category DECLARATION (was called a "hint", and was inert). When it is not
    /// <see cref="MediaCategory.Auto"/> it OUTRANKS every automatic classification: the core stamps it onto
    /// each resolved <see cref="DownloadItem.Category"/> (so handlers read it in ExecuteAsync), it is
    /// preserved on the job as <c>DeclaredCategory</c>, and it is passed to
    /// <see cref="IMediaPlacer.PlaceAsync"/> where it decides the library root and the fallback layout.
    /// <see cref="MediaCategory.Auto"/> ⇒ no declaration; the backend classifies freely.
    /// </summary>
    public MediaCategory CategoryHint { get; set; } = MediaCategory.Auto;

    /// <summary>
    /// Gets or sets the optional explicit placement-library id (the <c>Id</c> from
    /// <c>GET /Jellyfetch/Libraries</c> — a Jellyfin <c>VirtualFolderInfo.ItemId</c>). When set it
    /// supersedes category-driven root selection at placement time. WIRED AND HONORED (the earlier
    /// "persisted but not yet consulted" note is obsolete): it is threaded to
    /// <see cref="IMediaPlacer.PlaceAsync"/> and resolved by <c>NaiveMediaPlacer</c>. It selects the
    /// ROOT only — the LAYOUT keys off the category, so an explicit library cannot fix a
    /// series-vs-movie layout problem and is not a substitute for <see cref="CategoryHint"/>.
    /// Null ⇒ category-driven root selection. Part of the shared contract — treat renames as breaking.
    /// </summary>
    public string? LibraryId { get; set; }
}

/// <summary>Result of <see cref="IDownloadHandler.ResolveAsync"/>.</summary>
public class ResolveResult
{
    /// <summary>Gets or sets the resolved downloadable items. Must contain at least one.</summary>
    public IReadOnlyList<DownloadItem> Items { get; set; } = Array.Empty<DownloadItem>();

    /// <summary>Gets or sets the group title (series/playlist name) when Items.Count &gt; 1.</summary>
    public string? GroupTitle { get; set; }
}

/// <summary>
/// One concrete downloadable unit (a single video / episode / torrent).
/// Persisted verbatim with the job; must survive JSON round-trips.
/// </summary>
public class DownloadItem
{
    /// <summary>Gets or sets the best-known human title at resolve time.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the concrete URL for this item (episode page URL, magnet URI), if any.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Gets or sets the raw .torrent content, base64-encoded, if this item came from a file upload.</summary>
    public string? TorrentFileBase64 { get; set; }

    /// <summary>
    /// Gets or sets this item's category. CONTRACT (changed — this field used to be write-only):
    ///
    /// <para>A handler may set it during <see cref="IDownloadHandler.ResolveAsync"/> to record its own
    /// classification, but after resolve the CORE overwrites it with the user's declared
    /// <see cref="DownloadRequest.CategoryHint"/> whenever that is not <see cref="MediaCategory.Auto"/>.
    /// So by the time <see cref="IDownloadHandler.ExecuteAsync"/> receives the item, a non-Auto value is
    /// an authoritative USER DECLARATION and handlers are expected to READ it and honor it — that is what
    /// makes <c>POST /Jellyfetch/Downloads {"Category":"Series"}</c> actually do something.</para>
    ///
    /// <para>Why the declaration matters: an ordinal-only file name (<c>001 - Foo.mp4</c>) is irreducibly
    /// ambiguous between "episode N of a series" and "item N of a numbered box set", and no filename
    /// evidence can settle it. So the user's declaration selects the KIND and the backend's parser
    /// supplies the NUMBER. A guess GATED by a declaration is safe; the same guess ungated would newly
    /// mis-file numbered movie box sets as series.</para>
    ///
    /// <para>Persisted verbatim with the job, so it survives retry/restart.</para>
    /// </summary>
    public MediaCategory Category { get; set; } = MediaCategory.Auto;

    /// <summary>
    /// Gets or sets an opaque, handler-owned payload (serialized JSON string) carrying whatever the
    /// handler needs to execute this item later (format selection, program id, ...). The core never
    /// inspects it.
    /// </summary>
    public string? HandlerPayload { get; set; }
}

/// <summary>Progress report streamed from a handler during <see cref="IDownloadHandler.ExecuteAsync"/>.</summary>
public class JobProgress
{
    /// <summary>Gets or sets completion percent 0..100, or null when indeterminate.</summary>
    public double? Percent { get; set; }

    /// <summary>Gets or sets the current transfer speed in bytes/second, or null if unknown.</summary>
    public long? SpeedBps { get; set; }

    /// <summary>Gets or sets the estimated seconds remaining, or null if unknown.</summary>
    public long? EtaSeconds { get; set; }

    /// <summary>Gets or sets bytes downloaded so far, or null if unknown.</summary>
    public long? DownloadedBytes { get; set; }

    /// <summary>Gets or sets total expected bytes, or null if unknown.</summary>
    public long? TotalBytes { get; set; }

    /// <summary>Gets or sets a short human status line (e.g. "fetching metadata", "muxing").</summary>
    public string? StatusText { get; set; }

    /// <summary>Gets or sets an improved title, if the handler learned one mid-download.</summary>
    public string? Title { get; set; }
}

/// <summary>Best-known metadata for produced media, used by library placement.</summary>
public class MediaMetadata
{
    /// <summary>Gets or sets the display title (episode title or movie title).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the final category. Should not be Auto by completion time; Auto is treated as Other.</summary>
    public MediaCategory Category { get; set; } = MediaCategory.Other;

    /// <summary>Gets or sets the series name, when Category is Series.</summary>
    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the season number, when known.</summary>
    public int? SeasonNumber { get; set; }

    /// <summary>Gets or sets the episode number, when known.</summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>Gets or sets the release year, when known.</summary>
    public int? Year { get; set; }
}

/// <summary>Completion result of <see cref="IDownloadHandler.ExecuteAsync"/>.</summary>
public class DownloadResult
{
    /// <summary>Gets or sets the absolute paths of all produced files (inside the staging directory).</summary>
    public IReadOnlyList<string> Files { get; set; } = Array.Empty<string>();

    /// <summary>Gets or sets the best-known metadata for placement and display.</summary>
    public MediaMetadata Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether files are already laid out relative to staging in their
    /// final library-relative structure (handler did its own naming). When true the placer moves the
    /// tree verbatim under the category root instead of applying its own naming scheme.
    /// </summary>
    public bool PreLaidOut { get; set; }

    /// <summary>
    /// Gets or sets an optional POST-download fan-out breakdown. When a single physical download
    /// (e.g. a season-pack torrent — one <see cref="IDownloadHandler.ExecuteAsync"/>, one transfer)
    /// yields multiple logical episodes, the handler describes them here. When this has more than one
    /// entry the manager marks the job a group parent and materializes one already-Completed display
    /// child per entry (no child re-runs ExecuteAsync). Null or a single entry ⇒ the job stays a
    /// single completed job (default behaviour, unchanged). Contrast with resolve-time fan-out
    /// (<see cref="ResolveResult"/> with multiple items), which creates N independent downloads.
    /// </summary>
    public IReadOnlyList<DownloadChild>? Children { get; set; }

    /// <summary>
    /// Gets or sets the handler's admission that <see cref="MediaMetadata.Category"/> was a GUESS it is
    /// not confident in. Null (the default) ⇒ "confident, or the user declared" and nothing is flagged.
    ///
    /// <para>A handler may set this unconditionally whenever its evidence is thin: the core DISCARDS it
    /// when the user supplied a declaration (<c>DownloadJob.DeclaredCategory != null</c>), because a
    /// declaration is authority and a declared item is never presented back to the user as uncertain.
    /// So handlers need not check whether a declaration was made.</para>
    ///
    /// <para>Placement is NOT blocked or deferred by this — the item is filed on the guess and marked.
    /// For a post-download fan-out (<see cref="Children"/>) the ambiguity attaches to the GROUP PARENT
    /// only, because it describes ONE placement decision and is resolved by ONE re-file of the whole
    /// set. See docs/api.md "Classification ambiguity".</para>
    /// </summary>
    public ClassificationAmbiguity? Ambiguity { get; set; }
}

/// <summary>
/// One logical child in a post-download fan-out (see <see cref="DownloadResult.Children"/>).
/// Describes a single episode produced by one physical download, for display in the dashboard.
/// </summary>
public class DownloadChild
{
    /// <summary>
    /// Gets or sets this child's file path RELATIVE to the library root. The handler cannot know the
    /// library root at ExecuteAsync time (that is placer/config territory), so it emits a
    /// library-root-relative path (e.g. <c>"Sopranos/Season 01/Sopranos - S01E01.mkv"</c>). The manager
    /// resolves it to an absolute path via <c>Path.Combine(placement.LibraryRootUsed, RelativePath)</c>
    /// after placement. For <see cref="DownloadResult.PreLaidOut"/> results this equals the child's
    /// staging-relative path 1:1, because the placer moves the staging subtree verbatim under the root.
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>Gets or sets per-episode metadata mapped onto the child job (Title/SeriesName/Season/Episode/Year).</summary>
    public MediaMetadata Metadata { get; set; } = new();
}
