package se.lohnn.jellyfetch.api

import java.util.Locale

/**
 * The thin client seam (I-069 / SNG-024). The whole app is built against this
 * interface. [FakeJellyFetchApi] backs it when no server is configured;
 * [HttpJellyFetchApi] backs it against the real jellyfin-plugin REST API
 * once a server URL is set (see [ApiClient]).
 *
 * All methods are asynchronous: they run off the calling thread and invoke
 * [callback] on the main thread (I-082 — plain Executor + main-thread post,
 * no coroutine/retrofit dependency required for an app this small).
 */
interface JellyFetchApi {

    /** Cheap reachability + auth check against the configured server. */
    fun testConnection(callback: (Result<Unit>) -> Unit)

    /**
     * List the server's placement-target libraries (jellyfin-plugin v2 contract,
     * `GET /Jellyfetch/Libraries` — LIVE). Fetched LAZILY (only when the share
     * popup's library dropdown is opened), never eagerly. Ordering is Jellyfin's
     * own; the app renders an always-present "Auto" row on top of this list. On
     * failure the caller falls back to Auto-only and never blocks sending (W-056:
     * surface the failure, don't swallow it).
     */
    fun listLibraries(callback: (Result<List<LibraryInfo>>) -> Unit)

    /**
     * Submit a URL or magnet URI. Returns the new job id. [libraryId] is the
     * explicit placement target (a [LibraryInfo.id] from [listLibraries]); pass
     * null for "Auto" (server classifies as today — no LibraryId sent).
     * [category] is the user's kind DECLARATION (docs/api.md `Category`);
     * [SubmitCategory.AUTO] is the default and means "no declaration".
     */
    fun submitUrl(
        url: String,
        libraryId: String? = null,
        category: SubmitCategory = SubmitCategory.AUTO,
        callback: (Result<String>) -> Unit,
    )

    /**
     * Submit raw .torrent bytes read from a content URI. Returns the new job id.
     * [libraryId] is the explicit placement target (sent as the `?libraryId=`
     * query param per the v2 contract); null = Auto (omit it). [category] is the
     * kind declaration, sent as the `?category=` query param on THIS endpoint
     * (the /Downloads endpoint carries it in the JSON body instead — see
     * [SubmitCategory]).
     */
    fun submitTorrent(
        fileName: String,
        bytes: ByteArray,
        libraryId: String? = null,
        category: SubmitCategory = SubmitCategory.AUTO,
        callback: (Result<String>) -> Unit,
    )

    /** Poll the current job list. */
    fun listJobs(callback: (Result<List<Job>>) -> Unit)

    /**
     * Fetch a single job's full detail (GET /Downloads/{id}). Unlike [listJobs],
     * this populates [Job.children] for group parents (IsGroup=true) — the
     * flat list endpoint never does (server saves the payload for dashboards
     * that don't need per-episode rows).
     */
    fun getJobDetail(id: String, callback: (Result<Job>) -> Unit)

    fun cancelJob(id: String, callback: (Result<Unit>) -> Unit)
    fun retryJob(id: String, callback: (Result<Unit>) -> Unit)
    fun removeJob(id: String, callback: (Result<Unit>) -> Unit)

    // --- Metadata correction (jellyfin-plugin contract SETTLED 2026-07-14,
    // docs/api.md, base /Jellyfetch/Metadata). These four methods are the seam
    // the whole correction UI is built against; [FakeJellyFetchApi] backs them
    // for demo/offline, [HttpJellyFetchApi] binds the real endpoints. Apply is
    // SYNCHRONOUS server-side (the 200 carries the refreshed item), so callers
    // may re-fetch to display the new match but do not need to poll.

    /**
     * Resolve a completed JellyFetch job to the Jellyfin library item it maps to
     * (the current metadata match Jellyfin assigned). Returns null when the job
     * maps to nothing yet (unmatched, or files removed from the library). Only
     * meaningful for COMPLETED jobs — callers gate on that.
     */
    fun getJobLibraryItem(jobId: String, callback: (Result<LibraryItem?>) -> Unit)

    /**
     * Resolve the CURRENT library item at an absolute file path (jellyfin-plugin
     * contract 2026-07-14, docs/api.md — `GET /Metadata/Items/ByPath`). This is the
     * deterministic post-convert rebind: [JellyFetchApi.convertType] returns the
     * paths it moved the files to ([ConvertTypeResult.movedPaths]); polling this
     * with one of those paths returns the freshly-rescanned item (promoted to its
     * correctable Movie/Series parent) — robust where a title search drifts after
     * Jellyfin re-fetches metadata.
     *
     * Returns null when nothing is indexed at [path] yet (the rescan hasn't
     * finished — poll again) — a not-yet, NOT an error. A genuine transport/auth
     * failure surfaces as [Result.failure].
     */
    fun getItemByPath(path: String, callback: (Result<LibraryItem?>) -> Unit)

