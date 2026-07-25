package se.lohnn.jellyfetch.detail

import androidx.compose.runtime.Composable
import androidx.compose.ui.tooling.preview.Preview
import com.android.tools.screenshot.PreviewTest
import se.lohnn.jellyfetch.api.CategoryAmbiguity
import se.lohnn.jellyfetch.api.ConvertTarget
import se.lohnn.jellyfetch.api.Job
import se.lohnn.jellyfetch.api.JobCategory
import se.lohnn.jellyfetch.api.JobState
import se.lohnn.jellyfetch.api.LibraryItem
import se.lohnn.jellyfetch.api.LibraryItemType
import se.lohnn.jellyfetch.ui.theme.JellyFetchTheme

/**
 * Screenshot-test previews for the job-detail screen. Renders the stateless
 * [JobDetailScreen] over the meaningful [JobDetailState] shapes: a downloading
 * job, a failed job with a full copyable error, and a completed job with a
 * resolved Jellyfin-match metadata card (the "Fix metadata" entry point).
 */
private val downloadingJob = Job(
    id = "j1", title = "Sinners (2025)", state = JobState.DOWNLOADING,
    progressPercent = 42, speedBytesPerSec = 3_500_000, etaSeconds = 185,
    category = JobCategory.MOVIE, sourceUrl = "https://www.svtplay.se/video/abc",
    createdAt = "2026-07-15T10:00:00+00:00",
)

private val failedJob = Job(
    id = "j2", title = "Broken torrent", state = JobState.FAILED,
    errorMessage = "No peers found after 5m — the torrent may be dead. Try:\n  sudo chown -R jellyfin /media/downloads",
    createdAt = "2026-07-15T10:00:00+00:00",
)

private val completedJob = Job(
    id = "j3", title = "The Matrix (1999)", state = JobState.COMPLETED,
    progressPercent = 100, category = JobCategory.MOVIE,
    finalPaths = listOf("/media/movies/The Matrix (1999)/The Matrix (1999).mkv"),
    completedAt = "2026-07-15T11:00:00+00:00",
)

private val sampleMatched = LibraryItem(
    id = "42", name = "The Matrix", year = 1999, type = LibraryItemType.MOVIE,
    providerIds = mapOf("Tmdb" to "603", "Imdb" to "tt0133093"),
)

@Composable
private fun PreviewDetail(state: JobDetailState, dark: Boolean) {
    JellyFetchTheme(darkTheme = dark) {
        JobDetailScreen(state = state, onBack = {}, onCopyError = {}, onFixMetadata = {})
    }
}

@PreviewTest
@Preview(name = "Detail · downloading · light", widthDp = 400, heightDp = 700)
@Composable
fun DetailDownloadingLight() = PreviewDetail(JobDetailState(downloadingJob), dark = false)

@PreviewTest
@Preview(name = "Detail · failed + error · dark", widthDp = 400, heightDp = 700)
@Composable
fun DetailFailedDark() = PreviewDetail(JobDetailState(failedJob), dark = true)

@PreviewTest
@Preview(name = "Detail · completed + metadata · light", widthDp = 400, heightDp = 700)
@Composable
fun DetailCompletedMetadataLight() =
    PreviewDetail(JobDetailState(completedJob, metadata = MetadataState.Loaded(sampleMatched)), dark = false)

@PreviewTest
@Preview(name = "Detail · completed + metadata · dark", widthDp = 400, heightDp = 700)
@Composable
fun DetailCompletedMetadataDark() =
    PreviewDetail(JobDetailState(completedJob, metadata = MetadataState.Loaded(sampleMatched)), dark = true)

// --- Ambiguous classification ("we guessed") ---------------------------------
//
// The real Wayside case that motivated the whole change: three ordinal-named
// files that a series and a numbered box set are genuinely indistinguishable by.
// The Summary and Evidence lines here are shaped exactly like the server's — they
// are rendered verbatim, so the preview is also the check that a long, real
// sentence lays out sanely rather than being clipped.

private val ambiguousJob = Job(
    id = "j4", title = "Wayside", state = JobState.COMPLETED,
    progressPercent = 100, category = JobCategory.MOVIE,
    finalPaths = listOf(
        "/media/movies/Wayside/001 - Wayside.mp4",
        "/media/movies/Wayside/002 - Wayside.mp4",
        "/media/movies/Wayside/003 - Wayside.mp4",
    ),
    completedAt = "2026-07-25T11:00:00+00:00",
    categoryAmbiguity = CategoryAmbiguity(
        summary = "3 similarly-named video files numbered 001-003 — episodes of a series, " +
            "or a numbered box set?",
        reason = "OrdinalNumbering",
        evidence = listOf("001 - Wayside.mp4", "002 - Wayside.mp4", "003 - Wayside.mp4"),
        alternatives = listOf(ConvertTarget.SERIES),
    ),
)

@PreviewTest
@Preview(name = "Detail · guessed category · light", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguousLight() = PreviewDetail(JobDetailState(ambiguousJob), dark = false)

@PreviewTest
@Preview(name = "Detail · guessed category · dark", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguousDark() = PreviewDetail(JobDetailState(ambiguousJob), dark = true)

/** No server Alternatives — the UI must still offer every other kind. */
@PreviewTest
@Preview(name = "Detail · guessed, no alternatives · light", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguousNoAlternativesLight() = PreviewDetail(
    JobDetailState(
        ambiguousJob.copy(
            categoryAmbiguity = ambiguousJob.categoryAmbiguity!!.copy(alternatives = emptyList()),
        ),
    ),
    dark = false,
)

/** Files moved, library index catching up — deliberately NOT reported as "done". */
@PreviewTest
@Preview(name = "Detail · re-filing, rescanning · light", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguityRescanningLight() = PreviewDetail(
    JobDetailState(ambiguousJob, ambiguityResolution = AmbiguityResolution.Rescanning),
    dark = false,
)

/** Terminal success, with a non-fatal cleanup warning riding along. */
@PreviewTest
@Preview(name = "Detail · re-filed + warning · light", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguityDoneLight() = PreviewDetail(
    JobDetailState(
        completedJob,
        ambiguityResolution = AmbiguityResolution.Done(
            message = "Re-filed. Jellyfin has picked up the new location.",
            warning = "Could not remove the now-empty source folder.",
        ),
    ),
    dark = false,
)

/** A 403 the user can actually act on — the server's own message, not a paraphrase. */
@PreviewTest
@Preview(name = "Detail · re-file failed · light", widthDp = 400, heightDp = 760)
@Composable
fun DetailAmbiguityFailedLight() = PreviewDetail(
    JobDetailState(
        ambiguousJob,
        ambiguityResolution = AmbiguityResolution.Failed(
            "Permission denied writing /srv/media/shows. Run: " +
                "sudo chown -R jellyfin:jellyfin /srv/media/shows",
        ),
    ),
    dark = false,
)
