package se.lohnn.jellyfetch.detail

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import se.lohnn.jellyfetch.api.CategoryAmbiguity
import se.lohnn.jellyfetch.api.ConvertTarget
import se.lohnn.jellyfetch.api.ConvertTypeResult
import se.lohnn.jellyfetch.api.JellyFetchApi
import se.lohnn.jellyfetch.api.Job
import se.lohnn.jellyfetch.api.JobCategory
import se.lohnn.jellyfetch.api.JobState
import se.lohnn.jellyfetch.api.LibraryInfo
import se.lohnn.jellyfetch.api.LibraryItem
import se.lohnn.jellyfetch.api.LibraryItemPage
import se.lohnn.jellyfetch.api.LibraryItemType
import se.lohnn.jellyfetch.api.RemoteSearchCandidate
import se.lohnn.jellyfetch.api.SubmitCategory

/**
 * Pure-JVM tests for resolving an ambiguous classification from the job-detail
 * screen (jellyfin-plugin contract 2026-07-25). No Robolectric: the state-holder is
 * android-free and the retry scheduler is overridden to run inline, so the whole
 * async flow — call, 202, poll-rebind, refresh — executes synchronously.
 *
 * What these pin, and why each matters:
 *
 *  • **One call, never a loop.** An ambiguous download can produce N library items.
 *    Resolving it client-side as N convert calls could half-succeed and couldn't
 *    guarantee coherent episode numbering, so the client must issue exactly one
 *    request and never enumerate the items.
 *  • **The badge is retired by the SERVER, not by client optimism.** Ambiguity clears
 *    because the refreshed job says so.
 *  • **"That's right" moves no files.** A correct guess must be dismissible, or a
 *    correct answer badges forever and the marker becomes wallpaper.
 *  • **A 202 is not "done".** The files have moved but Jellyfin hasn't reindexed;
 *    claiming completion early makes the library look unchanged.
 */
class AmbiguityResolutionTest {

    private val ambiguity = CategoryAmbiguity(
        summary = "3 similarly-named video files numbered 001-003 — series or box set?",
        reason = "OrdinalNumbering",
        evidence = listOf("001 - Wayside.mp4", "002 - Wayside.mp4", "003 - Wayside.mp4"),
        alternatives = listOf(ConvertTarget.SERIES),
    )

    private fun flaggedJob() = Job(
        id = "job-1",
        title = "Wayside",
        state = JobState.COMPLETED,
        category = JobCategory.MOVIE,
        finalPaths = listOf("/media/movies/Wayside/001 - Wayside.mp4"),
        categoryAmbiguity = ambiguity,
    )

    private val convertResult = ConvertTypeResult(
        sourceItemId = "job-1",
        targetType = ConvertTarget.SERIES,
        status = "RescanPending",
        movedPaths = listOf("/media/series/Wayside/Season 01/Wayside - S01E01.mp4"),
        itemDirectory = "/media/series/Wayside",
    )