    /**
     * List ALL library movies/series (not just app-originated downloads),
     * paged + searchable, for the "All library items" screen. [type] filters to
     * Movie or Series (null = both). [startIndex]/[limit] page; the result
     * carries a total count for paging.
     */
    fun listLibraryItems(
        query: String?,
        type: LibraryItemType?,
        startIndex: Int,
        limit: Int,
        callback: (Result<LibraryItemPage>) -> Unit,
    )

    /**
     * Free-text remote metadata search for correction candidates. [itemId] is the
     * library item being corrected (Jellyfin's RemoteSearch is keyed by the target
     * item + its kind), [searchType] its Movie/Series kind, [name]/[year] the query.
     * Returns external candidates (poster/title/year/overview/provider ids).
     */
    fun searchRemoteMetadata(
        itemId: String,
        searchType: LibraryItemType,
        name: String,
        year: Int?,
        callback: (Result<List<RemoteSearchCandidate>>) -> Unit,
    )

    /**
     * Apply a correction the user picked from [searchRemoteMetadata]'s native
     * candidate list. The whole opaque candidate is echoed back so the server can
     * re-hydrate the RemoteSearchResult it produced. See [applyCorrectionByProvider]
     * for the explicit-ProviderId (TMDb-paste-back) path.
     *
     * Apply is SYNCHRONOUS server-side (W-064 handled honestly by the plugin — it
     * awaits the full metadata+image refresh): success means "refreshed". Callers
     * re-fetch [getJobLibraryItem]/[listLibraryItems] to *display* the new match,
     * not because completion is in doubt.
     */
    fun applyCorrectionByResult(
        itemId: String,
        candidate: RemoteSearchCandidate,
        callback: (Result<Unit>) -> Unit,
    )

    /**
     * Apply a correction by an explicit provider id the user pasted (the TMDb
     * browser-fallback path): e.g. provider "Tmdb", id "603". Same synchronous
     * refresh semantics as [applyCorrectionByResult].
     */
    fun applyCorrectionByProvider(
        itemId: String,
        searchType: LibraryItemType,
        provider: String,
        providerId: String,
        callback: (Result<Unit>) -> Unit,
    )

    /**
     * Convert an item's TYPE to Movie, Series, or Other (jellyfin-plugin contract
     * 2026-07-14, docs/api.md). This is a genuinely different operation from the
     * provider-id correction above: Jellyfin has NO in-place type change, so the
     * server re-ingests (moves files to the target library root, deletes the old
     * mis-typed item, triggers a rescan). [ConvertTarget.OTHER] relocates the item
     * into the fallback library root (for e.g. a home video that shouldn't count
     * as a movie).
     *
     * ASYNC (W-064, and unlike [applyCorrectionByResult]): the endpoint returns
     * 202 with a [ConvertTypeResult] describing a *pending rescan* — the newly
     * re-typed item has a DIFFERENT id (and possibly a drifted name) that does NOT
     * exist yet. Callers must NOT reuse [itemId] afterwards (it's deleted, and
     * acting on it hits the 409 stale guard); instead poll [getItemByPath] with
     * [ConvertTypeResult.rebindPath] (the moved-to ItemDirectory/file path — stable
     * where a title search drifts) until it resolves the freshly-rescanned item.
     *
     * Gate this on a resolved Movie/Series item (the server rejects Episodes,
     * same-type no-ops, and — for OTHER — a non-distinct fallback root, all with
     * 400 {Error}) and surface success/failure (W-056). A 409 {Error} means this id
     * was already converted/moved (stale) — surface it and re-resolve by path.
     */
    fun convertType(
        itemId: String,
        target: ConvertTarget,
        callback: (Result<ConvertTypeResult>) -> Unit,
    )

    // --- Ambiguous-classification resolution (jellyfin-plugin contract 2026-07-25).
    // Both are JOB-keyed, not item-keyed, and that is the whole point: ambiguity is
    // discovered at DOWNLOAD time, and one ambiguous download can produce N library
    // items (a 3-episode season pack). Resolving it as N client-side [convertType]
    // calls could half-succeed — "2 of 3 moved, then a 400" — leaving the library in
    // a state neither side designed, and could not guarantee coherent E01/E02/E03
    // numbering across the set. So the server takes the whole job as one validated
    // plan and the client never learns N.

