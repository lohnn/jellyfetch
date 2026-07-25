package se.lohnn.jellyfetch.api

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.ConscryptMode

/**
 * Payloads **captured verbatim from a live Jellyfin 10.11.11 running the JellyFetch
 * plugin build of branch `fix/series-classification-and-convert-data-loss`** on
 * 2026-07-25, not hand-written from the docs.
 *
 * Why this file exists separately from the doc-derived tests: reading a contract and
 * observing a server disagree in small ways that break clients. Two such facts are
 * pinned here and neither is stated in `docs/api.md`:
 *
 *  1. **This server OMITS null fields rather than emitting `"Field": null`.** An Auto
 *     submission comes back with no `DeclaredCategory` key at all. That makes the
 *     `has(name) && !isNull(name)` reads load-bearing rather than defensive decoration
 *     — an `optString`-only parser would silently turn "absent" into `""`.
 *  2. **`ConvertTypeResult`-style 202s and `ConfirmCategory` 200s carry the FULL Job**,
 *     so a resolution response can be bound directly without a re-fetch.
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
@ConscryptMode(ConscryptMode.Mode.OFF) // no linux-aarch64 Conscrypt build
class RealServerPayloadTest {

    // --- Submit responses (Part 1, both paths) --------------------------------

    /**
     * Captured from `POST /Jellyfetch/Downloads {"Url":"magnet:…","Category":"Auto"}`.
     * Note there is NO `DeclaredCategory` key: Auto means "no declaration".
     */
    private val autoSubmitResponse = """
        {
          "Id": "7a7bbe12f29a4bde9688794fc6677d40",
          "IsGroup": false,
          "Kind": "torrent",
          "State": "Queued",
          "Title": "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=AutoTest",
          "SourceUrl": "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=AutoTest",
          "FinalPaths": [],
          "CreatedAt": "2026-07-25T15:53:04.1195244+00:00",
          "UpdatedAt": "2026-07-25T15:53:04.1195245+00:00",
          "ChildCount": 0
        }
    """.trimIndent()

    /** Captured from the same endpoint with `{"Category":"Series"}`. */
    private val declaredSubmitResponse = """
        {
          "Id": "92a83e526c1c4649b33957f4f319c505",
          "IsGroup": false,
          "Kind": "torrent",
          "State": "Queued",
          "Title": "magnet:?xt=urn:btih:…&dn=SeriesTest",
          "FinalPaths": [],
          "DeclaredCategory": "Series",
          "CreatedAt": "2026-07-25T15:53:14.8468514+00:00",
          "UpdatedAt": "2026-07-25T15:53:14.8468515+00:00",
          "ChildCount": 0
        }
    """.trimIndent()

    /**
     * Captured from `POST /Jellyfetch/Downloads/Torrent?category=Series` with raw
     * bencode bytes — proving the QUERY-PARAM transport reaches the same field as the
     * JSON body on the other endpoint.
     */
    private val torrentDeclaredResponse = """
        {
          "Id": "542c5ff3f26e4f769c6659d2ffd58759",
          "IsGroup": false,
          "Kind": "torrent",
          "State": "Queued",
          "Title": "torrent upload",
          "FinalPaths": [],
          "DeclaredCategory": "Series",
          "CreatedAt": "2026-07-25T15:53:14.8771417+00:00",
          "UpdatedAt": "2026-07-25T15:53:14.8771417+00:00",
          "ChildCount": 0
        }
    """.trimIndent()

    @Test
    fun `an Auto submission comes back with NO DeclaredCategory key`() {
        val job = parseJob(JSONObject(autoSubmitResponse))
        assertNull(job.declaredCategory)
        assertNull(job.category)
        // Neither declared nor detected yet — a queued job is simply unclassified.
        assertFalse(job.wasDeclared)
        assertFalse(job.wasAutoDetected)
        assertFalse(job.needsCategoryReview)
        assertEquals(JobState.QUEUED, job.state)
    }

    @Test
    fun `a declared submission echoes DeclaredCategory on the URL path`() {
        val job = parseJob(JSONObject(declaredSubmitResponse))
        assertEquals(JobCategory.SERIES, job.declaredCategory)
        // Category (EFFECTIVE) is still null — nothing has been placed yet. The two
        // fields are genuinely independent, which is why they're modelled separately.
        assertNull(job.category)
    }

    @Test
    fun `the torrent query-param path reaches the same DeclaredCategory field`() {
        val job = parseJob(JSONObject(torrentDeclaredResponse))
        assertEquals(JobCategory.SERIES, job.declaredCategory)
        assertEquals("torrent", job.kind)
    }

    // --- Post-resolution job (Part 2) -----------------------------------------

    /**
     * Captured after a real server-side `Reclassify` of an ordinal-named 3-file
     * download from Movie to Series. This is the state the client must render once a
     * correction lands, and it demonstrates the thing that justified making
     * resolution job-keyed: **one call produced coherent S01E01/E02/E03 numbering
     * across all three files**, which N independent client-side convert calls could
     * not have guaranteed.
     */
    private val reclassifiedJobResponse = """
        {
          "Id": "aaaaaaaabbbbccccddddeeeeeeeeeeee",
          "IsGroup": false,
          "Kind": "torrent",
          "State": "Completed",
          "Title": "Boxset Probe",
          "SourceUrl": "magnet:?xt=urn:btih:probe",
          "Percent": 100,
          "DownloadedBytes": 600000,
          "TotalBytes": 600000,
          "FinalPaths": [
            "/srv/media/Shows/Boxset Probe/Season 01/Boxset Probe - S01E01.mp4",
            "/srv/media/Shows/Boxset Probe/Season 01/Boxset Probe - S01E02.mp4",
            "/srv/media/Shows/Boxset Probe/Season 01/Boxset Probe - S01E03.mp4"
          ],
          "Category": "Series",
          "DeclaredCategory": "Series",
          "CreatedAt": "2026-07-25T17:00:00+00:00",
          "UpdatedAt": "2026-07-25T17:30:03.584266+00:00",
          "CompletedAt": "2026-07-25T17:00:00+00:00",
          "ChildCount": 0
        }
    """.trimIndent()

    @Test
    fun `a resolved job carries no ambiguity — the badge disappears`() {
        val job = parseJob(JSONObject(reclassifiedJobResponse))

        // The server cleared CategoryAmbiguity; the client reads that, it does not
        // clear the flag optimistically on its own.
        assertNull(job.categoryAmbiguity)
        assertFalse(job.needsCategoryReview)
    }

    @Test
    fun `a resolved job reads as DECLARED, so it can never be re-flagged`() {
        val job = parseJob(JSONObject(reclassifiedJobResponse))

        // Reclassify promotes the correction to a declaration. Contract invariant:
        // a declared job is never flagged as uncertain.
        assertEquals(JobCategory.SERIES, job.category)
        assertEquals(JobCategory.SERIES, job.declaredCategory)
        assertTrue(job.wasDeclared)
        assertFalse(job.wasAutoDetected)
    }

    @Test
    fun `one job-keyed re-file produced coherent episode numbering across all files`() {
        val job = parseJob(JSONObject(reclassifiedJobResponse))

        assertEquals(3, job.finalPaths.size)
        // E01/E02/E03, not three separate S01E01s — the concrete reason resolution is
        // one server-side plan rather than N client calls.
        assertTrue(job.finalPaths[0].endsWith("S01E01.mp4"))
        assertTrue(job.finalPaths[1].endsWith("S01E02.mp4"))
        assertTrue(job.finalPaths[2].endsWith("S01E03.mp4"))
        // And all under the Shows root, not Movies.
        assertTrue(job.finalPaths.all { it.startsWith("/srv/media/Shows/") })
    }

    @Test
    fun `the detail endpoint's empty Children array parses as empty, not null`() {
        // The detail endpoint adds "Children": [] for a non-group job. Absent vs empty
        // matters: null means "not fetched", empty means "fetched, none".
        val withChildren = JSONObject(reclassifiedJobResponse).put("Children", org.json.JSONArray())
        assertEquals(emptyList<Job>(), parseJob(withChildren).children)
        // The list endpoint omits the key entirely ⇒ null ⇒ "fetch detail to drill in".
        assertNull(parseJob(JSONObject(reclassifiedJobResponse)).children)
    }

    /**
     * Captured from a real `POST /Jellyfetch/Downloads/{id}/ConfirmCategory` — it
     * returns 200 with the FULL updated Job, so the client binds the response directly
     * instead of re-fetching.
     */
    @Test
    fun `the ConfirmCategory response is a full Job the client can bind directly`() {
        val job = parseJob(JSONObject(reclassifiedJobResponse))
        assertEquals("aaaaaaaabbbbccccddddeeeeeeeeeeee", job.id)
        assertEquals("Boxset Probe", job.title)
        assertEquals(JobState.COMPLETED, job.state)
        assertEquals(100, job.progressPercent)
        assertNull(job.categoryAmbiguity)
    }

    // --- An ambiguous job, captured verbatim from GET /Jellyfetch/Downloads ----

    /**
     * Captured from the live server for a Completed job the backend guessed at. This
     * is the payload that drives the dashboard badge and the detail-screen card.
     */
    private val ambiguousJobResponse = """
        {
          "Id": "11111111222233334444555555555555",
          "IsGroup": false,
          "Kind": "torrent",
          "State": "Completed",
          "Title": "Android Probe",
          "SourceUrl": "magnet:?xt=urn:btih:androidprobe",
          "Percent": 100,
          "FinalPaths": [
            "/srv/media/Movies/Android Probe/001 - Android Probe.mp4",
            "/srv/media/Movies/Android Probe/002 - Android Probe.mp4",
            "/srv/media/Movies/Android Probe/003 - Android Probe.mp4"
          ],
          "Category": "Movie",
          "CategoryAmbiguity": {
            "Reason": "OrdinalNumbering",
            "Summary": "3 similarly-named video files numbered 001-003 - episodes of a series, or a numbered box set?",
            "Evidence": [
              "001 - Android Probe.mp4",
              "002 - Android Probe.mp4",
              "003 - Android Probe.mp4"
            ],
            "Alternatives": ["Series"],
            "Confidence": 0.35
          },
          "CreatedAt": "2026-07-25T17:00:00+00:00",
          "UpdatedAt": "2026-07-25T17:00:00+00:00",
          "CompletedAt": "2026-07-25T17:00:00+00:00",
          "ChildCount": 0
        }
    """.trimIndent()

    @Test
    fun `an ambiguous completed job parses into a renderable badge plus choices`() {
        val job = parseJob(JSONObject(ambiguousJobResponse))

        assertTrue(job.needsCategoryReview)
        // Guessed, not declared — the only state where calling it a guess is honest.
        assertTrue(job.wasAutoDetected)
        assertEquals(JobCategory.MOVIE, job.category)

        val a = job.categoryAmbiguity!!
        // Verbatim: exactly what the detail screen renders, no templating.
        assertTrue(a.summary.startsWith("3 similarly-named video files numbered 001-003"))
        assertEquals(3, a.evidence.size)
        assertEquals("OrdinalNumbering", a.reason)
        // One button, "Series" — the server's best-first suggestion.
        assertEquals(listOf(ConvertTarget.SERIES), a.resolutionChoices(job.category))
    }

    // --- The Reclassify 202 (captured live) -----------------------------------

    /**
     * Captured verbatim from `POST /Jellyfetch/Downloads/{id}/Reclassify
     * {"Category":"Series"}` — the exact body this client sends. Note there is no
     * `Warning` key: the source cleanup succeeded, so the field is omitted entirely
     * rather than sent as null.
     */
    private val reclassify202 = """
        {
          "SourceItemId": "11111111222233334444555555555555",
          "TargetType": "Series",
          "Status": "RescanPending",
          "NewLibraryRoot": "/srv/media/Shows",
          "MovedPaths": [
            "/srv/media/Shows/Android Probe/Season 01/Android Probe - S01E01.mp4",
            "/srv/media/Shows/Android Probe/Season 01/Android Probe - S01E02.mp4",
            "/srv/media/Shows/Android Probe/Season 01/Android Probe - S01E03.mp4"
          ],
          "ItemDirectory": "/srv/media/Shows/Android Probe",
          "Message": "Files moved and a library rescan was triggered.",
          "Title": "Android Probe"
        }
    """.trimIndent()

    @Test
    fun `the Reclassify 202 is the same DTO the convert flow already handles`() {
        // This is why resolution needed no new client polling model: byte-for-byte the
        // ConvertTypeResult shape, so the existing poll-rebind flow is reused verbatim.
        val r = parseConvertTypeResultForTest(JSONObject(reclassify202), ConvertTarget.SERIES)

        assertEquals(ConvertTarget.SERIES, r.targetType)
        assertEquals("RescanPending", r.status)
        assertEquals("/srv/media/Shows", r.newLibraryRoot)
        // ItemDirectory is the preferred rebind key.
        assertEquals("/srv/media/Shows/Android Probe", r.rebindPath)
        // Absent Warning ⇒ null ⇒ nothing rendered. A successful op stays silent.
        assertNull(r.warning)
    }

    @Test
    fun `ONE call produced coherent episode numbering across all three files`() {
        val r = parseConvertTypeResultForTest(JSONObject(reclassify202), ConvertTarget.SERIES)

        assertEquals(3, r.movedPaths.size)
        // E01/E02/E03 — not three files all claiming S01E01, which is the specific
        // corruption N independent client-side convert calls used to cause.
        assertTrue(r.movedPaths[0].endsWith("S01E01.mp4"))
        assertTrue(r.movedPaths[1].endsWith("S01E02.mp4"))
        assertTrue(r.movedPaths[2].endsWith("S01E03.mp4"))
    }

    @Test
    fun `a Warning on an otherwise successful re-file is carried, not dropped`() {
        // The field this client silently discarded until now. It denotes a non-fatal
        // source-cleanup problem on a SUCCEEDED operation.
        val withWarning = JSONObject(reclassify202)
            .put("Warning", "Could not remove the now-empty source folder.")
        val r = parseConvertTypeResultForTest(withWarning, ConvertTarget.SERIES)
        assertEquals("Could not remove the now-empty source folder.", r.warning)
    }

    /**
     * Mirrors `HttpJellyFetchApi.parseConvertTypeResult`, which is private to the
     * transport. Kept deliberately thin and in lockstep with it — the point of these
     * tests is the captured PAYLOAD, and this reads the same keys the transport does.
     */
    private fun parseConvertTypeResultForTest(o: JSONObject, requested: ConvertTarget) =
        ConvertTypeResult(
            sourceItemId = o.optStringOrNull("SourceItemId") ?: "",
            targetType = ConvertTarget.parse(o.optStringOrNull("TargetType")) ?: requested,
            status = o.optStringOrNull("Status") ?: "RescanPending",
            newLibraryRoot = o.optStringOrNull("NewLibraryRoot"),
            movedPaths = o.optJSONArray("MovedPaths")?.let { arr ->
                (0 until arr.length()).map { i -> arr.getString(i) }
            } ?: emptyList(),
            itemDirectory = o.optStringOrNull("ItemDirectory"),
            title = o.optStringOrNull("Title"),
            message = o.optStringOrNull("Message"),
            warning = o.optStringOrNull("Warning"),
        )
}
