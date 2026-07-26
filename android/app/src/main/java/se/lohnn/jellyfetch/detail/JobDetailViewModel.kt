package se.lohnn.jellyfetch.detail

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewmodel.initializer
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import se.lohnn.jellyfetch.api.ConvertTarget
import se.lohnn.jellyfetch.api.Job
import se.lohnn.jellyfetch.api.JellyFetchApi
import se.lohnn.jellyfetch.api.JobState
import se.lohnn.jellyfetch.api.LibraryItem

/** Metadata-match resolution state for a completed, non-group job. */
sealed interface MetadataState {
    data object Hidden : MetadataState
    data object Loading : MetadataState
    data object None : MetadataState
    data class Loaded(val item: LibraryItem) : MetadataState
    data class Failed(val message: String) : MetadataState
}

/**
 * Progress of a user-driven resolution of an ambiguous classification. Only
 * [Idle] and [Failed] are interactive — while a re-file is in flight the choices
 * are disabled, because the server is moving real files and a second command
 * would race the first.
 */
sealed interface AmbiguityResolution {
    data object Idle : AmbiguityResolution

    /** A `Reclassify`/`ConfirmCategory` call is in flight. */
    data object Working : AmbiguityResolution

    /**
     * The server accepted a re-file (202) and Jellyfin is rescanning. Reported
     * distinctly from [Working] because the FILES ARE ALREADY MOVED at this point —
     * the wait is only for the library index to catch up, and saying "done" before
     * the index lands would make the library look unchanged.
     */
    data object Rescanning : AmbiguityResolution

    /** Terminal success. [warning] is a non-fatal source-cleanup note, not a failure. */
    data class Done(val message: String, val warning: String? = null) : AmbiguityResolution

    data class Failed(val message: String) : AmbiguityResolution

    /** True while the server is acting — the choices must be disabled, not re-armed. */
    val isBusy: Boolean get() = this is Working || this is Rescanning
}

data class JobDetailState(
    val job: Job,
    /** A non-null banner shown when a detail refresh failed (stale content kept). */
    val loadError: String? = null,
    val metadata: MetadataState = MetadataState.Hidden,
    val ambiguityResolution: AmbiguityResolution = AmbiguityResolution.Idle,
)

/**
 * State-holder for the job-detail screen (PASS 2). Renders immediately from the
 * intent-supplied [Job], then refreshes via [JellyFetchApi.getJobDetail] to pick
 * up [Job.children] and any state change — mirroring the classic Activity's
 * two-phase render. Metadata match is resolved lazily (once) for a completed,
 * non-group job.
 *
 * android.view-free (I-127): the API is injected; the metadata one-shot guard is
 * a plain flag. Cancel/Retry/Remove feedback (W-056) is surfaced via [events].
 */