    /**
     * Re-file EVERY file a job produced under a corrected category, in ONE
     * server-side validated plan (`POST /Downloads/{id}/Reclassify`). Use this for
     * anything reached from a JOB row; [convertType] remains the right call for a
     * single item reached by browsing the library.
     *
     * [seriesName]/[season]/[episode] are optional and only meaningful for
     * [ConvertTarget.SERIES] — they name the target series so N episodes gather into
     * ONE folder rather than N one-episode series (the same trap [convertType]'s
     * `SeriesName` addition fixed). Omit them and the server derives numbering from
     * the file-name ordinals, then the next free slot on disk.
     *
     * [libraryId] optionally corrects the destination LIBRARY in the same move.
     * "Wrong library" is the sibling mistake of "wrong kind", and fixing both at once
     * beats re-file-then-change-library: that would mean two rescans and two chances
     * to fail. Null keeps the category-driven root.
     *
     * Note [category] is a [ConvertTarget], which structurally cannot express "Auto" —
     * and that is correct, not an oversight. The server rejects `{"Category":"Auto"}`
     * here with a 400, because Auto means "no declaration" and re-filing IS a
     * declaration. Using the three-valued type makes that unrepresentable rather than
     * merely rejected.
     *
     * ASYNC, exactly like [convertType]: the 202 carries the SAME
     * [ConvertTypeResult], so the caller reuses the existing poll-rebind flow
     * verbatim — poll [getItemByPath] with [ConvertTypeResult.rebindPath] until the
     * scoped rescan lands. The whole plan is validated before a single byte moves,
     * so a failure means nothing was touched.
     *
     * Failure modes worth distinguishing to the user: `400` invalid/no-op/nothing to
     * re-file, `403` a permission problem (the message names the directory and the
     * chown/chmod fix), `404` unknown job, `409` superseded — the files already moved,
     * so re-read the job rather than retrying.
     *
     * On success the job's `CategoryAmbiguity` is cleared (the badge disappears) and
     * its `Category`/`DeclaredCategory`/`FinalPaths` are updated — so a later Retry
     * re-downloads with the corrected declaration.
     */
    fun reclassifyJob(
        jobId: String,
        category: ConvertTarget,
        seriesName: String? = null,
        season: Int? = null,
        episode: Int? = null,
        libraryId: String? = null,
        callback: (Result<ConvertTypeResult>) -> Unit,
    )

    /**
     * Accept the server's guess (`POST /Downloads/{id}/ConfirmCategory`) — the
     * "that's right, stop nagging" dismiss. Touches NO files: it clears
     * `CategoryAmbiguity` and promotes the effective category to a declaration.
     *
     * This is not a nicety. Without it a *correctly*-guessed item badges forever, and
     * a permanent marker is exactly the ambient noise that trains users to ignore the
     * marker that matters. Returns the updated [Job] (200), or `404` for an unknown job.
     *
     * IDEMPOTENT (verified live): confirming an already-confirmed or never-ambiguous
     * job is a successful 200 no-op, not a conflict. So a double-tap, or a retry after
     * a dropped response, is safe and needs no client-side guard.
     */
    fun confirmJobCategory(jobId: String, callback: (Result<Job>) -> Unit)
}

/** Movie vs Series — the two library kinds the correction feature covers. */
enum class LibraryItemType {
    MOVIE, SERIES;

    /** Jellyfin's `BaseItemKind` / `RemoteSearch` type token (PascalCase). */
    val wireName: String get() = when (this) {
        MOVIE -> "Movie"
        SERIES -> "Series"
    }

    /** The other type — the convert target for a Movie⇄Series flip. */
    fun other(): LibraryItemType = when (this) {
        MOVIE -> SERIES
        SERIES -> MOVIE
    }

    companion object {
        /** Tolerant parse (I-134): unknown/absent → null rather than throwing. */
        fun parse(raw: String?): LibraryItemType? = when (raw?.trim()?.lowercase(Locale.ROOT)) {
            "movie" -> MOVIE
            "series" -> SERIES
            else -> null
        }
    }
}