    /** Synchronous, scriptable, and counts every call so "exactly once" is provable. */
    private class FakeApi(
        var reclassify: Result<ConvertTypeResult>? = null,
        var confirm: Result<Job>? = null,
        var detail: Result<Job>? = null,
        /** Successive getItemByPath answers; null = "not indexed yet". */
        val byPath: MutableList<LibraryItem?> = mutableListOf(),
    ) : JellyFetchApi {
        var reclassifyCalls = 0
        var confirmCalls = 0
        var byPathCalls = 0
        var convertTypeCalls = 0
        var lastReclassify: Triple<String, ConvertTarget, String?>? = null

        override fun reclassifyJob(
            jobId: String,
            category: ConvertTarget,
            seriesName: String?,
            season: Int?,
            episode: Int?,
            libraryId: String?,
            callback: (Result<ConvertTypeResult>) -> Unit,
        ) {
            reclassifyCalls++
            lastReclassify = Triple(jobId, category, seriesName)
            reclassify?.let(callback)
        }

        override fun confirmJobCategory(jobId: String, callback: (Result<Job>) -> Unit) {
            confirmCalls++
            confirm?.let(callback)
        }

        override fun getJobDetail(id: String, callback: (Result<Job>) -> Unit) {
            detail?.let(callback)
        }

        override fun getItemByPath(path: String, callback: (Result<LibraryItem?>) -> Unit) {
            byPathCalls++
            val next = if (byPath.isNotEmpty()) byPath.removeAt(0) else null
            callback(Result.success(next))
        }

        override fun convertType(itemId: String, target: ConvertTarget, callback: (Result<ConvertTypeResult>) -> Unit) {
            // Must NEVER be reached from a job row — resolution is job-keyed.
            convertTypeCalls++
        }

        override fun testConnection(callback: (Result<Unit>) -> Unit) = Unit
        override fun listLibraries(callback: (Result<List<LibraryInfo>>) -> Unit) = Unit
        override fun submitUrl(url: String, libraryId: String?, category: SubmitCategory, callback: (Result<String>) -> Unit) = Unit
        override fun submitTorrent(fileName: String, bytes: ByteArray, libraryId: String?, category: SubmitCategory, callback: (Result<String>) -> Unit) = Unit
        override fun listJobs(callback: (Result<List<Job>>) -> Unit) = Unit
        override fun cancelJob(id: String, callback: (Result<Unit>) -> Unit) = Unit
        override fun retryJob(id: String, callback: (Result<Unit>) -> Unit) = Unit
        override fun removeJob(id: String, callback: (Result<Unit>) -> Unit) = Unit
        override fun getJobLibraryItem(jobId: String, callback: (Result<LibraryItem?>) -> Unit) = Unit
        override fun listLibraryItems(query: String?, type: LibraryItemType?, startIndex: Int, limit: Int, callback: (Result<LibraryItemPage>) -> Unit) = Unit
        override fun searchRemoteMetadata(itemId: String, searchType: LibraryItemType, name: String, year: Int?, callback: (Result<List<RemoteSearchCandidate>>) -> Unit) = Unit
        override fun applyCorrectionByResult(itemId: String, candidate: RemoteSearchCandidate, callback: (Result<Unit>) -> Unit) = Unit
        override fun applyCorrectionByProvider(itemId: String, searchType: LibraryItemType, provider: String, providerId: String, callback: (Result<Unit>) -> Unit) = Unit
    }

    /** Runs the rebind retry inline so the poll loop is synchronous (no Looper). */
    private class TestVm(job: Job, api: JellyFetchApi) : JobDetailViewModel(job, { api }) {
        override fun scheduleRetry(block: () -> Unit) = block()
    }

    private fun vm(api: FakeApi, job: Job = flaggedJob()) = TestVm(job, api)

    private val resolvedItem = LibraryItem(id = "item-9", name = "Wayside", type = LibraryItemType.SERIES)

    // --- Correcting the guess -------------------------------------------------

