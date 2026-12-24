package se.lohnn.jellyfetch.api

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.ConscryptMode

/**
 * Pins the tolerant parse of the measured file-fact fields on a Job (`MediaSizeBytes`,
 * `MediaDurationSeconds`, added 2026-12-24). Both are additive/optional: an old server
 * omits them (or a real server emits null), and that MUST parse as null — "unknown",
 * rendered as no line — never as 0. A genuine zero size is a real value and must survive
 * the parse as 0.
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
@ConscryptMode(ConscryptMode.Mode.OFF) // no linux-aarch64 Conscrypt build
class JobMediaFactsParseTest {

    private fun jobJson(extra: Map<String, Any?> = emptyMap()): JSONObject {
        val o = JSONObject()
            .put("Id", "job-1")
            .put("Title", "Rederiet S01E02")
            .put("State", "Completed")
        for ((k, v) in extra) {
            o.put(k, v)
        }
        return o
    }

    @Test
    fun absent_media_fact_fields_parse_as_null_not_zero() {
        // An older server that predates the fields sends neither key.
        val job = parseJob(jobJson())

        assertNull(job.mediaSizeBytes)
        assertNull(job.mediaDurationSeconds)
    }

    @Test
    fun explicit_null_media_fact_fields_parse_as_null() {
        val json = jobJson(mapOf("MediaSizeBytes" to JSONObject.NULL, "MediaDurationSeconds" to JSONObject.NULL))
        val job = parseJob(json)

        assertNull(job.mediaSizeBytes)
        assertNull(job.mediaDurationSeconds)
    }

    @Test
    fun populated_media_fact_fields_parse_through() {
        val json = jobJson(mapOf("MediaSizeBytes" to 987654321L, "MediaDurationSeconds" to 2712L))
        val job = parseJob(json)

        assertEquals(987654321L, job.mediaSizeBytes)
        assertEquals(2712L, job.mediaDurationSeconds)
    }

    @Test
    fun a_real_zero_size_survives_the_parse() {
        // 0 is a genuine value (an empty file), distinct from null (unknown).
        val job = parseJob(jobJson(mapOf("MediaSizeBytes" to 0L)))

        assertEquals(0L, job.mediaSizeBytes)
        assertNull(job.mediaDurationSeconds)
    }
}