/**
 * The server's admission that it GUESSED a job's category and isn't confident
 * (`CategoryAmbiguity` on JobDto, jellyfin-plugin contract 2026-07-25).
 *
 * Semantics that shape the whole UI, straight from the contract:
 *
 *  • **Present only when the server guessed AND was unsure.** A confidently
 *    auto-detected job (a clean `S01E03` scene release) carries nothing. This is
 *    deliberately NOT derivable from `declaredCategory == null && category != null`
 *    — that is true of *every* auto classification, and a badge that is always on
 *    is a badge nobody reads.
 *  • **Never present on a declared job.** Contract INVARIANT: if
 *    [Job.declaredCategory] is non-null this is always null. The app therefore never
 *    tells a user "you said Series but we're unsure".
 *  • **Completed jobs only.** Populated at the Processing→Completed transition,
 *    alongside `Category`/`FinalPaths`. There is no mid-download ambiguity state.
 *  • **Group parents only.** For a season-pack fan-out the parent carries this and
 *    the children do not — one badge per decision, resolving the whole set.
 *
 * The files are already placed and usable; this is an ambient marker, never a gate.
 */
data class CategoryAmbiguity(
    /**
     * A complete, self-contained, server-authored human sentence phrased as the
     * question the user must answer, e.g. *"3 similarly-named video files numbered
     * 001-003 — episodes of a series, or a numbered box set?"*.
     *
     * **Rendered VERBATIM.** Contract-guaranteed non-null/non-empty when this object
     * exists. It deliberately does not live in `strings.xml`: the classification
     * vocabulary belongs to the backend that produced it, and a copy here would
     * silently drift from the evidence it describes.
     */
    val summary: String,
    /**
     * Machine-readable ambiguity kind (e.g. `"OrdinalNumbering"`). A closed-ish
     * vocabulary — treat an UNKNOWN value as generic and fall back to [summary].
     * Usable for an icon; never for text the user reads.
     */
    val reason: String? = null,
    /**
     * The concrete evidence behind the guess, e.g. the ambiguous file names. Also
     * rendered verbatim, as secondary lines. Contract caps this at 8 entries and it
     * MAY be empty.
     */
    val evidence: List<String> = emptyList(),
    /**
     * What the server thinks it might have been instead, best-first — these drive
     * the one-tap correction buttons. MAY be empty; see [resolutionChoices] for the
     * fallback the contract prescribes.
     */
    val alternatives: List<ConvertTarget> = emptyList(),
    /**
     * Server confidence 0..1. **Diagnostic only — never rendered.** The presence of
     * this object is the low-confidence signal; showing a number would invite the
     * user to arbitrate a threshold that is not theirs to arbitrate.
     */
    val confidence: Double? = null,
) : java.io.Serializable {

    /**
     * The correction buttons to offer. Uses [alternatives] when the server supplied
     * them; when it didn't (contract says the array may be empty), falls back to
     * every kind *except* the one already chosen — because an empty list must still
     * leave the user a way to correct a wrong guess, and re-picking the current
     * category is a no-op the server rejects with a 400 anyway.
     */
    fun resolutionChoices(current: JobCategory?): List<ConvertTarget> {
        val currentTarget = current?.let { ConvertTarget.parse(it.name) }
        return alternatives.ifEmpty { ConvertTarget.entries }
            .filter { it != currentTarget }
            .distinct()
    }
}

/**
 * The destination of a [JellyFetchApi.convertType] — deliberately SEPARATE from
 * [LibraryItemType] (which only means Movie/Series and drives remote-search kind
 * selection). [OTHER] is not a real Jellyfin item kind: server-side it relocates
 * the item into the fallback library root, and the fallback library decides what
 * it becomes on rescan. Keeping it out of [LibraryItemType] avoids polluting the
 * search-type logic with a value the RemoteSearch API can't accept.
 *
 * Also the vocabulary of [JellyFetchApi.reclassifyJob] and of
 * [CategoryAmbiguity.alternatives] — the server uses the same three kinds for
 * "convert this item" and "re-file this whole job", so this type is shared rather
 * than duplicated.
 */
enum class ConvertTarget {
    MOVIE, SERIES, OTHER;

    /** The PascalCase `TargetType` wire token. */
    val wireName: String get() = when (this) {
        MOVIE -> "Movie"
        SERIES -> "Series"
        OTHER -> "Other"
    }

    /** The equivalent resolved-job category — the same three kinds under another name. */
    val asJobCategory: JobCategory get() = when (this) {
        MOVIE -> JobCategory.MOVIE
        SERIES -> JobCategory.SERIES
        OTHER -> JobCategory.OTHER
    }