    @Test
    fun `resolving issues exactly ONE job-keyed call, never a per-item convert`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null, category = JobCategory.SERIES)),
            byPath = mutableListOf(resolvedItem),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        assertEquals(1, api.reclassifyCalls)
        // The client never pivots job → item, and never loops: N could be 3.
        assertEquals(0, api.convertTypeCalls)
        assertEquals("job-1" to ConvertTarget.SERIES, api.lastReclassify!!.first to api.lastReclassify!!.second)
    }

    @Test
    fun `success is only reported after the rescan actually lands`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null)),
            // Two "not indexed yet" answers, then the item appears.
            byPath = mutableListOf(null, null, resolvedItem),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        assertEquals(3, api.byPathCalls)
        val outcome = sut.state.value.ambiguityResolution
        assertTrue(outcome is AmbiguityResolution.Done)
        assertEquals(JobDetailViewModel.RESOLVED_MESSAGE, (outcome as AmbiguityResolution.Done).message)
    }

    @Test
    fun `a slow rescan is reported honestly, not as a failure`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null)),
            byPath = mutableListOf(), // never resolves
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        // Bounded, not infinite — and the re-file DID succeed, so this is "slow to
        // appear", not an error the user should act on.
        assertEquals(JobDetailViewModel.REBIND_ATTEMPTS, api.byPathCalls)
        val outcome = sut.state.value.ambiguityResolution
        assertTrue(outcome is AmbiguityResolution.Done)
        assertEquals(JobDetailViewModel.RESOLVED_SLOW_MESSAGE, (outcome as AmbiguityResolution.Done).message)
    }

    @Test
    fun `the badge is retired by the refreshed job, not by client optimism`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null, category = JobCategory.SERIES)),
            byPath = mutableListOf(resolvedItem),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        // The server cleared it; we re-read rather than assuming.
        assertNull(sut.state.value.job.categoryAmbiguity)
        assertEquals(false, sut.state.value.job.needsCategoryReview)
    }

    @Test
    fun `a missing rebind path still reports success rather than inventing a failure`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult.copy(itemDirectory = null, movedPaths = emptyList())),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null)),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        // Nothing stable to poll — but the move happened, so don't cry failure.
        assertEquals(0, api.byPathCalls)
        assertTrue(sut.state.value.ambiguityResolution is AmbiguityResolution.Done)
    }

    @Test
    fun `a non-fatal Warning rides along with success, not as an error`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult.copy(warning = "Could not remove the empty source folder.")),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null)),
            byPath = mutableListOf(resolvedItem),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        val outcome = sut.state.value.ambiguityResolution as AmbiguityResolution.Done
        assertEquals("Could not remove the empty source folder.", outcome.warning)
    }

    @Test
    fun `a server rejection surfaces the server's own message`() {
        val api = FakeApi(
            reclassify = Result.failure(
                IllegalStateException("Permission denied writing /srv/media/shows — run chown jellyfin:jellyfin."),
            ),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)

        val outcome = sut.state.value.ambiguityResolution
        assertTrue(outcome is AmbiguityResolution.Failed)
        // W-056: the server message distinguishes 403-permission from 409-superseded
        // from 400-no-op; paraphrasing it would destroy the actionable part.
        assertTrue((outcome as AmbiguityResolution.Failed).message.contains("chown"))
        // Nothing moved, so the flag must survive for a retry.
        assertTrue(sut.state.value.job.needsCategoryReview)
    }

    @Test
    fun `a second tap while a re-file is in flight is ignored`() {
        // The server is moving real files; a racing second command is not a
        // faster correction, it's a corrupted one.
        val api = FakeApi(reclassify = null) // never calls back — stays in flight
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES)
        sut.resolveAmbiguity(ConvertTarget.MOVIE)
        sut.confirmCategoryGuess()

        assertEquals(1, api.reclassifyCalls)
        assertEquals(0, api.confirmCalls)
    }

    // --- Accepting the guess --------------------------------------------------

    @Test
    fun `confirming moves no files and clears the flag`() {
        val confirmed = flaggedJob().copy(
            categoryAmbiguity = null,
            declaredCategory = JobCategory.MOVIE,
        )
        val api = FakeApi(confirm = Result.success(confirmed))
        val sut = vm(api)

        sut.confirmCategoryGuess()

        assertEquals(1, api.confirmCalls)
        // No re-file, no rebind polling — this is a pure state change.
        assertEquals(0, api.reclassifyCalls)
        assertEquals(0, api.byPathCalls)
        assertNull(sut.state.value.job.categoryAmbiguity)
        // The guess is now the user's declaration, so it can never be re-flagged.
        assertEquals(JobCategory.MOVIE, sut.state.value.job.declaredCategory)
        assertTrue(sut.state.value.job.wasDeclared)
    }

    @Test
    fun `a failed confirm keeps the flag and says why`() {
        val api = FakeApi(confirm = Result.failure(IllegalStateException("Job not found (HTTP 404).")))
        val sut = vm(api)

        sut.confirmCategoryGuess()

        assertTrue(sut.state.value.ambiguityResolution is AmbiguityResolution.Failed)
        assertTrue(sut.state.value.job.needsCategoryReview)
    }

    @Test
    fun `the outcome message can be dismissed back to idle`() {
        val api = FakeApi(confirm = Result.success(flaggedJob().copy(categoryAmbiguity = null)))
        val sut = vm(api)

        sut.confirmCategoryGuess()
        assertTrue(sut.state.value.ambiguityResolution is AmbiguityResolution.Done)

        sut.clearResolutionMessage()
        assertEquals(AmbiguityResolution.Idle, sut.state.value.ambiguityResolution)
    }

    // --- Series naming --------------------------------------------------------

    @Test
    fun `a series name is forwarded so N episodes gather into ONE series`() {
        val api = FakeApi(
            reclassify = Result.success(convertResult),
            detail = Result.success(flaggedJob().copy(categoryAmbiguity = null)),
            byPath = mutableListOf(resolvedItem),
        )
        val sut = vm(api)

        sut.resolveAmbiguity(ConvertTarget.SERIES, seriesName = "Wayside")

        assertEquals("Wayside", api.lastReclassify!!.third)
    }
}
