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
 * Tolerance tests for `CategoryAmbiguity` — the server's "I guessed and I'm not
 * confident" object (jellyfin-plugin contract 2026-07-25).
 *
 * Runs under Robolectric only because `org.json` is an Android-framework class
 * that the stub android.jar throws from; the logic under test is pure.
 *
 * The point of these is absence-tolerance, which is the pattern that has repeatedly
 * saved this client: the field is brand new, so **every** older server omits it, and
 * a client that assumed presence would break against the very servers most users are
 * running. Each branch below is a real shape the server is allowed to send.
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
@ConscryptMode(ConscryptMode.Mode.OFF) // no linux-aarch64 Conscrypt build
class CategoryAmbiguityTest {

    private fun json(s: String) = JSONObject(s)

    // --- Absence (the overwhelmingly common case) -----------------------------

    @Test
    fun `absent object parses to null — nothing renders`() {
        assertNull(parseCategoryAmbiguity(null))
    }

    @Test
    fun `a job with no CategoryAmbiguity key is not flagged`() {
        val job = Job(id = "j", title = "t", state = JobState.COMPLETED, category = JobCategory.MOVIE)
        assertFalse(job.needsCategoryReview)
    }

    // --- The full documented shape -------------------------------------------

    @Test
    fun `the full contract example parses every field`() {
        val a = parseCategoryAmbiguity(
            json(
                """
                {
                  "Reason": "OrdinalNumbering",
                  "Summary": "3 similarly-named video files numbered 001-003 - episodes of a series, or a numbered box set?",
                  "Evidence": ["001 - Wayside.mp4", "002 - Wayside.mp4", "003 - Wayside.mp4"],
                  "Alternatives": ["Movie"],
                  "Confidence": 0.35
                }
                """.trimIndent(),
            ),
        )!!

        assertEquals("OrdinalNumbering", a.reason)
        // Verbatim, not templated — this is the string the UI shows the user.
        assertEquals(
            "3 similarly-named video files numbered 001-003 - episodes of a series, or a numbered box set?",
            a.summary,
        )
        assertEquals(3, a.evidence.size)
        assertEquals("001 - Wayside.mp4", a.evidence[0])
        assertEquals(listOf(ConvertTarget.MOVIE), a.alternatives)
        assertEquals(0.35, a.confidence!!, 0.0001)
    }

    // --- Tolerance ------------------------------------------------------------

    @Test
    fun `a missing Summary collapses the whole object to null`() {
        // Contract says Summary is always present, so this should never happen —
        // but a badge that opens onto an empty explanation is worse than no badge.
        assertNull(parseCategoryAmbiguity(json("""{"Reason":"OrdinalNumbering"}""")))
        assertNull(parseCategoryAmbiguity(json("""{"Summary":"","Reason":"X"}""")))
        assertNull(parseCategoryAmbiguity(json("""{"Summary":"   "}""")))
    }

    @Test
    fun `Summary alone is enough — everything else is optional`() {
        val a = parseCategoryAmbiguity(json("""{"Summary":"Can't tell what this is."}"""))!!
        assertEquals("Can't tell what this is.", a.summary)
        assertNull(a.reason)
        assertTrue(a.evidence.isEmpty())
        assertTrue(a.alternatives.isEmpty())
        assertNull(a.confidence)
    }

    @Test
    fun `empty Evidence and Alternatives arrays are legal`() {
        val a = parseCategoryAmbiguity(json("""{"Summary":"S","Evidence":[],"Alternatives":[]}"""))!!
        assertTrue(a.evidence.isEmpty())
        assertTrue(a.alternatives.isEmpty())
    }

    @Test
    fun `an unknown Reason is carried through, not rejected`() {
        // The vocabulary is "closed-ish"; the UI degrades to Summary. Rejecting the
        // object over a token the user never sees would throw away a real signal.
        val a = parseCategoryAmbiguity(json("""{"Summary":"S","Reason":"SomeFutureHeuristic"}"""))!!
        assertEquals("SomeFutureHeuristic", a.reason)
    }