    /**
     * The [LibraryItemType] to filter the post-convert poll by, or null for
     * [OTHER] — where the contract says to DROP the type filter and poll by title
     * alone (the re-typed item's kind depends on the fallback library).
     */
    val pollType: LibraryItemType? get() = when (this) {
        MOVIE -> LibraryItemType.MOVIE
        SERIES -> LibraryItemType.SERIES
        OTHER -> null
    }

    companion object {
        /** Tolerant parse (I-134): unknown/absent → null. */
        fun parse(raw: String?): ConvertTarget? = when (raw?.trim()?.lowercase(Locale.ROOT)) {
            "movie" -> MOVIE
            "series" -> SERIES
            "other" -> OTHER
            else -> null
        }

        /** The convert target corresponding to a current [LibraryItemType]. */
        fun of(type: LibraryItemType): ConvertTarget = when (type) {
            LibraryItemType.MOVIE -> MOVIE
            LibraryItemType.SERIES -> SERIES
        }
    }
}

/**
 * A Jellyfin library item as seen for metadata display/correction. This is the
 * item Jellyfin *currently* thinks the download is — the thing the user inspects
 * to spot a wrong match. All fields except [id] are optional/tolerant (I-134):
 * an item mid-refresh, or from an older server, may have gaps.
 *
 * [java.io.Serializable] so it can ride an Intent extra (all-items list →
 * correction screen) verbatim, same pattern as [Job].
 */
data class LibraryItem(
    val id: String,
    val name: String,
    val year: Int? = null,
    val type: LibraryItemType? = null,
    /** e.g. {"Tmdb": "603", "Imdb": "tt0133093"} — provider → id. */
    val providerIds: Map<String, String> = emptyMap(),
    /**
     * Fully-resolved poster URL when the server hands one back directly. When the
     * server instead gives an image *tag*, [HttpJellyFetchApi] composes the
     * Jellyfin `/Items/{id}/Images/Primary?tag=...` URL into this same field, so
     * the UI only ever deals with a ready-to-load URL (or null = no poster).
     */
    val posterUrl: String? = null,
) : java.io.Serializable

/** One page of [listLibraryItems], with the server's total for paging. */
data class LibraryItemPage(
    val items: List<LibraryItem>,
    val totalCount: Int,
    val startIndex: Int,
) : java.io.Serializable

/**
 * An external metadata match candidate from a remote search — what the user taps
 * in the native picker to correct a wrong match. [rawResult] preserves the
 * server's opaque candidate payload verbatim so [applyCorrectionByResult] can
 * echo it back without the client needing to understand every provider field.
 */
data class RemoteSearchCandidate(
    val name: String,
    val year: Int? = null,
    val overview: String? = null,
    val providerIds: Map<String, String> = emptyMap(),
    val imageUrl: String? = null,
    /**
     * The server's original candidate JSON (as a string), echoed back on apply.
     * Null for the fake impl / when the server doesn't require round-tripping.
     */
    val rawResult: String? = null,
) : java.io.Serializable {
    /** Best single provider id for a compact display, e.g. "Tmdb 603". */
    val primaryProviderLabel: String?
        get() = providerIds.entries.firstOrNull()?.let { "${it.key} ${it.value}" }
}

/**
 * The 202 "rescan-pending" response from [JellyFetchApi.convertType]. The
 * newly-re-typed item does NOT exist at this point (the rescan is async and
 * creates it with a fresh id) — [sourceItemId] is the OLD, now-deleted item, and
 * [title]/[targetType] are what the caller polls [JellyFetchApi.listLibraryItems]
 * with to find the new item once the scan finishes.
 *
 * [status] is additive vocabulary (currently always `"RescanPending"` on
 * success) — treat any unrecognized value as "still in progress" rather than
 * failing (I-134 tolerant-of-absence).
 */
