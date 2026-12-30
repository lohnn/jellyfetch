using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfetch.Plugin.Api;

/// <summary>Request body for POST /Jellyfetch/Downloads.</summary>
public class SubmitDownloadRequest
{
    /// <summary>Gets or sets the http(s) URL or magnet: URI to download.</summary>
    [Required]
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional category hint: Auto|Series|Movie|Other (case-insensitive). Default Auto.</summary>
    public string? Category { get; set; }

    /// <summary>
    /// Gets or sets the optional explicit placement-library id — the <c>Id</c> from
    /// <c>GET /Jellyfetch/Libraries</c>. When set it supersedes category-driven root selection (the file
    /// is placed into that library's primary location). GATED: accepted and carried onto the job now,
    /// but not yet honored by placement until the library-driven-placement phase ships (see docs/api.md
    /// "Library-driven placement (v2 contract)"). Null/empty ⇒ today's category-driven behavior.
    /// </summary>
    public string? LibraryId { get; set; }
}

/// <summary>
/// Body of <c>POST /Jellyfetch/Downloads/{id}/Reclassify</c> — re-file a completed job's media as a
/// different category. Field names ARE the wire contract; see docs/api.md.
/// </summary>
public class ReclassifyJobRequest
{
    /// <summary>
    /// Gets or sets the target category: "Series" | "Movie" | "Other" (case-insensitive). Required.
    /// "Auto" is rejected — it means "no declaration", and re-filing is itself a declaration.
    /// </summary>
    [Required]
    public string Category { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional explicit destination library id (the <c>Id</c> from
    /// <c>GET /Jellyfetch/Libraries</c>). Null ⇒ the category picks the root, as at download time.
    /// Present because "wrong library" is the sibling mistake of "wrong kind", and correcting both in
    /// one move beats a re-file followed by a ChangeLibrary (two rescans, two chances to fail).
    /// </summary>
    public string? LibraryId { get; set; }

    /// <summary>
    /// Gets or sets the explicit series name to file under. Optional; beats every derived guess.
    /// Only meaningful when <see cref="Category"/> is "Series".
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the explicit season number. Optional (defaults to 1 for a series).</summary>
    public int? Season { get; set; }

    /// <summary>
    /// Gets or sets the explicit episode number of the FIRST file; subsequent files number upward from
    /// it. Optional — omit to let file-name ordinals (and then the next free slot on disk) decide.
    /// </summary>
    public int? Episode { get; set; }
}

/// <summary>
/// JellyFetch REST API. The wire contract is documented in docs/api.md — keep them in sync.
/// Auth: Jellyfin-native. Requires an elevated (admin) token / API key.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("Jellyfetch")]
[Produces(MediaTypeNames.Application.Json)]
public class DownloadsController : ControllerBase
{
    private const long MaxTorrentFileBytes = 10 * 1024 * 1024;

    private readonly DownloadJobManager _manager;
    private readonly LibraryMetadataService _library;

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadsController"/> class.
    /// </summary>
    /// <param name="manager">The job manager.</param>
    /// <param name="library">The library/metadata bridge (job-scoped re-filing).</param>
    public DownloadsController(DownloadJobManager manager, LibraryMetadataService library)
    {
        _manager = manager;
        _library = library;
    }

    /// <summary>Cheap authenticated ping for "test connection" in clients.</summary>
    /// <returns>Plugin name and version.</returns>
    [HttpGet("Ping")]
    public ActionResult<object> Ping() => Ok(new
    {
        Name = "JellyFetch",
        Version = Plugin.Instance?.Version?.ToString() ?? "unknown",
    });

    /// <summary>Submits an http(s) URL or magnet: URI for download.</summary>
    /// <param name="request">The submission.</param>
    /// <returns>201 with the created job.</returns>
    [HttpPost("Downloads")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<JobDto> Submit([FromBody] SubmitDownloadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            return BadRequest(new { Error = "Url is required." });
        }

        var category = ParseCategory(request.Category);
        if (category is null)
        {
            return BadRequest(new { Error = $"Unknown category '{request.Category}'. Use Auto, Series, Movie or Other." });
        }

        try
        {
            var job = _manager.Submit(new DownloadRequest
            {
                SourceUrl = request.Url.Trim(),
                CategoryHint = category.Value,
                LibraryId = string.IsNullOrWhiteSpace(request.LibraryId) ? null : request.LibraryId.Trim(),
            });
            return Created($"/Jellyfetch/Downloads/{job.Id}", JobDto.FromJob(job));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Submits a .torrent file. Send the raw file bytes as the request body with
    /// Content-Type: application/x-bittorrent (no multipart).
    /// </summary>
    /// <param name="category">Optional category hint: Auto|Series|Movie|Other.</param>
    /// <param name="libraryId">
    /// Optional explicit placement-library id (the <c>Id</c> from <c>GET /Jellyfetch/Libraries</c>).
    /// GATED: accepted and carried onto the job, but not yet honored by placement.
    /// </param>
    /// <returns>201 with the created job.</returns>
    [HttpPost("Downloads/Torrent")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<JobDto>> SubmitTorrent([FromQuery] string? category = null, [FromQuery] string? libraryId = null)
    {
        var parsedCategory = ParseCategory(category);
        if (parsedCategory is null)
        {
            return BadRequest(new { Error = $"Unknown category '{category}'. Use Auto, Series, Movie or Other." });
        }

        if (Request.ContentLength is > MaxTorrentFileBytes)
        {
            return BadRequest(new { Error = ".torrent file too large (max 10 MiB)." });
        }

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            await Request.Body.CopyToAsync(ms, HttpContext.RequestAborted).ConfigureAwait(false);
            bytes = ms.ToArray();
        }

        if (bytes.Length == 0)
        {
            return BadRequest(new { Error = "Empty request body; send the raw .torrent file bytes." });
        }

        if (bytes.Length > MaxTorrentFileBytes)
        {
            return BadRequest(new { Error = ".torrent file too large (max 10 MiB)." });
        }

        try
        {
            var job = _manager.Submit(new DownloadRequest
            {
                TorrentFileBase64 = Convert.ToBase64String(bytes),
                CategoryHint = parsedCategory.Value,
                LibraryId = string.IsNullOrWhiteSpace(libraryId) ? null : libraryId.Trim(),
            });
            return Created($"/Jellyfetch/Downloads/{job.Id}", JobDto.FromJob(job));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
    }

    /// <summary>Lists jobs, newest first.</summary>
    /// <param name="state">Optional state filter (case-insensitive), e.g. "Downloading".</param>
    /// <param name="includeChildren">When false (default) children of group jobs are omitted from the flat list.</param>
    /// <returns>The jobs.</returns>
    [HttpGet("Downloads")]
    public ActionResult<IReadOnlyList<JobDto>> List([FromQuery] string? state = null, [FromQuery] bool includeChildren = false)
    {
        JobState? stateFilter = null;
        if (!string.IsNullOrWhiteSpace(state))
        {
            if (!Enum.TryParse<JobState>(state, ignoreCase: true, out var parsed))
            {
                return BadRequest(new { Error = $"Unknown state '{state}'." });
            }

            stateFilter = parsed;
        }

        var jobs = _manager.GetJobs()
            .Where(j => includeChildren || j.ParentId is null)
            .Where(j => stateFilter is null || j.State == stateFilter)
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => JobDto.FromJob(j, _manager.GetChildren(j.Id).Count))
            .ToList();

        return Ok(jobs);
    }

    /// <summary>Gets a single job; group parents include their children.</summary>
    /// <param name="id">Job id.</param>
    /// <returns>The job, or 404.</returns>
    [HttpGet("Downloads/{id}")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<JobDto> Detail([FromRoute] Guid id)
    {
        var job = _manager.GetJob(id);
        if (job is null)
        {
            return NotFound();
        }

        var children = _manager.GetChildren(id);
        return Ok(JobDto.FromJob(job, children.Count, children.Select(c => JobDto.FromJob(c))));
    }

    /// <summary>Cancels a job (cascades to children for group parents).</summary>
    /// <param name="id">Job id.</param>
    /// <returns>204, 404, or 409 when already terminal.</returns>
    [HttpPost("Downloads/{id}/Cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult CancelJob([FromRoute] Guid id)
    {
        var job = _manager.GetJob(id);
        if (job is null)
        {
            return NotFound();
        }

        return _manager.Cancel(id) ? NoContent() : Conflict(new { Error = "Job is already in a terminal state." });
    }

    /// <summary>Retries a Failed or Cancelled job (group parents retry all failed/cancelled children).</summary>
    /// <param name="id">Job id.</param>
    /// <returns>200 with the updated job, 404, or 409 when not retryable.</returns>
    [HttpPost("Downloads/{id}/Retry")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<JobDto> RetryJob([FromRoute] Guid id)
    {
        var job = _manager.GetJob(id);
        if (job is null)
        {
            return NotFound();
        }

        if (!_manager.Retry(id))
        {
            return Conflict(new { Error = "Only Failed or Cancelled jobs can be retried." });
        }

        return Ok(JobDto.FromJob(_manager.GetJob(id)!, _manager.GetChildren(id).Count));
    }

    /// <summary>Deletes a terminal job from history (children included). Never deletes downloaded media files.</summary>
    /// <param name="id">Job id.</param>
    /// <returns>204, 404, or 409 when the job is still active.</returns>
    [HttpDelete("Downloads/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult DeleteJob([FromRoute] Guid id)
    {
        var job = _manager.GetJob(id);
        if (job is null)
        {
            return NotFound();
        }

        return _manager.Delete(id) ? NoContent() : Conflict(new { Error = "Only finished jobs can be deleted. Cancel it first." });
    }

    /// <summary>
    /// Re-files everything a completed job produced as a different category — the fix for a wrong
    /// automatic guess, and the post-hoc manual override ("no, that's a movie").
    ///
    /// <para>JOB-scoped on purpose. One download can become several library items (a 3-episode pack
    /// mis-filed as 3 movies), and correcting that item-by-item means N calls, N rescans and a client
    /// loop that can strand the library half-converted. Here the job's own produced-file list drives ONE
    /// validated plan: all files move together (so episode numbering comes out E01/E02/E03), every stale
    /// library entry is dropped, and one scoped rescan runs. The plan is validated before a single byte
    /// moves — a rejection has moved nothing.</para>
    ///
    /// <para>The rescan is ASYNCHRONOUS, so the response is 202 with the same
    /// <see cref="ConvertTypeResultDto"/> the item-level ConvertType returns: rebind by polling
    /// <c>GET /Jellyfetch/Metadata/Items/ByPath?path={ItemDirectory}</c>, never by a stale item id.</para>
    /// </summary>
    /// <param name="id">The completed job to re-file.</param>
    /// <param name="request">The target category, plus optional explicit series identity/numbering.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>202 with the rescan-pending result; 400 rejected; 403 permission; 404 unknown job; 409 superseded.</returns>
    [HttpPost("Downloads/{id}/Reclassify")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ConvertTypeResultDto>> Reclassify(
        [FromRoute] Guid id,
        [FromBody] ReclassifyJobRequest request,
        CancellationToken cancellationToken)
    {
        var job = _manager.GetJob(id);
        if (job is null)
        {
            return NotFound();
        }

        var category = ParseCategory(request.Category);
        if (category is null || category == MediaCategory.Auto)
        {
            return BadRequest(new
            {
                Error = $"Unknown or unusable category '{request.Category}'. Use Series, Movie or Other. "
                    + "Auto is not a re-filing target — it means 'no declaration', and re-filing IS a declaration.",
            });
        }

        if (request.Season is < 0 || request.Episode is < 0)
        {
            return BadRequest(new { Error = "Season and Episode must be zero or positive when supplied." });
        }

        var declaration = new SeriesDeclaration
        {
            SeriesName = request.SeriesName,
            Season = request.Season,
            Episode = request.Episode,
        };

        var result = await _library
            .ReclassifyJobAsync(
                job,
                category.Value,
                _manager.CollectProducedFiles(id),
                cancellationToken,
                declaration.IsEmpty ? null : declaration,
                request.LibraryId)
            .ConfigureAwait(false);

        if (result.Outcome == ConvertTypeResult.ConvertTypeOutcome.RescanPendingOutcome && result.Dto is not null)
        {
            // Only record the correction once the files have actually moved — a rejected re-file must
            // leave the job exactly as it was, marker included.
            _manager.ApplyReclassification(id, category.Value, result.Dto.MovedPaths);
            // The files moved, so the previously measured facts may describe the old location. Re-measure
            // the primary file at its new path (bounded; a miss leaves the facts null, never stale).
            await _manager.RefreshMediaFactsAsync(id, cancellationToken).ConfigureAwait(false);
        }

        return result.Outcome switch
        {
            ConvertTypeResult.ConvertTypeOutcome.NotFoundOutcome => NotFound(),
            ConvertTypeResult.ConvertTypeOutcome.RejectedOutcome => BadRequest(new { Error = result.Error }),
            ConvertTypeResult.ConvertTypeOutcome.PermissionDeniedOutcome =>
                StatusCode(StatusCodes.Status403Forbidden, new { Error = result.Error }),
            ConvertTypeResult.ConvertTypeOutcome.SupersededOutcome => Conflict(new { Error = result.Error }),
            _ => Accepted(result.Dto),
        };
    }

    /// <summary>
    /// Confirms that an uncertain automatic classification was RIGHT: clears the job's
    /// <c>CategoryAmbiguity</c> marker and promotes the guessed category to a declaration. Touches no
    /// files. Without this a correctly-guessed job would carry its marker forever, and a marker that is
    /// always on is one nobody reads.
    /// </summary>
    /// <param name="id">The job whose classification is being confirmed.</param>
    /// <returns>200 with the updated job; 404 when the job is unknown.</returns>
    [HttpPost("Downloads/{id}/ConfirmCategory")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<JobDto> ConfirmCategory([FromRoute] Guid id)
    {
        var job = _manager.ConfirmCategory(id);
        return job is null
            ? NotFound()
            : Ok(JobDto.FromJob(job, _manager.GetChildren(id).Count));
    }

    private static MediaCategory? ParseCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return MediaCategory.Auto;
        }

        return Enum.TryParse<MediaCategory>(category, ignoreCase: true, out var parsed) ? parsed : null;
    }
}