open class JobDetailViewModel(
    initialJob: Job,
    private val apiProvider: () -> JellyFetchApi,
) : ViewModel() {

    private val api get() = apiProvider()
    private val jobId = initialJob.id

    private val _state = MutableStateFlow(JobDetailState(job = initialJob))
    val state: StateFlow<JobDetailState> = _state.asStateFlow()

    private val _events = MutableSharedFlow<String>(
        replay = 0, extraBufferCapacity = 8, onBufferOverflow = BufferOverflow.DROP_OLDEST,
    )
    val events: SharedFlow<String> = _events.asSharedFlow()

    /** Guards the metadata fetch against the twice-called render (I-… classic guard). */
    private var metadataRequested = false

    fun refresh() {
        api.getJobDetail(jobId) { result ->
            result.onSuccess { job ->
                _state.update { it.copy(job = job, loadError = null) }
                maybeLoadMetadata(job)
            }.onFailure { error ->
                // Keep whatever's shown; surface the failure as a banner.
                _state.update { it.copy(loadError = error.message ?: error.toString()) }
            }
        }
    }

    private fun maybeLoadMetadata(job: Job) {
        val eligible = job.state == JobState.COMPLETED && !job.isGroup
        if (!eligible) {
            _state.update { it.copy(metadata = MetadataState.Hidden) }
            return
        }
        // Already have it, or a request is in flight — don't refetch.
        if (_state.value.metadata is MetadataState.Loaded) return
        if (metadataRequested) return
        loadMetadata()
    }

    fun loadMetadata() {
        metadataRequested = true
        _state.update { it.copy(metadata = MetadataState.Loading) }
        api.getJobLibraryItem(jobId) { result ->
            result.onSuccess { item ->
                _state.update {
                    it.copy(metadata = if (item == null) MetadataState.None else MetadataState.Loaded(item))
                }
            }.onFailure { error ->
                _state.update { it.copy(metadata = MetadataState.Failed(error.message ?: error.toString())) }
            }
        }
    }

    /**
     * Rebind after a correction/convert (mirrors JobDetailActivity.onApplied): a
     * non-null [refreshed] is the freshly-resolved item (by path) — bind it
     * directly (correct new type, deterministic, W-065). Null → re-resolve from
     * the server so we never show stale data.
     */
    fun onCorrectionApplied(refreshed: LibraryItem?) {
        metadataRequested = false
        if (refreshed != null) {
            metadataRequested = true
            _state.update { it.copy(metadata = MetadataState.Loaded(refreshed)) }
        } else {
            loadMetadata()
        }
    }

    // --- Ambiguous-classification resolution ---------------------------------
    //
    // ONE server call resolves the whole job, however many library items it
    // produced. The client never enumerates them and never loops: a partial
    // client-side loop ("2 of 3 moved, then a 400") would leave the library in a
    // state neither side designed, and couldn't guarantee coherent E01/E02/E03
    // numbering across the set.

    /**
     * Correct the server's guess (`Reclassify`). Fires one call, then — because the
     * 202 means "files moved, rescan pending" — polls [JellyFetchApi.getItemByPath]
     * with the returned rebind path until the scoped rescan lands, exactly as the
     * post-convert flow already does. Only then does it report success and refresh
     * the job (which is when the badge disappears).
     *
     * Polling is bounded: if the rescan hasn't surfaced within [REBIND_ATTEMPTS]
     * tries we stop and say so honestly rather than spinning forever — the re-file
     * itself already succeeded, so this is a "slow to appear", not a failure.
     */
    fun resolveAmbiguity(target: ConvertTarget, seriesName: String? = null) {
        if (_state.value.ambiguityResolution.isBusy) return
        _state.update { it.copy(ambiguityResolution = AmbiguityResolution.Working) }
        api.reclassifyJob(jobId, target, seriesName) { result ->
            result.onSuccess { convert ->
                _state.update { it.copy(ambiguityResolution = AmbiguityResolution.Rescanning) }
                val path = convert.rebindPath
                if (path == null) {
                    // Nothing stable to poll — the move still happened, so report
                    // success rather than inventing a failure, and let the refresh
                    // show the truth.
                    finishResolution(convert.warning, rescanConfirmed = false)
                } else {
                    pollForRebind(path, attempt = 1, warning = convert.warning)
                }
            }.onFailure { error ->
                // W-056: surface the server's own message — it distinguishes a 403
                // permission problem (which names the directory and the fix) from a
                // 409 superseded (re-read the job) from a 400 no-op.
                _state.update {
                    it.copy(ambiguityResolution = AmbiguityResolution.Failed(error.message ?: error.toString()))
                }
            }
        }
    }

    private fun pollForRebind(path: String, attempt: Int, warning: String?) {
        api.getItemByPath(path) { result ->
            val item = result.getOrNull()
            when {
                item != null -> finishResolution(warning, rescanConfirmed = true)
                attempt >= REBIND_ATTEMPTS -> finishResolution(warning, rescanConfirmed = false)
                else -> {
                    // A null is a NOT-YET (the rescan is async), not an error — same
                    // semantics as the existing post-convert rebind.
                    scheduleRetry { pollForRebind(path, attempt + 1, warning) }
                }
            }
        }
    }

    private fun finishResolution(warning: String?, rescanConfirmed: Boolean) {
        _state.update {
            it.copy(
                ambiguityResolution = AmbiguityResolution.Done(
                    message = if (rescanConfirmed) RESOLVED_MESSAGE else RESOLVED_SLOW_MESSAGE,
                    warning = warning,
                ),
            )
        }
        // Pull the updated job: CategoryAmbiguity is now cleared server-side, which
        // is what actually retires the badge. Never clear it locally on optimism.
        refresh()
    }

    /**
     * Accept the guess (`ConfirmCategory`). Touches no files, so there is nothing to
     * poll — the 200 carries the updated job and we bind it directly.
     */
    fun confirmCategoryGuess() {
        if (_state.value.ambiguityResolution.isBusy) return
        _state.update { it.copy(ambiguityResolution = AmbiguityResolution.Working) }
        api.confirmJobCategory(jobId) { result ->
            result.onSuccess { job ->
                _state.update {
                    it.copy(job = job, ambiguityResolution = AmbiguityResolution.Done(CONFIRMED_MESSAGE))
                }
            }.onFailure { error ->
                _state.update {
                    it.copy(ambiguityResolution = AmbiguityResolution.Failed(error.message ?: error.toString()))
                }
            }
        }
    }

    /** Dismiss a terminal resolution message so the section can go quiet. */
    fun clearResolutionMessage() {
        _state.update { it.copy(ambiguityResolution = AmbiguityResolution.Idle) }
    }

    /**
     * Retry hook, overridable in tests: the production build waits between rebind
     * polls, but a unit test must not sleep. Open so a test subclass can run the
     * continuation inline and keep the whole flow synchronous.
     */
    internal open fun scheduleRetry(block: () -> Unit) {
        android.os.Handler(android.os.Looper.getMainLooper())
            .postDelayed({ block() }, REBIND_POLL_DELAY_MS)
    }

    companion object {
        /** Bounded rebind polling — ~10 s total, then report honestly rather than spin. */
        internal const val REBIND_ATTEMPTS = 10
        internal const val REBIND_POLL_DELAY_MS = 1_000L

        internal const val RESOLVED_MESSAGE = "Re-filed. Jellyfin has picked up the new location."
        internal const val RESOLVED_SLOW_MESSAGE =
            "Re-filed. Jellyfin is still rescanning — the item will appear in the library shortly."
        internal const val CONFIRMED_MESSAGE = "Thanks — kept as is."

        fun factory(initialJob: Job) =
            androidx.lifecycle.viewmodel.viewModelFactory {
                initializer {
                    JobDetailViewModel(
                        initialJob = initialJob,
                        apiProvider = { se.lohnn.jellyfetch.api.ApiClient.current },
                    )
                }
            }
    }
}