data class ConvertTypeResult(
    /** The converted (now-deleted) item's id, "N" format. Do NOT reuse it. */
    val sourceItemId: String,
    val targetType: ConvertTarget,
    /** Server status string; `"RescanPending"` on success. Unknown ⇒ in-progress. */
    val status: String,
    val newLibraryRoot: String? = null,
    val movedPaths: List<String> = emptyList(),
    /**
     * The absolute destination FOLDER the item was moved into (e.g.
     * `{root}/{Title (Year)}`). The MOST stable rebind key (jellyfin-plugin,
     * 2026-07-14): the new item's own Path is at/under it. Poll
     * [JellyFetchApi.getItemByPath] with this first, falling back to
     * [movedPaths]`[0]`.
     */
    val itemDirectory: String? = null,
    /** Best-known title — a FALLBACK seed only (rescan may rename; don't match on it). */
    val title: String? = null,
    /** Human next-step text from the server (now points at ByPath). */
    val message: String? = null,
    /**
     * A NON-FATAL problem the server hit while cleaning up the source side (e.g. it
     * moved the files but couldn't remove the now-empty source directory). The
     * operation SUCCEEDED — surface this as a warning, never as an error, or the UI
     * will report a completed re-file as a failure.
     */
    val warning: String? = null,
) : java.io.Serializable {
    /** The most reliable path to poll [JellyFetchApi.getItemByPath] with after a convert. */
    val rebindPath: String?
        get() = itemDirectory?.takeIf { it.isNotBlank() }
            ?: movedPaths.firstOrNull()?.takeIf { it.isNotBlank() }
}

/**
 * A placement-target library as returned by `GET /Jellyfetch/Libraries`
 * (jellyfin-plugin v2 contract, docs/api.md § "Library-driven placement").
 * Populates the share popup's library dropdown. PascalCase on the wire; all
 * fields tolerant-of-absence (I-134) so an old/partial server still parses.
 *
 * [id] is the token echoed back on submit as `LibraryId` — `null` when Jellyfin
 * assigned the folder no item id (display-only, not explicitly targetable).
 * [isPlaceable] is `true` iff [id] is non-null AND the library has ≥1 location;
 * non-placeable rows are shown disabled (the picker never sends their id). NOTE:
 * "Auto" is NOT a [LibraryInfo] — it is a synthetic always-present dropdown row
 * that means "send no LibraryId", so it is modelled outside this list.
 */
data class LibraryInfo(
    /** VirtualFolderInfo.ItemId (GUID string) — sent back as LibraryId. Null ⇒ not targetable. */
    val id: String?,
    val name: String,
    /** Lowercase Jellyfin collection type: "movies"/"tvshows"/…/null (undeclared). */
    val collectionType: String? = null,
    /** First of [locations] — informational only; NEVER sent back. */
    val primaryLocation: String? = null,
    /** All root folders the library spans; may be empty; placement uses the first. */
    val locations: List<String> = emptyList(),
    /** True iff [id] non-null AND ≥1 location — i.e. offerable as an explicit target. */
    val isPlaceable: Boolean = false,
) : java.io.Serializable

enum class JobState {
    QUEUED, RESOLVING, DOWNLOADING, PROCESSING, COMPLETED, FAILED, CANCELLED;

    val isTerminal: Boolean
        get() = this == COMPLETED || this == FAILED || this == CANCELLED

    val isCancellable: Boolean
        get() = !isTerminal

    val isRetryable: Boolean
        get() = this == FAILED || this == CANCELLED
}

/**
 * The user's kind DECLARATION at submit time — the *request* side of `Category`,
 * deliberately a SEPARATE type from the response-side [JobCategory].
 *
 * Why two enums for one wire field: docs/api.md is explicit that the **request**
 * `Category` accepts `"Auto"` while the **resolved** `Category` on a returned Job
 * never emits it (it is `null` until classified). Folding them into one enum would
 * force an `AUTO` member into the response type and reintroduce exactly the
 * "is this unclassified or is this literally Auto?" ambiguity that [JobCategory]'s
 * doc comment warns against. Requests declare; responses report.
 *
 * This is not a hint — jellyfin-plugin's contract (AGENTS.md § "the declared-category
 * seam") states an explicit value **outranks** every automatic classification: it
 * decides both the target library root and the series-vs-movie *layout*. That is the
 * whole point: an ordinal-only file name (`001 - Foo.mp4`) is irreducibly ambiguous
 * between "episode 1 of a series" and "item 1 of a numbered box set", and no amount
 * of filename evidence resolves it. The declaration selects the KIND; the backend's
 * parser supplies the NUMBER.
 *
 * [OTHER] is a REAL placement category (it falls to the movies-type library root), not a
 * synonym for [AUTO] — jellyfin-plugin asked for it to be user-selectable for people with
 * a Home Videos setup, and they own the vocabulary, so all four are offered.
 *
 * ⚠ The two submit endpoints carry this field by DIFFERENT mechanisms — JSON body
 * on `POST /Downloads`, `?category=` query param on `POST /Downloads/Torrent`. Do not
 * assume symmetry; see [HttpJellyFetchApi].
 */
