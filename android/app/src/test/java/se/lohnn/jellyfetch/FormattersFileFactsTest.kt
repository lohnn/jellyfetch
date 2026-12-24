package se.lohnn.jellyfetch

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * Pure JVM unit tests for the file-fact formatters on the Download details screen.
 * Both functions are null-tolerant on purpose: a null/negative input means "unknown"
 * (in-progress, missing file, failed probe) and must render NOTHING rather than a
 * fake "0 B" or "0 min".
 */
class FormattersFileFactsTest {

    // --- fileSize ----------------------------------------------------------

    @Test
    fun fileSize_null_isNull_notZero() {
        assertNull(Formatters.fileSize(null))
    }

    @Test
    fun fileSize_negative_isNull() {
        assertNull(Formatters.fileSize(-1))
    }

    @Test
    fun fileSize_zero_isAnHonestZeroBytes() {
        // A real empty file is 0 bytes — distinct from "unknown" (null).
        assertEquals("0 B", Formatters.fileSize(0))
    }

    @Test
    fun fileSize_bytes_belowOneKiB() {
        assertEquals("512 B", Formatters.fileSize(512))
        assertEquals("1023 B", Formatters.fileSize(1023))
    }

    @Test
    fun fileSize_kilobytes() {
        assertEquals("1.0 KB", Formatters.fileSize(1024))
        assertEquals("1.5 KB", Formatters.fileSize(1536))
    }

    @Test
    fun fileSize_megabytes() {
        assertEquals("1.0 MB", Formatters.fileSize(1024L * 1024))
        assertEquals("12.3 MB", Formatters.fileSize((12.3 * 1024 * 1024).toLong()))
    }

    @Test
    fun fileSize_gigabytes() {
        assertEquals("1.00 GB", Formatters.fileSize(1024L * 1024 * 1024))
        assertEquals("2.50 GB", Formatters.fileSize((2.5 * 1024 * 1024 * 1024).toLong()))
    }

    // --- duration ----------------------------------------------------------

    @Test
    fun duration_null_and_zero_areNull_notFakeZero() {
        assertNull(Formatters.duration(null))
        assertNull(Formatters.duration(0))
        assertNull(Formatters.duration(-30))
    }

    @Test
    fun duration_subMinute_rendersHonestly() {
        assertEquals("less than 1 min", Formatters.duration(45))
        assertEquals("1 min", Formatters.duration(60))
    }

    @Test
    fun duration_minutesForAProgram() {
        assertEquals("45 min", Formatters.duration(45 * 60))
        assertEquals("59 min", Formatters.duration(59 * 60 + 30))
    }

    @Test
    fun duration_pastAnHour() {
        assertEquals("1h 12m", Formatters.duration(72 * 60))
        assertEquals("2h", Formatters.duration(2 * 60 * 60))
    }
}