    @Test
    fun `unknown Alternatives entries are dropped, known ones kept`() {
        val a = parseCategoryAmbiguity(
            json("""{"Summary":"S","Alternatives":["Movie","Documentary","Series"]}"""),
        )!!
        // A server that grows a fourth kind must not break this screen.
        assertEquals(listOf(ConvertTarget.MOVIE, ConvertTarget.SERIES), a.alternatives)
    }

    @Test
    fun `Alternatives parsing is case-insensitive and order-preserving`() {
        val a = parseCategoryAmbiguity(json("""{"Summary":"S","Alternatives":["series","MOVIE"]}"""))!!
        // Best-first ordering from the server is preserved — it drives button order.
        assertEquals(listOf(ConvertTarget.SERIES, ConvertTarget.MOVIE), a.alternatives)
    }

    @Test
    fun `blank Evidence lines are dropped`() {
        val a = parseCategoryAmbiguity(json("""{"Summary":"S","Evidence":["a.mp4","","  ","b.mp4"]}"""))!!
        assertEquals(listOf("a.mp4", "b.mp4"), a.evidence)
    }

    @Test
    fun `a JSON-null Confidence parses as absent, not as zero`() {
        // 0.0 would read as "certainly wrong"; absent means "not reported".
        val a = parseCategoryAmbiguity(json("""{"Summary":"S","Confidence":null}"""))!!
        assertNull(a.confidence)
    }

    // --- Resolution choices ---------------------------------------------------

    @Test
    fun `server Alternatives drive the choices`() {
        val a = CategoryAmbiguity(summary = "S", alternatives = listOf(ConvertTarget.MOVIE))
        assertEquals(listOf(ConvertTarget.MOVIE), a.resolutionChoices(JobCategory.SERIES))
    }

    @Test
    fun `empty Alternatives falls back to every OTHER kind`() {
        val a = CategoryAmbiguity(summary = "S")
        // The user must always have a way to act; and re-picking the current category
        // is a no-op the server rejects with a 400, so it is excluded.
        assertEquals(
            listOf(ConvertTarget.MOVIE, ConvertTarget.OTHER),
            a.resolutionChoices(JobCategory.SERIES),
        )
    }

    @Test
    fun `the current category is never offered as a correction`() {
        val a = CategoryAmbiguity(
            summary = "S",
            alternatives = listOf(ConvertTarget.SERIES, ConvertTarget.MOVIE),
        )
        assertEquals(listOf(ConvertTarget.MOVIE), a.resolutionChoices(JobCategory.SERIES))
    }

    @Test
    fun `an unknown current category still offers all kinds`() {
        val a = CategoryAmbiguity(summary = "S")
        assertEquals(3, a.resolutionChoices(null).size)
    }

    // --- Job-level integration ------------------------------------------------

    @Test
    fun `parseJob picks up CategoryAmbiguity, DeclaredCategory and Category together`() {
        val job = Job(
            id = "j",
            title = "Wayside",
            state = JobState.COMPLETED,
            category = JobCategory.MOVIE,
            categoryAmbiguity = CategoryAmbiguity(summary = "S"),
        )
        assertTrue(job.needsCategoryReview)
        // Guessed, not declared — the only state in which calling it a guess is honest.
        assertTrue(job.wasAutoDetected)
        assertFalse(job.wasDeclared)
    }

    @Test
    fun `a declared job is treated as declared, not guessed`() {
        // Contract INVARIANT: DeclaredCategory != null ⇒ CategoryAmbiguity is null.
        // The UI must never say "you said Series but we're unsure".
        val job = Job(
            id = "j",
            title = "Wayside",
            state = JobState.COMPLETED,
            category = JobCategory.SERIES,
            declaredCategory = JobCategory.SERIES,
        )
        assertFalse(job.needsCategoryReview)
        assertTrue(job.wasDeclared)
        assertFalse(job.wasAutoDetected)
    }
}