enum class SubmitCategory {
    /** No declaration — the server classifies as it does today. The default. */
    AUTO,
    MOVIE,
    SERIES,
    OTHER;

    /** The PascalCase wire token. The server parses case-insensitively, but match the docs. */
    val wireName: String get() = when (this) {
        AUTO -> "Auto"
        MOVIE -> "Movie"
        SERIES -> "Series"
        OTHER -> "Other"
    }

    /** True for a real declaration — i.e. anything the server should let outrank its own guess. */
    val isDeclaration: Boolean get() = this != AUTO

    /**
     * The [JobCategory] the server will echo back as `DeclaredCategory` for this
     * submission — `null` for [AUTO], which the server records as "no declaration".
     * The bridge between the request enum and the response enum.
     */
    val declaredJobCategory: JobCategory? get() = when (this) {
        AUTO -> null
        MOVIE -> JobCategory.MOVIE
        SERIES -> JobCategory.SERIES
        OTHER -> JobCategory.OTHER
    }

    companion object {
        /**
         * The values offered in the share UI, in display order — AUTO first because it
         * is the default and the no-op. The full wire vocabulary, per jellyfin-plugin's
         * request to surface OTHER too.
         */
        val userSelectable: List<SubmitCategory> = listOf(AUTO, MOVIE, SERIES, OTHER)

        /** Tolerant parse (I-134): unknown/absent/blank → [AUTO], never a throw. */
        fun parse(raw: String?): SubmitCategory = when (raw?.trim()?.lowercase(Locale.ROOT)) {
            "movie" -> MOVIE
            "series" -> SERIES
            "other" -> OTHER
            else -> AUTO
        }
    }
}

/**
 * Movie-vs-series classification (jellyfin-plugin, confirmed 2026-07-05).
 * Resolved server-side at completion — most jobs are `null` (unclassified)
 * until then: queued/resolving/downloading jobs, torrents that don't
 * classify, and any job from before this field existed. There is
 * deliberately NO "Auto" entry here: that's an internal request-only hint
 * placeholder on the *submit* endpoint and the resolved Job's Category is
 * documented to never emit it — [parseJobCategory] treats it (and any other
 * unrecognized value) the same as null rather than crashing or guessing.
 */
enum class JobCategory { MOVIE, SERIES, OTHER }

/**
 * Case-insensitively parses the server's raw `Category` string into
 * [JobCategory], tolerating null/blank/unrecognized values by returning null
 * (no badge) rather than throwing — the same tolerant-of-absence style as
 * every other optional field on [Job] (SeriesName, EpisodeNumber, and
 * [JobState]'s own `runCatching { valueOf(...) }` parse). `internal` so it's
 * directly unit-testable without standing up an HTTP/JSON round-trip.
 */
internal fun parseJobCategory(raw: String?): JobCategory? =
    raw?.trim()?.takeIf { it.isNotEmpty() }
        ?.let { runCatching { JobCategory.valueOf(it.uppercase(Locale.ROOT)) }.getOrNull() }

/**
 * [java.io.Serializable] so a [Job] can ride an [android.content.Intent] extra
 * verbatim (MainActivity -> JobDetailActivity) — lets the detail screen render
 * immediately from what the list already fetched, before its own
 * [JellyFetchApi.getJobDetail] refresh (which additionally populates
 * [children]) comes back.
 */
