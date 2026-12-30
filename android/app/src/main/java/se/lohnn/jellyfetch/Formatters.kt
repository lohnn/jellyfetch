package se.lohnn.jellyfetch

import android.content.Context
import java.text.ParseException
import java.text.SimpleDateFormat
import java.util.Locale
import se.lohnn.jellyfetch.api.JobCategory
import se.lohnn.jellyfetch.api.JobState

object Formatters {

    /** Shared human label for a [JobState] — used by the flat dashboard row and the detail/episode rows alike. */
    fun stateLabel(context: Context, state: JobState): String = when (state) {
        JobState.QUEUED -> context.getString(R.string.state_queued)
        JobState.RESOLVING -> context.getString(R.string.state_resolving)
        JobState.DOWNLOADING -> context.getString(R.string.state_downloading)
        JobState.PROCESSING -> context.getString(R.string.state_processing)
        JobState.COMPLETED -> context.getString(R.string.state_completed)
        JobState.FAILED -> context.getString(R.string.state_failed)
        JobState.CANCELLED -> context.getString(R.string.state_cancelled)
    }

    /**
     * Movie-vs-series badge text, or null to render no badge at all — the
     * caller is expected to hide the badge view entirely on null (see
     * JobsAdapter/JobDetailActivity), not show an empty label. Null
     * [category] (unclassified — most non-completed jobs, per jellyfin-plugin)
     * is the common case and deliberately renders nothing rather than a
     * placeholder; a compiler-exhaustive `when` (no `else`) means a future
     * added [JobCategory] value forces this function to be updated rather
     * than silently falling through.
     */
    fun categoryLabel(context: Context, category: JobCategory?): String? = when (category) {
        JobCategory.MOVIE -> context.getString(R.string.category_movie)
        JobCategory.SERIES -> context.getString(R.string.category_series)
        JobCategory.OTHER -> context.getString(R.string.category_other)
        null -> null
    }

    /**
     * Formats a server ISO 8601 timestamp (e.g. "2026-07-02T16:31:12+00:00")
     * into a short local-time display string. Falls back to the raw value on
     * any parse failure — a display glitch, never a crash, and still shows
     * *something* useful (min SDK 24 predates java.time without desugaring,
     * hence SimpleDateFormat here rather than Instant/DateTimeFormatter).
     */
    fun timestamp(iso: String?): String? {
        if (iso.isNullOrBlank()) return null
        val patterns = listOf(
            "yyyy-MM-dd'T'HH:mm:ssXXX",
            "yyyy-MM-dd'T'HH:mm:ss.SSSXXX",
        )
        for (pattern in patterns) {
            try {
                val parser = SimpleDateFormat(pattern, Locale.US)
                val date = parser.parse(iso) ?: continue
                val out = SimpleDateFormat("MMM d, HH:mm", Locale.getDefault())
                return out.format(date)
            } catch (_: ParseException) {
                // try next pattern
            }
        }
        return iso
    }

    fun speed(bytesPerSec: Long?): String? {
        if (bytesPerSec == null) return null
        val kb = bytesPerSec / 1024.0
        return when {
            kb < 1 -> "$bytesPerSec B/s"
            kb < 1024 -> "%.0f KB/s".format(kb)
            else -> "%.1f MB/s".format(kb / 1024.0)
        }
    }

    fun eta(seconds: Long?): String? {
        if (seconds == null) return null
        if (seconds < 60) return "${seconds}s"
        val minutes = seconds / 60
        val remSeconds = seconds % 60
        if (minutes < 60) return "${minutes}m ${remSeconds}s"
        val hours = minutes / 60
        val remMinutes = minutes % 60
        return "${hours}h ${remMinutes}m"
    }

    /**
     * Human-readable file size from a byte count measured on disk. Binary units
     * (1024-based), matching [speed]'s KB/MB convention elsewhere on this screen.
     * Null/negative ⇒ null (render nothing — never a fake "0 B"); a genuine zero
     * byte file renders "0 B".
     */
    fun fileSize(bytes: Long?): String? {
        if (bytes == null || bytes < 0) return null
        if (bytes < 1024) return "$bytes B"
        val kb = bytes / 1024.0
        if (kb < 1024) return "%.1f KB".format(kb)
        val mb = kb / 1024.0
        if (mb < 1024) return "%.1f MB".format(mb)
        val gb = mb / 1024.0
        return "%.2f GB".format(gb)
    }

    /**
     * Human-readable total play time from a duration in seconds. Mirrors [eta]'s
     * shape but is sized for a whole program: "45 min" for the common case, and
     * "1h 12m" once it runs past an hour. Null/zero/negative ⇒ null (render
     * nothing, never a fake "0s"); a positive sub-minute duration renders
     * "less than 1 min" rather than a misleading "0 min".
     */
    fun duration(seconds: Long?): String? {
        if (seconds == null || seconds <= 0) return null
        val minutes = seconds / 60
        if (minutes < 60) {
            if (minutes == 0L) return "less than 1 min"
            return "$minutes min"
        }
        val hours = minutes / 60
        val remMinutes = minutes % 60
        return if (remMinutes == 0L) "${hours}h" else "${hours}h ${remMinutes}m"
    }
}
