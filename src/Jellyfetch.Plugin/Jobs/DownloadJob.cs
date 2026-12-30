using System;
using System.Collections.Generic;
using Jellyfetch.Plugin.Download;

namespace Jellyfetch.Plugin.Jobs;

/// <summary>Job lifecycle states. Serialized as strings in the REST API and the job store.</summary>
public enum JobState
{
    /// <summary>Accepted, waiting for a concurrency slot.</summary>
    Queued,

    /// <summary>Handler is classifying/expanding the input (may fan out into child jobs).</summary>
    Resolving,

    /// <summary>Bytes are being transferred.</summary>
    Downloading,

    /// <summary>Download finished; files are being placed into the library.</summary>
    Processing,

    /// <summary>Terminal: media placed, library scan triggered.</summary>
    Completed,

    /// <summary>Terminal: something went wrong; see ErrorMessage. Retryable.</summary>
    Failed,

    /// <summary>Terminal: cancelled by the user. Retryable.</summary>
    Cancelled
}

/// <summary>
/// The persisted job record. Everything here round-trips through the JSON job store —
/// keep it POCO and additive-only.
/// </summary>
public class DownloadJob
{
    /// <summary>Gets or sets the job id.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the parent job id, for children of an expanded submission (playlist/series).</summary>
    public Guid? ParentId { get; set; }

    /// <summary>Gets or sets a value indicating whether this job expanded into child jobs (group parent).</summary>
    public bool IsGroup { get; set; }

    /// <summary>Gets or sets the handler kind ("webMedia" / "torrent"). Null until a handler matched.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets or sets the state.</summary>
    public JobState State { get; set; } = JobState.Queued;

    /// <summary>Gets or sets the best-known display title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the originally submitted URL (http(s)/magnet), if any.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Gets or sets the original request (only on submission jobs, null on children).</summary>
    public DownloadRequest? Request { get; set; }

    /// <summary>Gets or sets the resolved item (set on children and on single-item submissions after resolve).</summary>
    public DownloadItem? Item { get; set; }

    /// <summary>
    /// Gets or sets the explicit placement-library id (VirtualFolderInfo.ItemId from
    /// <c>GET /Jellyfetch/Libraries</c>), when the submission chose one. Copied from the request onto the
    /// job (and inherited by fan-out children, which carry no Request) so it survives restart and reaches
    /// the placer. Null ⇒ Auto (category-driven root). Additive/POCO — round-trips through the job store.
    /// </summary>
    public string? LibraryId { get; set; }

    /// <summary>Gets or sets completion percent 0..100, null when indeterminate.</summary>
    public double? Percent { get; set; }

    /// <summary>Gets or sets current speed in bytes/second.</summary>
    public long? SpeedBps { get; set; }

    /// <summary>Gets or sets estimated seconds remaining.</summary>
    public long? EtaSeconds { get; set; }

    /// <summary>Gets or sets bytes downloaded so far.</summary>
    public long? DownloadedBytes { get; set; }

    /// <summary>Gets or sets total expected bytes.</summary>
    public long? TotalBytes { get; set; }

    /// <summary>Gets or sets a short human status line.</summary>
    public string? StatusText { get; set; }

    /// <summary>Gets or sets the error message when State is Failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Gets or sets the final library paths after successful placement.</summary>
    public List<string> FinalPaths { get; set; } = new();

    /// <summary>
    /// Gets or sets the resolved (EFFECTIVE) media category (Series/Movie/Other), copied from
    /// DownloadResult.Metadata at completion. This is what the backend actually placed the item as —
    /// which may be the user's declaration honored, or the backend's own guess when the user left it Auto.
    /// Null until classified (old jobs, torrents, or still-in-flight); the internal placeholder
    /// <see cref="MediaCategory.Auto"/> is never persisted here — it is normalized to null. Exposed on the
    /// wire as a stable string via JobDto. See also <see cref="DeclaredCategory"/> for the user's original
    /// declaration, so the API can tell "user said Series" from "we guessed Series".
    /// </summary>
    public MediaCategory? Category { get; set; }