data class Job(
    val id: String,
    val title: String,
    val state: JobState,
    /** 0..100, or null if the server hasn't reported a percentage yet. */
    val progressPercent: Int? = null,
    val speedBytesPerSec: Long? = null,
    val etaSeconds: Long? = null,
    val errorMessage: String? = null,
    val parentId: String? = null,
    /** True when this submission fanned out into child jobs (playlist/series). */
    val isGroup: Boolean = false,
    /** Number of child jobs (0 for non-groups). Populated on both list and detail rows. */
    val childCount: Int = 0,
    /** Short human status line, e.g. "3/8 items finished" or "fetching metadata". */
    val statusText: String? = null,
    val sourceUrl: String? = null,
    /** Absolute library file paths, set once state is Completed. */
    val finalPaths: List<String> = emptyList(),
    val createdAt: String? = null,
    val updatedAt: String? = null,
    val completedAt: String? = null,
    /** Backend kind: "webMedia" or "torrent". */
    val kind: String? = null,
    /**
     * Only populated by [JellyFetchApi.getJobDetail] on a group parent (I-… per
     * jellyfin-plugin contract). The flat list endpoint never sets this even
     * when [childCount] > 0 — fetch detail to drill in.
     */
    val children: List<Job>? = null,
    /**
     * Movie-vs-series classification (jellyfin-plugin, confirmed 2026-07-05).
     * Null until the backend resolves it at completion — render no badge for
     * null rather than guessing, though [episodeLabel]'s existing
     * SeriesName-based inference already gives a reasonable pre-completion
     * hint if a caller wants one. Each entry in [children] carries its own
     * independently-parsed `category`.
     *
     * NOTE this is the **EFFECTIVE** category (what the item was actually filed
     * as) — see [declaredCategory] for what the user asked for.
     */
    val category: JobCategory? = null,
    /**
     * The user's ORIGINAL declaration at submit time (`DeclaredCategory`,
     * jellyfin-plugin 2026-07-25), or null when the submission was Auto — which is
     * the common case. Additive/optional: an older server omits it entirely and it
     * parses as null.
     *
     * This is the wire-level answer to *"did the user say Series, or did we guess
     * Series?"* — the distinction that makes an honest "we guessed" badge possible
     * at all. See [wasDeclared] / [wasAutoDetected].
     */
    val declaredCategory: JobCategory? = null,
    /**
     * Present ONLY when the server guessed this job's [category] and wasn't
     * confident (jellyfin-plugin, 2026-07-25). Null is overwhelmingly the common
     * case — including for every confident auto-classification. See
     * [CategoryAmbiguity] for the full semantics, and [needsCategoryReview] for the
     * render gate.
     */
    val categoryAmbiguity: CategoryAmbiguity? = null,
    // Per-episode metadata (jellyfin-plugin, confirmed 2026-07-04): nullable,
    // populated at COMPLETION only (svtplay-dl --nfo probe). Queued/downloading
    // children render their pre-download human label from [title] instead
    // (media-downloader sets child Title = "Avsnitt N" at expansion time).
    val seriesName: String? = null,
    /** SVT QUIRK: this is the YEAR (e.g. 2024), not a 1-based season — render verbatim. */
    val seasonNumber: Int? = null,
    val episodeNumber: Int? = null,
    val episodeTitle: String? = null,
    /**
     * ACTUAL on-disk size in bytes of the primary downloaded media file, measured by the
     * server at completion (a real file stat, not a Jellyfin guess). Additive/optional:
     * absent on an older server, and null while in-progress or when the file is missing —
     * which is NOT zero. Render nothing for null; only show a size when this is present.
     */
    val mediaSizeBytes: Long? = null,
    /**
     * ACTUAL total play time in seconds of the same primary file, measured by the server
     * at completion via ffprobe. Null when unknown (in-progress, missing file, no ffprobe,
     * probe failure) — never a fake zero. Additive/optional like [mediaSizeBytes].
     */
    val mediaDurationSeconds: Long? = null,
) : java.io.Serializable {
    /**
     * Best-effort per-episode label. Suggested format from jellyfin-plugin:
     * "SeriesName · S{season}E{episode} · EpisodeTitle", degrading gracefully
     * to whatever's known — down to [title] when none of the structured
     * fields have landed yet (pre-completion, or a non-SVT source).
     */
    /**
     * True when the user explicitly declared this job's kind at submit time and the
     * server filed it that way (`DeclaredCategory == Category`, both non-null). The
     * placement is the user's own decision — never label it a guess.
     */
    val wasDeclared: Boolean
        get() = declaredCategory != null && declaredCategory == category

    /**
     * True when the server classified this job on its own — a real category with no
     * user declaration behind it. This is the only state in which calling the
     * placement a *guess* is honest. Null category (unclassified/in-flight) is
     * neither declared nor auto-detected.
     */
    val wasAutoDetected: Boolean
        get() = declaredCategory == null && category != null

    /**
     * The single render gate for the "we guessed — tap to correct" affordance. The
     * server's presence-of-object IS the boolean (it deliberately ships no separate
     * flag), so this exists purely to name the intent at call sites rather than to
     * add a second source of truth.
     */
    val needsCategoryReview: Boolean
        get() = categoryAmbiguity != null

    val episodeLabel: String
        get() {
            val parts = mutableListOf<String>()
            seriesName?.let { parts += it }
            if (seasonNumber != null && episodeNumber != null) {
                parts += "S${seasonNumber}E${episodeNumber.toString().padStart(2, '0')}"
            }
            episodeTitle?.let { parts += it }
            return if (parts.isNotEmpty()) parts.joinToString(" · ") else title
        }
}
