using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Jobs;

namespace Jellyfetch.Plugin.Api;

/// <summary>
/// The wire projection of a low-confidence classification (see <see cref="ClassificationAmbiguity"/>).
/// Enums are flattened to stable PascalCase strings so an unknown future value degrades gracefully in
/// a client instead of failing to deserialize. Field names ARE the wire contract — see docs/api.md.
/// </summary>
public class CategoryAmbiguityDto
{
    /// <summary>
    /// Gets or sets the machine-readable reason: "OrdinalNumbering", "MultipleSimilarFiles",
    /// "NoSeriesEvidence" or "Unknown". Clients must tolerate an unrecognized value and fall back to
    /// <see cref="Summary"/> (it may be used for an icon, never as the only explanation).
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets ONE complete human sentence, phrased as the question the user must answer, rendered
    /// VERBATIM by clients. Never a token or fragment. Always non-empty when this object is present.
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets short concrete observed facts (usually file names), rendered verbatim as bullets.
    /// Always present, at most <see cref="ClassificationAmbiguity.MaxEvidence"/> entries, may be empty.
    /// </summary>
    public IReadOnlyList<string> Evidence { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the other plausible categories ("Movie" | "Series" | "Other"), best-first,
    /// excluding the chosen one — the options a client's one-tap fix should offer. Always present; when
    /// empty the client may offer all categories.
    /// </summary>
    public IReadOnlyList<string> Alternatives { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the backend's confidence 0..1, or null. DIAGNOSTIC ONLY — not for display.
    /// </summary>
    public double? Confidence { get; set; }

    /// <summary>Projects the persisted ambiguity onto the wire, or null when there is none.</summary>
    /// <param name="ambiguity">The persisted ambiguity, or null.</param>
    /// <returns>The DTO, or null.</returns>
    public static CategoryAmbiguityDto? From(ClassificationAmbiguity? ambiguity) => ambiguity is null ? null : new()
    {
        Reason = ambiguity.Reason.ToString(),
        Summary = ambiguity.Summary,
        Evidence = ambiguity.Evidence,
        Alternatives = ambiguity.Alternatives.Select(a => a.ToString()).ToList(),
        Confidence = ambiguity.Confidence,
    };
}

/// <summary>
/// The job object as served by the REST API. Field names here ARE the wire contract
/// (serialized PascalCase by the Jellyfin server) — see docs/api.md. Treat renames as breaking.
/// </summary>
public class JobDto
{
    /// <summary>Gets or sets the job id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the parent job id for children of an expanded playlist/series submission.</summary>
    public Guid? ParentId { get; set; }

    /// <summary>Gets or sets a value indicating whether this job is a group parent.</summary>
    public bool IsGroup { get; set; }

    /// <summary>Gets or sets the backend kind: "webMedia" or "torrent".</summary>
    public string? Kind { get; set; }

    /// <summary>Gets or sets the state: Queued|Resolving|Downloading|Processing|Completed|Failed|Cancelled.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets the best-known display title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the originally submitted URL, if any.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Gets or sets completion percent 0..100, null when indeterminate.</summary>
    public double? Percent { get; set; }

    /// <summary>Gets or sets the current speed in bytes/second.</summary>
    public long? SpeedBps { get; set; }

    /// <summary>Gets or sets the estimated seconds remaining.</summary>
    public long? EtaSeconds { get; set; }

    /// <summary>Gets or sets bytes downloaded so far.</summary>
    public long? DownloadedBytes { get; set; }

    /// <summary>Gets or sets total expected bytes.</summary>
    public long? TotalBytes { get; set; }

    /// <summary>Gets or sets a short human status line.</summary>
    public string? StatusText { get; set; }

    /// <summary>Gets or sets the error message when State is Failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Gets or sets the final library file paths (set once Completed).</summary>
    public IReadOnlyList<string> FinalPaths { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the resolved (EFFECTIVE) media category as a stable string: "Movie", "Series", or
    /// "Other" — what the item was actually placed as. Null when unknown/unclassified (old jobs,
    /// torrents, still-in-flight, or the internal "Auto" placeholder). Additive and optional — clients
    /// must tolerate null/absent and may fall back to inferring from SeriesName/EpisodeNumber. See
    /// docs/api.md.
    /// </summary>
    public string? Category { get; set; }

    /// <summary>
    /// Gets or sets the user's ORIGINAL category declaration as a stable string: "Movie", "Series", or
    /// "Other". Null when the user submitted with Auto (no declaration) — the common case. Lets a client
    /// distinguish "the user explicitly declared this category" from "the backend guessed it": when
    /// <see cref="DeclaredCategory"/> equals <see cref="Category"/> the declaration was honored; when it
    /// is null but <see cref="Category"/> is set, the category was auto-detected. Additive and optional —
    /// tolerate null/absent. See docs/api.md.
    /// </summary>
    public string? DeclaredCategory { get; set; }

    /// <summary>
    /// Gets or sets the "we guessed, and we're not confident" marker, with the evidence behind it.
    /// ABSENT/null in the common case — clients must tolerate that and render nothing. Present only on
    /// a Completed job whose <see cref="Category"/> was auto-detected on thin evidence.
    ///
    /// <para>There is deliberately NO companion boolean: <c>CategoryAmbiguity != null</c> IS the
    /// boolean. And it is deliberately not derivable from the category fields — "no declaration + a
    /// category" describes every automatic classification including the confident ones, so deriving it
    /// would mark everything.</para>
    ///
    /// <para>INVARIANT: non-null here implies <see cref="DeclaredCategory"/> is null. Resolve it with
    /// <c>POST /Jellyfetch/Downloads/{id}/Reclassify</c> (wrong guess) or
    /// <c>POST /Jellyfetch/Downloads/{id}/ConfirmCategory</c> (right guess); both clear it. See
    /// docs/api.md "Classification ambiguity".</para>
    /// </summary>
    public CategoryAmbiguityDto? CategoryAmbiguity { get; set; }

    /// <summary>Gets or sets the series name, for episode jobs. Null when not a known episode.</summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the season number, when known. NOTE: for SVT this intentionally carries the YEAR
    /// (e.g. 2024) — that's how SVT dates its shows; clients should render it verbatim.
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>Gets or sets the episode number, when known.</summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>Gets or sets the episode title, when known (e.g. "Avsnitt 2").</summary>
    public string? EpisodeTitle { get; set; }

    /// <summary>
    /// Gets or sets the ACTUAL on-disk size, in bytes, of the primary downloaded media file (the
    /// largest media payload among <see cref="FinalPaths"/>). Measured once at completion via a file
    /// stat — not a Jellyfin guess or a source-page estimate — and never re-measured per request.
    /// Null means unknown (in-progress job, missing/unreadable file, or a job from before this field
    /// existed) and MUST NOT be rendered as 0; a genuine empty file reports 0. Additive and optional —
    /// clients must tolerate null/absent. See docs/api.md.
    /// </summary>
    public long? MediaSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the ACTUAL total play time, in whole seconds, of the same primary media file as
    /// <see cref="MediaSizeBytes"/>, measured once at completion with ffprobe (container duration).
    /// Null means unknown — missing/unreadable file, ffprobe not installed, probe timeout, or
    /// unparseable output — and MUST NOT be rendered as 0. Additive and optional — tolerate
    /// null/absent. See docs/api.md.
    /// </summary>
    public long? MediaDurationSeconds { get; set; }

    /// <summary>Gets or sets the creation timestamp (UTC, ISO 8601).</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets the last-update timestamp (UTC, ISO 8601).</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Gets or sets the terminal-state timestamp (UTC, ISO 8601).</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Gets or sets the number of child jobs (group parents only).</summary>
    public int ChildCount { get; set; }

    /// <summary>Gets or sets the child jobs. Populated only by the job-detail endpoint.</summary>
    public IReadOnlyList<JobDto>? Children { get; set; }

    /// <summary>Maps a persisted job to its API representation.</summary>
    /// <param name="job">The job.</param>
    /// <param name="childCount">Number of children (group parents).</param>
    /// <param name="children">Child DTOs for the detail endpoint, or null.</param>
    /// <returns>The DTO.</returns>
    public static JobDto FromJob(DownloadJob job, int childCount = 0, IEnumerable<JobDto>? children = null) => new()
    {
        Id = job.Id,
        ParentId = job.ParentId,
        IsGroup = job.IsGroup,
        Kind = job.Kind,
        State = job.State.ToString(),
        Title = job.Title,
        SourceUrl = job.SourceUrl,
        Percent = job.Percent,
        SpeedBps = job.SpeedBps,
        EtaSeconds = job.EtaSeconds,
        DownloadedBytes = job.DownloadedBytes,
        TotalBytes = job.TotalBytes,
        StatusText = job.StatusText,
        ErrorMessage = job.ErrorMessage,
        FinalPaths = job.FinalPaths,
        Category = job.Category?.ToString(),
        DeclaredCategory = job.DeclaredCategory?.ToString(),
        CategoryAmbiguity = CategoryAmbiguityDto.From(job.CategoryAmbiguity),
        SeriesName = job.SeriesName,
        SeasonNumber = job.SeasonNumber,
        EpisodeNumber = job.EpisodeNumber,
        EpisodeTitle = job.EpisodeTitle,
        MediaSizeBytes = job.MediaSizeBytes,
        MediaDurationSeconds = job.MediaDurationSeconds,
        CreatedAt = job.CreatedAt,
        UpdatedAt = job.UpdatedAt,
        CompletedAt = job.CompletedAt,
        ChildCount = childCount,
        Children = children?.ToList(),
    };
}