    /// <summary>
    /// Gets or sets the user's ORIGINAL category declaration (Series/Movie/Other) as submitted, captured
    /// from <see cref="DownloadRequest.CategoryHint"/> at submit time and inherited by fan-out children
    /// (which carry no Request). Null when the user left it Auto (no declaration) — the common case.
    /// Distinct from <see cref="Category"/> (the effective/detected result): when both are set and equal,
    /// the declaration was honored; when this is null but Category is set, the category was auto-detected.
    /// Additive/POCO — round-trips through the job store. Surfaced on the wire as JobDto.DeclaredCategory.
    /// </summary>
    public MediaCategory? DeclaredCategory { get; set; }

    /// <summary>
    /// Gets or sets the record that <see cref="Category"/> was a low-confidence GUESS, with the evidence
    /// behind it. Null (the common case) ⇒ the classification is confident or was declared.
    ///
    /// <para>INVARIANT: when <see cref="DeclaredCategory"/> is non-null this is ALWAYS null — a
    /// declaration is authority, so a declared item is never flagged as uncertain. The manager enforces
    /// it at the completion boundary rather than trusting each backend.</para>
    ///
    /// <para>Set at the Processing→Completed transition alongside <see cref="Category"/> and
    /// <see cref="FinalPaths"/>, so it is a property of a FINISHED job and never appears mid-download.
    /// For a post-download fan-out it lives on the group PARENT only; children do not inherit it (one
    /// marker per decision, resolved by one re-file of the whole set). Cleared on a successful
    /// Reclassify/ConfirmCategory. Additive/POCO — round-trips through the job store.</para>
    /// </summary>
    public ClassificationAmbiguity? CategoryAmbiguity { get; set; }

    /// <summary>Gets or sets the series name, when the completed media is an episode (from DownloadResult.Metadata).</summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the season number, when known. NOTE: for SVT this intentionally carries the YEAR
    /// (e.g. 2024) — that's how SVT dates its shows; do not "correct" it.
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>Gets or sets the episode number, when known.</summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>Gets or sets the episode title, when known (e.g. "Avsnitt 2").</summary>
    public string? EpisodeTitle { get; set; }

    /// <summary>
    /// Gets or sets the measured on-disk size, in bytes, of the PRIMARY media file among
    /// <see cref="FinalPaths"/> — the largest media payload. Measured with a stat at the
    /// Processing→Completed transition (see <c>Api/MediaFileFacts</c>), not inferred from Jellyfin
    /// metadata or the source page, and NEVER re-measured on a detail request.
    ///
    /// <para>Null means unknown (in-progress job, missing/unreadable file, or a job from before this
    /// field existed) — never a stand-in for zero. A real zero-byte file reports <c>0</c>; clients
    /// must render null as "nothing" and only show a size when the value is present. Additive/POCO —
    /// round-trips through the job store. Surfaced on the wire as JobDto.MediaSizeBytes.</para>
    /// </summary>
    public long? MediaSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the measured total play time, in seconds, of the same primary media file as
    /// <see cref="MediaSizeBytes"/> (ffprobe container duration, rounded to whole seconds), measured
    /// once at completion. Null means unknown — the file is missing/unreadable, ffprobe is not
    /// installed, timed out, or its output was unparseable. Never a fake zero. Additive/POCO —
    /// round-trips through the job store. Surfaced on the wire as JobDto.MediaDurationSeconds.</para>
    /// </summary>
    public long? MediaDurationSeconds { get; set; }

    /// <summary>Gets or sets the creation timestamp (UTC).</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the last-update timestamp (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the completion timestamp (UTC), set on any terminal state.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Gets a value indicating whether the job is in a terminal state.</summary>
    public bool IsTerminal => State is JobState.Completed or JobState.Failed or JobState.Cancelled;
}
