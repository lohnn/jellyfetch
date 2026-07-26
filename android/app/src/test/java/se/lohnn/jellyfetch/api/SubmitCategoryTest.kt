package se.lohnn.jellyfetch.api

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Wire-level tests for the kind DECLARATION (`Category` on submit) — the client
 * half of the fix for "a series downloaded via magnet landed as N standalone
 * movies".
 *
 * These assert the two things a compiler cannot: the exact tokens sent, and the
 * fact that the two submit endpoints carry the SAME logical field by DIFFERENT
 * mechanisms. Getting the torrent path wrong is silent — an unknown query param is
 * simply ignored by the server and the download misfiles exactly as before — so it
 * gets pinned here rather than trusted to a code review.
 *
 * Contract source: docs/api.md (§ POST /Jellyfetch/Downloads, § POST
 * /Jellyfetch/Downloads/Torrent) + jellyfin-plugin's HIVEmind answer of
 * 2026-07-25 (A1/A2).
 */
class SubmitCategoryTest {

    // --- Wire tokens ---------------------------------------------------------

    @Test
    fun `wire tokens are the documented PascalCase vocabulary`() {
        assertEquals("Auto", SubmitCategory.AUTO.wireName)
        assertEquals("Movie", SubmitCategory.MOVIE.wireName)
        assertEquals("Series", SubmitCategory.SERIES.wireName)
        assertEquals("Other", SubmitCategory.OTHER.wireName)
    }

    @Test
    fun `only Auto is a non-declaration`() {
        assertFalse(SubmitCategory.AUTO.isDeclaration)
        assertTrue(SubmitCategory.MOVIE.isDeclaration)
        assertTrue(SubmitCategory.SERIES.isDeclaration)
        // Other is a REAL placement category (falls to the movies-type root), not a
        // synonym for Auto — jellyfin-plugin was explicit about this.
        assertTrue(SubmitCategory.OTHER.isDeclaration)
    }

    @Test
    fun `parse is tolerant and case-insensitive, defaulting to Auto`() {
        assertEquals(SubmitCategory.SERIES, SubmitCategory.parse("series"))
        assertEquals(SubmitCategory.SERIES, SubmitCategory.parse("SERIES"))
        assertEquals(SubmitCategory.MOVIE, SubmitCategory.parse("  Movie "))
        assertEquals(SubmitCategory.OTHER, SubmitCategory.parse("other"))
        assertEquals(SubmitCategory.AUTO, SubmitCategory.parse("Auto"))
        // Unknown/absent/blank never throws — it degrades to "no declaration".
        assertEquals(SubmitCategory.AUTO, SubmitCategory.parse(null))
        assertEquals(SubmitCategory.AUTO, SubmitCategory.parse(""))
        assertEquals(SubmitCategory.AUTO, SubmitCategory.parse("   "))
        assertEquals(SubmitCategory.AUTO, SubmitCategory.parse("Documentary"))
    }

    @Test
    fun `declaredJobCategory bridges the request enum to the response enum`() {
        // Auto is "no declaration" — the server records null, NOT a category.
        assertNull(SubmitCategory.AUTO.declaredJobCategory)
        assertEquals(JobCategory.MOVIE, SubmitCategory.MOVIE.declaredJobCategory)
        assertEquals(JobCategory.SERIES, SubmitCategory.SERIES.declaredJobCategory)
        assertEquals(JobCategory.OTHER, SubmitCategory.OTHER.declaredJobCategory)
    }

    @Test
    fun `every declarable kind maps onto a response category`() {
        // Guards the two enums drifting apart: any new declarable value must have a
        // JobCategory to come back as, or "did the server honor me?" is unanswerable.
        SubmitCategory.entries.filter { it.isDeclaration }.forEach {
            assertEquals(
                "no declaredJobCategory for $it",
                it.wireName,
                it.declaredJobCategory?.name?.lowercase()?.replaceFirstChar(Char::uppercase),
            )
        }
    }

    // --- The torrent path's query-param transport ----------------------------
    //
    // ⚠ Asymmetry with /Downloads by design: that endpoint takes JSON so Category
    // is a BODY field; this one takes RAW .torrent bytes as the body, so there is
    // nowhere to put it and the contract uses a query param instead.

    @Test
    fun `torrent path with no options is unchanged from before this feature`() {
        // The default must be byte-identical to the previously-verified request:
        // nothing regresses for a user who ignores the selector.
        assertEquals(
            "/Downloads/Torrent",
            torrentSubmitPath(libraryId = null, category = SubmitCategory.AUTO),
        )
    }

    @Test
    fun `Auto omits the category param entirely rather than sending category=Auto`() {
        // Both forms are accepted server-side ("Auto" is a legal value AND omission
        // means Auto); omission is chosen so the no-declaration request stays exactly
        // what it was.
        val path = torrentSubmitPath(libraryId = null, category = SubmitCategory.AUTO)
        assertFalse(path.contains("category"))
    }

    @Test
    fun `a declaration becomes the lowercase category query param`() {
        // Param NAME is lowercase `category` here, unlike the PascalCase JSON field
        // on /Downloads. The VALUE keeps the PascalCase token.
        assertEquals(
            "/Downloads/Torrent?category=Series",
            torrentSubmitPath(libraryId = null, category = SubmitCategory.SERIES),
        )
        assertEquals(
            "/Downloads/Torrent?category=Movie",
            torrentSubmitPath(libraryId = null, category = SubmitCategory.MOVIE),
        )
    }

    @Test
    fun `libraryId alone still works as before`() {
        assertEquals(
            "/Downloads/Torrent?libraryId=abc123",
            torrentSubmitPath(libraryId = "abc123", category = SubmitCategory.AUTO),
        )
    }

    @Test
    fun `both params are sent together, ampersand-joined`() {
        assertEquals(
            "/Downloads/Torrent?libraryId=abc123&category=Series",
            torrentSubmitPath(libraryId = "abc123", category = SubmitCategory.SERIES),
        )
    }

    @Test
    fun `a blank libraryId is treated as absent, not sent empty`() {
        assertEquals(
            "/Downloads/Torrent?category=Series",
            torrentSubmitPath(libraryId = "   ", category = SubmitCategory.SERIES),
        )
    }

    @Test
    fun `library ids needing escaping are percent-encoded`() {
        val path = torrentSubmitPath(libraryId = "a b&c", category = SubmitCategory.AUTO)
        // Space as %20 (not `+`), and the embedded `&` escaped so it can't forge a
        // second query param.
        assertEquals("/Downloads/Torrent?libraryId=a%20b%26c", path)
    }
}
