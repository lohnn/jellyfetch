using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Configuration;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Jobs;
using Jellyfetch.Plugin.Media;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfetch.Plugin.Api;

/// <summary>
/// Bridges JellyFetch to Jellyfin's library + metadata internals for the metadata-correction feature:
/// resolves a completed job to its library item, lists library movies/series, proxies Jellyfin's
/// native remote (provider) search, and applies a chosen match by triggering a full metadata refresh.
/// All Jellyfin-facing types (ILibraryManager, IProviderManager) are the real 10.11 typed surface —
/// verified against the pinned NuGet assemblies and the v10.11.11 ItemLookupController source.
/// </summary>
public sealed class LibraryMetadataService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IFileSystem _fileSystem;
    private readonly ILibraryRootResolver _rootResolver;
    private readonly ILogger<LibraryMetadataService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryMetadataService"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="providerManager">Jellyfin provider (metadata) manager.</param>
    /// <param name="libraryMonitor">Jellyfin library monitor, used to trigger scoped rescans after a conversion.</param>
    /// <param name="fileSystem">Jellyfin file-system abstraction (needed by MetadataRefreshOptions).</param>
    /// <param name="rootResolver">Resolves placement roots from the user's Jellyfin libraries (by category or explicit id).</param>
    /// <param name="logger">Logger.</param>
    public LibraryMetadataService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        ILibraryMonitor libraryMonitor,
        IFileSystem fileSystem,
        ILibraryRootResolver rootResolver,
        ILogger<LibraryMetadataService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _libraryMonitor = libraryMonitor;
        _fileSystem = fileSystem;
        _rootResolver = rootResolver;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a completed job to its Jellyfin library item by matching its final paths, then its
    /// parent Movie/Series (files land as Episodes/Videos, but the user corrects the show/movie).
    /// </summary>
    /// <param name="job">The (ideally completed) job.</param>
    /// <returns>The library match; <see cref="JobLibraryMatchDto.Matched"/> false when nothing is found.</returns>
    public JobLibraryMatchDto ResolveJob(DownloadJob job)
    {
        var result = new JobLibraryMatchDto { JobId = job.Id, Matched = false };

        foreach (var path in job.FinalPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var item = _libraryManager.FindByPath(path, isFolder: false)
                ?? _libraryManager.FindByPath(path, isFolder: null);
            if (item is null)
            {
                continue;
            }

            // The physical file usually resolves to an Episode/Video; surface the correctable parent
            // (Series/Movie) when there is one, since that's what carries the provider ids the user fixes.
            var correctable = PromoteToCorrectable(item);
            result.Item = MapItem(correctable);
            result.Matched = true;
            return result;
        }

        return result;
    }

    /// <summary>
    /// Lists library Movies and/or Series, filtered and paged. Never loads the library unbounded.
    /// </summary>
    /// <param name="type">Optional single type filter: <see cref="BaseItemKind.Movie"/> or <see cref="BaseItemKind.Series"/>. Null = both.</param>
    /// <param name="searchTerm">Optional name search (case-insensitive contains).</param>
    /// <param name="startIndex">Page start offset (>= 0).</param>
    /// <param name="limit">Page size (clamped 1..200).</param>
    /// <returns>The page of items with a total count for paging.</returns>
    public LibraryItemsPageDto ListItems(BaseItemKind? type, string? searchTerm, int startIndex, int limit)
    {
        var kinds = type is { } t
            ? new[] { t }
            : new[] { BaseItemKind.Movie, BaseItemKind.Series };

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = kinds,
            Recursive = true,
            IsVirtualItem = false,
            StartIndex = Math.Max(0, startIndex),
            Limit = Math.Clamp(limit, 1, 200),
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
        };

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            query.SearchTerm = searchTerm.Trim();
        }

        var result = _libraryManager.GetItemsResult(query);
        return new LibraryItemsPageDto
        {
            Items = result.Items.Select(MapItem).ToList(),
            TotalRecordCount = result.TotalRecordCount,
            StartIndex = query.StartIndex ?? 0,
        };
    }

    /// <summary>
    /// Enumerates the server's Jellyfin libraries (virtual folders) for placement targeting. Reads
    /// <see cref="ILibraryManager.GetVirtualFolders()"/> directly — each <c>VirtualFolderInfo</c>
    /// carries the library's name, nullable collection type, item id, and one-or-more root locations.
    /// JellyFetch normalizes the collection type to a lowercase string and treats the FIRST location as
    /// the placement root (a library may span several folders; we place into the primary one).
    /// Returned in Jellyfin's own ordering, so "the first movies/tvshows library" is deterministic.
    /// </summary>
    /// <returns>The libraries, ordered as Jellyfin reports them.</returns>
    public LibraryListDto ListLibraries()
    {
        var folders = _libraryManager.GetVirtualFolders();
        var list = new List<LibraryInfoDto>(folders.Count);

        foreach (var folder in folders)
        {
            var locations = folder.Locations is { Length: > 0 }
                ? (IReadOnlyList<string>)folder.Locations.ToList()
                : Array.Empty<string>();
            var primary = locations.Count > 0 ? locations[0] : null;
            var id = string.IsNullOrWhiteSpace(folder.ItemId) ? null : folder.ItemId;

            list.Add(new LibraryInfoDto
            {
                Id = id,
                Name = folder.Name ?? string.Empty,
                CollectionType = NormalizeCollectionType(folder.CollectionType),
                PrimaryLocation = primary,
                Locations = locations,
                IsPlaceable = id is not null && primary is not null,
            });
        }

        return new LibraryListDto { Libraries = list };
    }

    /// <summary>
    /// Normalizes Jellyfin's nullable <see cref="CollectionTypeOptions"/> to the stable lowercase wire
    /// string the app consumes (e.g. <c>movies</c>, <c>tvshows</c>). Returns null when the library has
    /// no collection type set. Explicit (not the server's global enum serializer) so the wire value is
    /// owned by this DTO and cannot drift with server serializer config.
    /// </summary>
    /// <param name="type">The library's collection type, when set.</param>
    /// <returns>The lowercase collection-type string, or null.</returns>
    private static string? NormalizeCollectionType(CollectionTypeOptions? type) => type switch
    {
        null => null,
        CollectionTypeOptions.movies => "movies",
        CollectionTypeOptions.tvshows => "tvshows",
        CollectionTypeOptions.music => "music",
        CollectionTypeOptions.musicvideos => "musicvideos",
        CollectionTypeOptions.homevideos => "homevideos",
        CollectionTypeOptions.boxsets => "boxsets",
        CollectionTypeOptions.books => "books",
        CollectionTypeOptions.mixed => "mixed",
        _ => type.Value.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Gets a single library item's current metadata by id, or null when unknown.
    /// </summary>
    /// <param name="itemId">The library item id.</param>
    /// <returns>The item DTO or null.</returns>
    public LibraryItemDto? GetItem(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        return item is null ? null : MapItem(item);
    }

    /// <summary>
    /// Resolves the CURRENT library item at an absolute file-system path, promoting a resolved
    /// Episode/Video to its owning Series/Movie (the correctable parent), or null when no item is (yet)
    /// indexed there. This is the deterministic post-conversion rebind: after a ConvertType moves files
    /// to a known destination (returned in <c>MovedPaths</c>), the app polls this with that path until it
    /// returns the freshly-scanned item — robust where a title search drifts. A null result means the
    /// rescan hasn't indexed the new files yet (poll again) or the path is wrong.
    /// </summary>
    /// <param name="path">The absolute path the item's files live at (e.g. a ConvertType MovedPaths entry).</param>
    /// <returns>The current library item at that path, or null when nothing is indexed there yet.</returns>
    public LibraryItemDto? GetItemByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();

        // Try file first (a movie/episode video file), then folder (a movie/series directory). This
        // mirrors ResolveJob's resolution and covers callers polling with either MovedPaths[i] (a file)
        // or the item directory.
        var item = _libraryManager.FindByPath(trimmed, isFolder: false)
            ?? _libraryManager.FindByPath(trimmed, isFolder: true)
            ?? _libraryManager.FindByPath(trimmed, isFolder: null);

        if (item is null)
        {
            return null;
        }

        return MapItem(PromoteToCorrectable(item));
    }

    /// <summary>
    /// Proxies Jellyfin's native remote (provider) search for a free-text title. The search Name is
    /// arbitrary — it is NOT constrained to the current item's match, so the user can search a totally
    /// different title. The item id only supplies provider context.
    /// </summary>
    /// <param name="itemId">The item being corrected (context; also validates the item exists).</param>
    /// <param name="kind">Search kind: Movie or Series.</param>
    /// <param name="name">Free-text title to search for.</param>
    /// <param name="year">Optional production year to disambiguate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The candidate matches, or null when the item does not exist.</returns>
    public async Task<IReadOnlyList<RemoteSearchCandidateDto>?> RemoteSearchAsync(
        Guid itemId,
        BaseItemKind kind,
        string name,
        int? year,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        IEnumerable<RemoteSearchResult> results;
        if (kind == BaseItemKind.Series)
        {
            var query = new RemoteSearchQuery<SeriesInfo>
            {
                ItemId = itemId,
                SearchInfo = new SeriesInfo { Name = name, Year = year },
            };
            results = await _providerManager
                .GetRemoteSearchResults<Series, SeriesInfo>(query, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var query = new RemoteSearchQuery<MovieInfo>
            {
                ItemId = itemId,
                SearchInfo = new MovieInfo { Name = name, Year = year },
            };
            results = await _providerManager
                .GetRemoteSearchResults<Movie, MovieInfo>(query, cancellationToken)
                .ConfigureAwait(false);
        }

        return results.Select(MapCandidate).ToList();
    }

    /// <summary>
    /// Applies a correction to a library item and awaits a full metadata + image refresh, mirroring
    /// Jellyfin's own ItemLookupController.ApplySearchCriteria. The provider ids are set explicitly
    /// first (a refresh does not erase them), then a FullRefresh with ReplaceAllMetadata rewrites the
    /// item from the chosen providers. This awaits completion, so the returned item is the refreshed one.
    /// </summary>
    /// <param name="itemId">The library item to correct.</param>
    /// <param name="providerIds">The provider ids to set (e.g. { "Tmdb": "603" }). Must be non-empty.</param>
    /// <param name="candidate">
    /// Optional full remote-search result the user picked. When supplied it is passed through as the
    /// refresh SearchResult (native path). When null, a minimal result carrying just the provider ids
    /// is synthesized (explicit-provider path). Both drive the identical refresh.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The refreshed item DTO, or null when the item does not exist.</returns>
    public async Task<LibraryItemDto?> ApplyAsync(
        Guid itemId,
        IReadOnlyDictionary<string, string> providerIds,
        RemoteSearchResult? candidate,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        var searchResult = candidate ?? new RemoteSearchResult();
        searchResult.ProviderIds = new Dictionary<string, string>(providerIds, StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation(
            "JellyFetch: applying metadata correction to {ItemId} ({ItemName}): {@ProviderIds}",
            item.Id,
            item.Name,
            searchResult.ProviderIds);

        // A refresh won't erase provider ids, so set them explicitly before refreshing.
        item.ProviderIds = new Dictionary<string, string>(searchResult.ProviderIds, StringComparer.OrdinalIgnoreCase);

        await _providerManager.RefreshFullItem(
            item,
            new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = true,
                ReplaceAllImages = true,
                SearchResult = searchResult,
                RemoveOldMetadata = true,
            },
            cancellationToken).ConfigureAwait(false);

        // Re-read so the returned metadata reflects the refreshed state.
        var refreshed = _libraryManager.GetItemById(itemId) ?? item;
        return MapItem(refreshed);
    }

    /// <summary>
    /// Converts a library item's type by re-ingesting it. Jellyfin has NO in-place type change — an
    /// item's type is its CLR subclass + folder shape (verified: BaseItem kind is derived from
    /// GetType().Name; there is no reclassify API). So this: (1) collects the item's video file(s),
    /// (2) moves them into the TARGET library root with the correct layout + a seed NFO, (3) deletes the
    /// old mis-typed library item WITHOUT deleting the (already-moved) files, and (4) triggers a scoped
    /// rescan so Jellyfin re-creates the item as the correct type. The rescan is async — the new item id
    /// is not known synchronously, hence the "RescanPending" result.
    ///
    /// <para>The target is a <see cref="MediaCategory"/>: <c>Movie</c>/<c>Series</c> select the movie/
    /// series library roots; <c>Other</c> selects the fallback root (falling back to the movie root when
    /// unset — mirroring <see cref="NaiveMediaPlacer"/>'s <see cref="MediaCategory.Other"/> precedence).
    /// Jellyfin has no literal "Other" item type — what it re-types the item as depends on which library
    /// the fallback root belongs to (the user's Jellyfin config); JellyFetch only relocates it there.</para>
    /// </summary>
    /// <param name="itemId">The library item to convert (must currently be a Movie or Series).</param>
    /// <param name="targetCategory">The desired category: Movie, Series, or Other.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="declaration">
    /// Optional explicit series identity/numbering (target series name, season, episode) for a
    /// →Series conversion. A declaration ALWAYS wins over derived evidence — the whole point is that
    /// ordinal-only file names are irreducibly ambiguous, so the user's statement is the authority.
    /// Ignored for →Movie/Other conversions.
    /// </param>
    /// <param name="libraryId">
    /// Optional explicit destination library id; null ⇒ the target category picks the root. An explicit
    /// id SUPERSEDES category-driven selection, the same precedence <see cref="ReclassifyJobAsync"/> and
    /// download-time placement use. This parameter is what makes the occupied-slot refusal's third
    /// escape ("retry with an explicit LibraryId") reachable on this path — see
    /// <see cref="ConvertTypeRequest.LibraryId"/> for why no combination of existing calls substituted
    /// for it.
    /// </param>
    /// <returns>The conversion outcome.</returns>
    public Task<ConvertTypeResult> ConvertTypeAsync(
        Guid itemId,
        MediaCategory targetCategory,
        CancellationToken cancellationToken,
        SeriesDeclaration? declaration = null,
        string? libraryId = null)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return Task.FromResult(ConvertTypeResult.NotFound());
        }

        var currentKind = MapKind(item);
        if (currentKind != BaseItemKind.Movie && currentKind != BaseItemKind.Series)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(
                $"Only Movie and Series items can be converted. This item is a {currentKind}. "
                + "Correct the parent show/movie instead of an individual episode."));
        }

        // "Already that type" for Movie/Series is a straight kind match. (Other has no item kind, so it
        // is never a straight match here — its no-op case is the same-root check inside the re-ingest.)
        if ((targetCategory == MediaCategory.Movie && currentKind == BaseItemKind.Movie)
            || (targetCategory == MediaCategory.Series && currentKind == BaseItemKind.Series))
        {
            return Task.FromResult(ConvertTypeResult.Rejected($"Item is already a {currentKind}."));
        }

        // Resolve the destination root from the user's Jellyfin libraries, read live (W-065). An
        // explicit library id supersedes category-driven selection (Series→tvshows, Movie/Other→movies)
        // — byte-for-byte the same precedence as ReclassifyJobAsync and download-time placement, so the
        // two correction paths cannot drift apart in what they accept. Returns a specific error when the
        // id matches no library, or when no library of the needed type exists.
        var (targetRoot, rootError) = string.IsNullOrWhiteSpace(libraryId)
            ? _rootResolver.Resolve(null, targetCategory)
            : _rootResolver.ResolveById(libraryId!.Trim());
        if (rootError is not null)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(rootError));
        }

        // The layout follows the TARGET category (Series ⇒ episode layout; Movie/Other ⇒ titled movie
        // layout). The fallback library decides what "Other" becomes on rescan.
        var layAsSeries = targetCategory == MediaCategory.Series;
        return Task.FromResult(ReIngest(item, targetRoot!, layAsSeries, targetCategory.ToString(), itemId, "convert-type", declaration));
    }

    /// <summary>
    /// Moves a completed library item into a DIFFERENT Jellyfin library, chosen by explicit library id —
    /// the "change destination library" operation. This is the SAME destructive re-ingest as
    /// <see cref="ConvertTypeAsync"/> (move files → delete old DB item → async rescan, W-066), only the
    /// target root comes from an explicit library id (via <see cref="ILibraryRootResolver.ResolveById"/>)
    /// instead of a category, and the item KEEPS its current kind — so this supports moving between two
    /// libraries of the SAME collection type (e.g. Movies A → Movies B), the new capability. Reuses the
    /// exact same outcome vocabulary (NotFound / Superseded / PermissionDenied / Rejected / RescanPending)
    /// and the reliable by-PATH rebind. The layout applied matches the item's CURRENT kind (a Series
    /// stays a Series-shaped tree; a Movie stays a Movie-shaped folder), so a same-type move preserves
    /// the layout.
    /// </summary>
    /// <param name="itemId">The library item to move (must currently be a Movie or Series).</param>
    /// <param name="targetLibraryId">The destination library id (VirtualFolderInfo.ItemId from GET /Jellyfetch/Libraries).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The move outcome (same shape as convert-type).</returns>
    public Task<ConvertTypeResult> ChangeLibraryAsync(Guid itemId, string targetLibraryId, CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return Task.FromResult(ConvertTypeResult.NotFound());
        }

        var currentKind = MapKind(item);
        if (currentKind != BaseItemKind.Movie && currentKind != BaseItemKind.Series)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(
                $"Only Movie and Series items can be moved between libraries. This item is a {currentKind}. "
                + "Act on the parent show/movie instead of an individual episode."));
        }

        // Resolve the destination root from the explicit target library id, read live (W-065).
        var (targetRoot, rootError) = _rootResolver.ResolveById(targetLibraryId);
        if (rootError is not null)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(rootError));
        }

        // Same-type move preserves the item's current shape (Series⇒series tree, Movie⇒movie folder).
        var layAsSeries = currentKind == BaseItemKind.Series;
        // The "type" reported back is unchanged (a same-library move does not retype), so report the
        // current kind — the client uses MovedPaths/ItemDirectory (by-PATH rebind) regardless.
        return Task.FromResult(ReIngest(item, targetRoot!, layAsSeries, currentKind.ToString(), itemId, "change-library"));
    }

    /// <summary>
    /// Re-files EVERYTHING a completed JellyFetch job produced as a different category — the resolution
    /// path for a wrong automatic guess, and the post-hoc manual override.
    ///
    /// <para>WHY JOB-SCOPED RATHER THAN ITEM-SCOPED. One ambiguous download can become N library items
    /// (a 3-episode pack mis-filed as 3 standalone movies — the reported bug). Correcting that with N
    /// item-level <see cref="ConvertTypeAsync"/> calls means N round-trips, N rescans, N independently
    /// failable steps, and a client loop that can strand the library half-converted. Here the job's own
    /// <c>FinalPaths</c> are the authoritative file set, so the whole correction is ONE plan: all files
    /// are laid out together (episode numbering therefore comes out E01/E02/E03 from a single validated
    /// plan), every stale item is dropped, and one scoped rescan runs. The plan is fully validated
    /// before a single byte moves, so a rejection moves nothing.</para>
    ///
    /// <para>Reuses the item-level machinery wholesale — <see cref="TypeConversionLayout"/> for layout +
    /// NFO, <c>SafeFileMove</c> for never-overwrite moves, <see cref="PlacementPermissions"/> for the
    /// write pre-flight, and the same <see cref="ConvertTypeResult"/> outcome vocabulary — so the client
    /// reuses its existing by-PATH poll-rebind flow unchanged.</para>
    /// </summary>
    /// <param name="job">The completed job to re-file.</param>
    /// <param name="targetCategory">The category to re-file as: Movie, Series or Other.</param>
    /// <param name="files">The job's produced files (the caller supplies them, including any children's).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="declaration">Optional explicit series identity/numbering; always beats derived evidence.</param>
    /// <param name="libraryId">Optional explicit destination library id; null ⇒ the category picks the root.</param>
    /// <returns>The re-ingest outcome, in the same vocabulary as convert-type.</returns>
    public Task<ConvertTypeResult> ReclassifyJobAsync(
        DownloadJob job,
        MediaCategory targetCategory,
        IReadOnlyList<string> files,
        CancellationToken cancellationToken,
        SeriesDeclaration? declaration = null,
        string? libraryId = null)
    {
        if (job.State != JobState.Completed)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(
                $"Only a completed download can be re-filed; this job is {job.State}. "
                + "Retry or cancel it instead."));
        }

        // The job's own record of what it produced is the authority — NOT a library lookup, which would
        // miss files the scan has not indexed yet and would force us to guess how N items relate.
        var videoFiles = files
            .Where(p => !string.IsNullOrWhiteSpace(p)
                && _videoExtensions.Contains(Path.GetExtension(p))
                && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (videoFiles.Count == 0)
        {
            // Distinguish "never had any" from "already moved" the same way the item-level path does:
            // a job that recorded paths which no longer exist has been superseded by another operation.
            return Task.FromResult(files.Count > 0
                ? ConvertTypeResult.Superseded(
                    "This job's files are no longer where it recorded them — something already moved or "
                    + "removed them, so this job's record is stale. Refresh the job list, and correct the "
                    + "item through the library (resolve it by path via GET /Jellyfetch/Metadata/Items/ByPath).")
                : ConvertTypeResult.Rejected(
                    "This job produced no video files on disk, so there is nothing to re-file."));
        }

        // An explicit library id supersedes category-driven root selection — same precedence as at
        // download time, so a correction cannot land somewhere a fresh submission never would.
        var (targetRoot, rootError) = string.IsNullOrWhiteSpace(libraryId)
            ? _rootResolver.Resolve(null, targetCategory)
            : _rootResolver.ResolveById(libraryId!.Trim());
        if (rootError is not null)
        {
            return Task.FromResult(ConvertTypeResult.Rejected(rootError));
        }

        // HONEST no-op guard, derived from the files themselves rather than the recorded category: if
        // everything already lives under the target root the move would achieve nothing. Checked before
        // the category comparison so a job whose recorded category drifted from disk still gets truth.
        // A move is a genuine no-op only when NEITHER the root NOR the layout SHAPE would change. Root
        // alone is not enough: Series and Movie/Other differ in shape but Movie and Other share a root,
        // so "same root" would wrongly refuse a movie-folder → series-tree correction inside one library.
        var shapeUnchanged = (job.Category == MediaCategory.Series) == (targetCategory == MediaCategory.Series);
        if (shapeUnchanged && videoFiles.All(f => TypeConversionLayout.PathIsUnder(f, targetRoot!)))
        {
            return Task.FromResult(ConvertTypeResult.Rejected(
                "These files already live in that library with that layout, so re-filing them would be a "
                + "no-op. If the classification is right, confirm it with POST "
                + $"/Jellyfetch/Downloads/{job.Id}/ConfirmCategory instead."));
        }

        try
        {
            PlacementPermissions.EnsureWritable(targetRoot!);
        }
        catch (PlacementPermissionException ex)
        {
            return Task.FromResult(ConvertTypeResult.PermissionDenied(ex.Message));
        }

        // Resolve the stale library items covering the CURRENT paths BEFORE moving anything — after the
        // move these lookups would find nothing and the mis-typed entries would linger forever.
        var staleItems = ResolveItemsCovering(videoFiles);

        // Remember the source containers (for ghost-folder cleanup) while the files are still there.
        var sourceContainers = videoFiles
            .Select(Path.GetDirectoryName)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var sourceRoot = ResolveSourceRoot(videoFiles[0]);

        var title = string.IsNullOrWhiteSpace(job.Title) ? "Untitled" : job.Title;

        List<string> movedPaths;
        string newItemDir;
        try
        {
            if (targetCategory == MediaCategory.Series)
            {
                // The series name must not become an episode's own title (that is what produced "N
                // one-episode series"). The job's SeriesName is the strongest non-declared evidence.
                var seriesName = declaration?.SeriesName;
                if (string.IsNullOrWhiteSpace(seriesName))
                {
                    seriesName = TypeConversionLayout.ResolveSeriesName(
                        title,
                        null,
                        itemIsSeries: false,
                        sourceContainers.Count == 1 ? sourceContainers[0] : null,
                        sourceRoot,
                        videoFiles,
                        job.SeriesName);
                }

                (movedPaths, newItemDir) = LayOutAsSeries(
                    targetRoot!,
                    seriesName,
                    null,
                    videoFiles,
                    declaration?.Season,
                    declaration?.Episode);
            }
            else
            {
                (movedPaths, newItemDir) = LayOutAsMovie(targetRoot!, title, null, videoFiles);
            }
        }
        catch (PlacementPermissionException ex)
        {
            return Task.FromResult(ConvertTypeResult.PermissionDenied(ex.Message));
        }
        catch (FileCollisionException ex)
        {
            // Never-overwrite: the plan is validated up front, so NOTHING moved. Report the collision
            // verbatim — its message already names the file and tells the user how to proceed.
            return Task.FromResult(ConvertTypeResult.Rejected(ex.Message));
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "JellyFetch: reclassify move failed for job {JobId}", job.Id);
            return Task.FromResult(ConvertTypeResult.Rejected($"Failed to move files: {ex.Message}"));
        }

        foreach (var stale in staleItems)
        {
            try
            {
                _libraryManager.DeleteItem(stale, new DeleteOptions { DeleteFileLocation = false });
            }
            catch (Exception ex)
            {
                // The move already succeeded; a failed delete leaves a recoverable stale duplicate.
                _logger.LogWarning(ex, "JellyFetch: reclassify could not delete old item {ItemId}", stale.Id);
            }
        }

        string? cleanupWarning = null;
        foreach (var container in sourceContainers)
        {
            cleanupWarning ??= CleanUpSourceAfterMove(container, targetRoot!, newItemDir, sourceRoot);
        }

        try
        {
            _libraryMonitor.ReportFileSystemChanged(newItemDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JellyFetch: reclassify could not report change for {Path}", newItemDir);
        }

        _logger.LogInformation(
            "JellyFetch: reclassified job {JobId} ({Title}) → {TargetType}; moved {Count} file(s) into {Dir}, dropped {Stale} stale item(s), rescan pending",
            job.Id,
            title,
            targetCategory,
            movedPaths.Count,
            newItemDir,
            staleItems.Count);

        return Task.FromResult(ConvertTypeResult.RescanPending(
            job.Id,
            targetCategory.ToString(),
            targetRoot!,
            movedPaths,
            newItemDir,
            title,
            cleanupWarning));
    }

    /// <summary>
    /// Resolves the DISTINCT correctable library items (Movie/Series) that currently cover a set of
    /// video file paths. A 3-episode pack mis-filed as 3 movies yields 3 items; the same pack correctly
    /// filed as one series yields 1. Unindexed paths simply contribute nothing — a file the scan has not
    /// reached yet still gets moved, it just has no stale entry to drop.
    /// </summary>
    /// <param name="videoFiles">The current absolute file paths.</param>
    /// <returns>The distinct owning items.</returns>
    private List<BaseItem> ResolveItemsCovering(IReadOnlyList<string> videoFiles)
    {
        var byId = new Dictionary<Guid, BaseItem>();

        foreach (var file in videoFiles)
        {
            var found = _libraryManager.FindByPath(file, isFolder: false)
                ?? _libraryManager.FindByPath(file, isFolder: null);
            if (found is null)
            {
                continue;
            }

            var correctable = PromoteToCorrectable(found);
            byId.TryAdd(correctable.Id, correctable);
        }

        return byId.Values.ToList();
    }

    /// <summary>
    /// The shared destructive re-ingest used by BOTH convert-type and change-library: stale-item guard →
    /// no-op guard → collect files → per-library write pre-flight (W-049) → lay out under the target root
    /// → delete old DB item (files kept) → trigger scoped rescan. Returns the same
    /// <see cref="ConvertTypeResult"/> outcomes so the controller mapping is identical. The by-PATH
    /// rebind (RescanPending carries MovedPaths + ItemDirectory) and the 409-Superseded stale guard
    /// (W-066) live here, so both operations get them for free.
    /// </summary>
    /// <param name="item">The resolved source item (already validated to be a Movie or Series).</param>
    /// <param name="targetRoot">The resolved destination library root (Locations[0] of the chosen library).</param>
    /// <param name="layAsSeries">True ⇒ lay out as a Series tree; false ⇒ as a Movie folder.</param>
    /// <param name="reportedType">The <c>TargetType</c> to echo in the result (a category name or the kept kind).</param>
    /// <param name="itemId">The item id (for logging + the result's SourceItemId).</param>
    /// <param name="operation">Short operation name for log lines ("convert-type" / "change-library").</param>
    /// <param name="declaration">The user's optional explicit series identity/numbering declaration; null ⇒ derive from evidence.</param>
    /// <returns>The re-ingest outcome.</returns>
    private ConvertTypeResult ReIngest(
        BaseItem item,
        string targetRoot,
        bool layAsSeries,
        string reportedType,
        Guid itemId,
        string operation,
        SeriesDeclaration? declaration = null)
    {
        // STALE / SUPERSEDED guard (409): the item still resolves by id (GetItemById can return a
        // deleted/cached entry, or the app is holding a now-dead id from before a prior move), but its
        // recorded on-disk location no longer exists — a prior move already moved the files away. Report
        // this honestly and actionably instead of a misleading "no video files" message, and BEFORE any
        // move so we never re-file a ghost. The app should re-resolve the current item by path (ByPath)
        // rather than re-act on this dead id. (W-066 trap 2.)
        if (!ItemLocationExists(item))
        {
            return ConvertTypeResult.Superseded(
                "This item appears to have already been moved or converted — its files are no longer at its "
                + "recorded location, so it is a stale entry. Refresh to see the current item (resolve it by its "
                + "new file path via GET /Jellyfetch/Metadata/Items/ByPath), then act on that item instead.");
        }

        // HONEST no-op guard: if the item already lives UNDER the target root, the move+rescan would just
        // re-file it into the same library (misleading). Config-free: derived from the item's own path,
        // not configured roots. Covers same-type ChangeLibrary to the current library and convert-to-Other
        // when the target library is the one the item is already in.
        var currentPath = item.Path;
        if (!string.IsNullOrWhiteSpace(currentPath) && TypeConversionLayout.PathIsUnder(currentPath, targetRoot))
        {
            return ConvertTypeResult.Rejected(
                "The target library is the same one this item already lives in, so the move would be a "
                + "no-op. Pick a DISTINCT library and retry.");
        }

        // Gather the physical video files backing this item BEFORE we touch anything.
        var videoFiles = CollectVideoFiles(item);
        if (videoFiles.Count == 0)
        {
            return ConvertTypeResult.Rejected(
                "Could not locate any video files on disk for this item, so it cannot be re-ingested. "
                + "The files may have been moved or removed outside JellyFetch.");
        }

        // W-049: the move crosses library roots — fail fast (before any move) if the TARGET root isn't
        // writable by the Jellyfin service user, so we never half-move. The message names the directory.
        try
        {
            PlacementPermissions.EnsureWritable(targetRoot);
        }
        catch (PlacementPermissionException ex)
        {
            return ConvertTypeResult.PermissionDenied(ex.Message);
        }

        var title = string.IsNullOrWhiteSpace(item.Name) ? "Untitled" : item.Name;
        var year = item.ProductionYear;

        // Remember the item's source container so we can clean up the ghost folder left behind after the
        // videos are moved out (WI-004 / W-066 trap 1). For a Movie, Path is the movie folder / file; for
        // a Series it is the series folder. Resolve the owning SOURCE library root NOW (before the move,
        // while the item still lives there) so cleanup can hard-guard against ever deleting a library root.
        var sourceContainer = SourceContainerDir(item);
        var sourceRoot = ResolveSourceRoot(item.Path);

        List<string> movedPaths;
        string newItemDir;
        try
        {
            if (layAsSeries)
            {
                // The SERIES name must not be the converted item's own title (that produced "N
                // one-episode series each named after an episode"). Resolve it from the strongest
                // available evidence, with the user's explicit declaration winning outright.
                var seriesName = TypeConversionLayout.ResolveSeriesName(
                    title,
                    year,
                    itemIsSeries: MapKind(item) == BaseItemKind.Series,
                    sourceContainer,
                    sourceRoot,
                    videoFiles,
                    declaration?.SeriesName);

                (movedPaths, newItemDir) = LayOutAsSeries(
                    targetRoot,
                    seriesName,
                    year,
                    videoFiles,
                    declaration?.Season,
                    declaration?.Episode);
            }
            else
            {
                (movedPaths, newItemDir) = LayOutAsMovie(targetRoot, title, year, videoFiles);
            }
        }
        catch (PlacementPermissionException ex)
        {
            return ConvertTypeResult.PermissionDenied(ex.Message);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "JellyFetch: {Operation} move failed for {ItemId}", operation, itemId);
            return ConvertTypeResult.Rejected($"Failed to move files: {ex.Message}");
        }

        // Delete the OLD library item, keeping the (already-moved) files on disk. Its old on-disk
        // location is now empty of the video we moved; Jellyfin drops the stale item.
        try
        {
            _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false });
        }
        catch (Exception ex)
        {
            // The move already succeeded; a delete failure is non-fatal (the rescan + a stale duplicate
            // is recoverable), but report it honestly so the user knows to clean up the old entry.
            _logger.LogWarning(ex, "JellyFetch: {Operation} could not delete old item {ItemId}", operation, itemId);
        }

        // Clean up the emptied source container (WI-004 / W-066 trap 1) and trigger a scoped rescan on the
        // OLD location so Jellyfin drops the now-empty ghost Series/Season promptly. STRICTLY only-if-
        // empty-of-media, hard-guarded against deleting a library root or a folder that still holds a
        // sibling episode. Non-fatal: any problem is surfaced as a warning on the (still successful) result.
        var cleanupWarning = CleanUpSourceAfterMove(sourceContainer, targetRoot, newItemDir, sourceRoot);

        // Trigger a scoped rescan on the new location so Jellyfin ingests it under the new library.
        try
        {
            _libraryMonitor.ReportFileSystemChanged(newItemDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JellyFetch: {Operation} could not report change for {Path}", operation, newItemDir);
        }

        _logger.LogInformation(
            "JellyFetch: {Operation} item {ItemId} ({Title}) → {TargetType}; moved {Count} file(s) into {Dir}, rescan pending",
            operation,
            itemId,
            title,
            reportedType,
            movedPaths.Count,
            newItemDir);

        return ConvertTypeResult.RescanPending(itemId, reportedType, targetRoot, movedPaths, newItemDir, title, cleanupWarning);
    }

    /// <summary>
    /// The directory that holds an item's files (the source container), used for ghost-folder cleanup: a
    /// Movie's parent folder (its <c>Path</c> is the movie folder or the file), a Series' own folder.
    /// Null when the item has no usable path.
    /// </summary>
    /// <param name="item">The source item.</param>
    /// <returns>The container directory, or null.</returns>
    private static string? SourceContainerDir(BaseItem item)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // A Series (Folder) IS its own container directory; a Movie's Path is the movie folder or a file.
        if (item is Folder)
        {
            return Directory.Exists(path) ? path : null;
        }

        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        return string.IsNullOrWhiteSpace(dir) ? null : dir;
    }

    /// <summary>
    /// The two-part source cleanup after a successful convert/change-library move (WI-004 / W-066 trap 1):
    /// (1) remove the emptied source container IF it is genuinely empty of media, then (2) trigger a
    /// scoped rescan on the OLD location so Jellyfin drops the now-empty container item promptly instead
    /// of leaving a ghost Series/Season until a scheduled scan. Both steps are NON-FATAL — the convert
    /// already succeeded (files moved, item re-ingested), so any problem here is surfaced as a warning
    /// string in the result, never as a failure. Returns a human-readable warning to annotate onto the
    /// success result, or null when cleanup was clean.
    /// </summary>
    /// <param name="container">The source container dir, or null.</param>
    /// <param name="targetRoot">The destination library root (guard: never delete at/under it).</param>
    /// <param name="newItemDir">The destination item dir (guard: never delete it).</param>
    /// <param name="sourceRoot">The source library ROOT (guard: never delete it or walk above it), or null when unknown.</param>
    /// <returns>A non-fatal warning to attach to the result, or null.</returns>
    private string? CleanUpSourceAfterMove(string? container, string targetRoot, string newItemDir, string? sourceRoot)
    {
        string? warning = null;
        var removed = false;

        // Pre-flight: probe writability of the source ROOT before attempting an rmdir (consistent with
        // how the move step probes the TARGET). A denial here is DETECT-AND-REPORT — we never chmod/chown.
        try
        {
            TypeConversionLayout.GhostCleanupOutcome outcome;
            try
            {
                if (!string.IsNullOrWhiteSpace(sourceRoot))
                {
                    PlacementPermissions.EnsureWritable(sourceRoot!);
                }

                outcome = TypeConversionLayout.RemoveEmptyMediaGhostFolder(container, targetRoot, newItemDir, sourceRoot);
            }
            catch (PlacementPermissionException)
            {
                // Pre-flight denial — surface at the real dir with the actionable chown/chmod fix, but
                // keep the container itself in the message so the user knows exactly what to fix.
                throw;
            }

            switch (outcome)
            {
                case TypeConversionLayout.GhostCleanupOutcome.Removed:
                    removed = true;
                    _logger.LogInformation("JellyFetch: removed empty source folder after move: {Dir}", container);
                    break;
                case TypeConversionLayout.GhostCleanupOutcome.KeptHasMedia:
                    _logger.LogInformation(
                        "JellyFetch: left source folder {Dir} in place — it still holds other media (not a ghost).",
                        container);
                    break;
            }
        }
        catch (PlacementPermissionException ex)
        {
            // MUST come before the UnauthorizedAccessException clause below: PlacementPermissionException
            // DERIVES from UnauthorizedAccessException, so the reverse order is a CS0160 compile error.
            _logger.LogWarning(ex, "JellyFetch: permission denied probing source root {Dir}", sourceRoot);
            warning = BuildSourceCleanupPermissionWarning(container ?? sourceRoot ?? "the source directory");
        }
        catch (UnauthorizedAccessException ex)
        {
            // W-049/W-050 family: hard-stop permission problem on the SOURCE. Report the exact dir + fix.
            // Non-fatal: the convert succeeded; the user just needs to remove the stale empty folder.
            _logger.LogWarning(ex, "JellyFetch: permission denied removing empty source folder {Dir}", container);
            warning = BuildSourceCleanupPermissionWarning(container ?? sourceRoot ?? "the source directory");
        }
        catch (IOException ex)
        {
            // Transient/disk I/O at the real operation. Non-fatal — a scheduled scan will still clear it.
            _logger.LogWarning(ex, "JellyFetch: could not remove empty source folder {Dir}", container);
            warning =
                $"The source folder could not be removed ({ex.Message}). The convert succeeded; a lingering "
                + "empty folder is harmless and a full library scan will clear it.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JellyFetch: unexpected error removing empty source folder {Dir}", container);
            warning =
                "The source folder could not be removed. The convert succeeded; a lingering empty folder is "
                + "harmless and a full library scan will clear it.";
        }

        // Step 2 (ALWAYS, even when we deliberately kept the folder or hit a problem): trigger a scoped
        // rescan on the OLD location so Jellyfin re-evaluates the now-empty container item and drops the
        // ghost. When we removed the container, the parent is the right thing to rescan (the container no
        // longer exists); otherwise rescan the container itself. Non-fatal.
        var oldRescanTarget = ResolveOldRescanTarget(container, removed, sourceRoot);
        if (!string.IsNullOrWhiteSpace(oldRescanTarget))
        {
            try
            {
                _libraryMonitor.ReportFileSystemChanged(oldRescanTarget!);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "JellyFetch: could not report change for old location {Path}", oldRescanTarget);
            }
        }

        return warning;
    }

    /// <summary>
    /// Chooses the OLD-location rescan target: when the container was removed we must rescan its PARENT
    /// (the container path no longer exists, and Jellyfin needs the parent to notice the child is gone);
    /// otherwise the container itself. Guarded so the parent is never above the source library root.
    /// </summary>
    /// <param name="container">The source container dir, or null.</param>
    /// <param name="removed">Whether the container was actually deleted.</param>
    /// <param name="sourceRoot">The source library root (guard for the parent walk), or null.</param>
    /// <returns>The path to report as changed, or null when none is safe.</returns>
    private static string? ResolveOldRescanTarget(string? container, bool removed, string? sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return null;
        }

        if (!removed)
        {
            return container;
        }

        var parent = Path.GetDirectoryName(container.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(parent))
        {
            return null;
        }

        // Never rescan-report ABOVE the source root — clamp to the source root itself when the parent
        // would escape it. (Reporting the root is fine: it is an existing directory Jellyfin owns.)
        if (!string.IsNullOrWhiteSpace(sourceRoot)
            && !TypeConversionLayout.PathIsUnder(parent, sourceRoot!))
        {
            return sourceRoot;
        }

        return parent;
    }

    private static string BuildSourceCleanupPermissionWarning(string dir) =>
        $"The convert succeeded, but JellyFetch could not remove the now-empty source folder '{dir}' "
        + "because the Jellyfin service user lacks write permission on it. Remove it manually, or grant "
        + $"access: sudo chown -R jellyfin:jellyfin \"{dir}\" && sudo chmod -R u+rwX \"{dir}\". "
        + "(On a non-Unix filesystem like exFAT/NTFS/vfat this needs a mount-option fix, not chown — "
        + "JellyFetch never changes permissions itself.) A ghost empty item may linger until you do.";

    /// <summary>
    /// Resolves the SOURCE library root the item currently lives under, by matching its path against the
    /// user's live Jellyfin virtual-folder locations. Used as the hard guard for ghost cleanup (never
    /// delete a library root, never walk above it). Null when no library owns the path.
    /// </summary>
    /// <param name="sourcePath">The item's current on-disk path.</param>
    /// <returns>The owning library root, or null.</returns>
    private string? ResolveSourceRoot(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return null;
        }

        string? best = null;
        foreach (var folder in _libraryManager.GetVirtualFolders())
        {
            if (folder.Locations is not { Length: > 0 } locations)
            {
                continue;
            }

            foreach (var loc in locations)
            {
                if (string.IsNullOrWhiteSpace(loc) || !TypeConversionLayout.PathIsUnder(sourcePath!, loc))
                {
                    continue;
                }

                // Prefer the DEEPEST matching root (longest), so nested libraries resolve correctly.
                if (best is null || loc.Length > best.Length)
                {
                    best = loc;
                }
            }
        }

        return best;
    }

    /// <summary>Builds a <see cref="RemoteSearchResult"/> from a client-supplied candidate DTO for the native apply path.</summary>
    /// <param name="dto">The candidate the client echoed back.</param>
    /// <returns>The native result, or null when the DTO has no provider ids.</returns>
    public static RemoteSearchResult? ToRemoteSearchResult(RemoteSearchCandidateDto dto)
    {
        if (dto.ProviderIds is null || dto.ProviderIds.Count == 0)
        {
            return null;
        }

        return new RemoteSearchResult
        {
            Name = dto.Name,
            ProductionYear = dto.ProductionYear,
            Overview = dto.Overview,
            ImageUrl = dto.ImageUrl,
            SearchProviderName = dto.SearchProviderName,
            ProviderIds = new Dictionary<string, string>(dto.ProviderIds, StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// When a resolved item is an Episode/Season, returns its owning Series; otherwise the item itself.
    /// The user corrects the show/movie, not an individual episode file.
    /// </summary>
    private static BaseItem PromoteToCorrectable(BaseItem item) => item switch
    {
        Episode { Series: { } series } => series,
        Season { Series: { } series } => series,
        _ => item,
    };

    private static BaseItemKind MapKind(BaseItem item) => item switch
    {
        Series => BaseItemKind.Series,
        Movie => BaseItemKind.Movie,
        Episode => BaseItemKind.Episode,
        _ => item.GetBaseItemKind(),
    };

    private LibraryItemDto MapItem(BaseItem item)
    {
        var id = item.Id;
        var idN = id.ToString("N", CultureInfo.InvariantCulture);

        string? posterTag = null;
        string? posterUrl = null;
        var hasPrimary = item.HasImage(ImageType.Primary, 0);
        if (hasPrimary)
        {
            var image = item.GetImageInfo(ImageType.Primary, 0);
            if (image is not null)
            {
                posterTag = GetImageCacheTag(item, image);
            }

            posterUrl = posterTag is null
                ? $"/Items/{idN}/Images/Primary"
                : $"/Items/{idN}/Images/Primary?tag={posterTag}";
        }

        return new LibraryItemDto
        {
            ItemId = idN,
            Name = item.Name ?? string.Empty,
            ProductionYear = item.ProductionYear,
            Type = MapKind(item).ToString(),
            ProviderIds = item.ProviderIds is { Count: > 0 }
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(),
            HasPrimaryImage = hasPrimary,
            PosterUrl = posterUrl,
            PosterTag = posterTag,
        };
    }

    /// <summary>
    /// Derives a stable cache tag for an image without depending on IImageProcessor (which would add a
    /// heavier dependency). The image's last-modified ticks are a sufficient cache key for the client.
    /// </summary>
    private static string GetImageCacheTag(BaseItem item, ItemImageInfo image)
    {
        try
        {
            return image.DateModified.Ticks.ToString("x", CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return item.Id.ToString("N", CultureInfo.InvariantCulture);
        }
    }

    private static RemoteSearchCandidateDto MapCandidate(RemoteSearchResult result) => new()
    {
        Name = result.Name ?? string.Empty,
        ProductionYear = result.ProductionYear,
        Overview = result.Overview,
        ImageUrl = result.ImageUrl,
        SearchProviderName = result.SearchProviderName,
        ProviderIds = result.ProviderIds is { Count: > 0 }
            ? new Dictionary<string, string>(result.ProviderIds, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(),
    };

    /// <summary>Video file extensions we treat as the item's payload when re-ingesting.</summary>
    private static readonly HashSet<string> _videoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".flv", ".webm", ".ts", ".m2ts", ".mpg", ".mpeg", ".vob",
    };

    /// <summary>
    /// True when the item's own recorded on-disk location still exists (as a file or a directory). A
    /// Movie's <see cref="BaseItem.Path"/> is its video/movie folder; a Series' is its folder. When this
    /// is false the item is stale/superseded — a prior conversion moved its files away — and it must not
    /// be re-converted. Distinct from <see cref="CollectVideoFiles"/> (which can be empty for other,
    /// non-stale reasons); this is the specific "already moved/converted" signal.
    /// </summary>
    private static bool ItemLocationExists(BaseItem item)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            // No recorded path at all — treat as "cannot verify a live location" ⇒ not the stale signal;
            // let the downstream no-video-files guard handle it rather than mislabel it as superseded.
            return true;
        }

        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>
    /// Collects the physical video files backing an item: for a Movie (a Video), its own path; for a
    /// Series (a Folder), the paths of its recursive Episode/Video children. Only real, existing files
    /// with a known video extension are returned.
    /// </summary>
    private static List<string> CollectVideoFiles(BaseItem item)
    {
        var paths = new List<string>();

        void Consider(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path)
                && _videoExtensions.Contains(Path.GetExtension(path))
                && File.Exists(path))
            {
                paths.Add(path);
            }
        }

        if (item is Folder folder)
        {
            foreach (var child in folder.GetRecursiveChildren())
            {
                if (child is Video)
                {
                    Consider(child.Path);
                }
            }
        }
        else
        {
            Consider(item.Path);
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Lays the video file(s) out as a Movie and delegates the file moves to <see cref="TypeConversionLayout"/>
    /// (extracted so the pure layout/NFO/move logic is unit-testable without a live Jellyfin server).
    /// </summary>
    private static (List<string> Moved, string ItemDir) LayOutAsMovie(string root, string title, int? year, List<string> videoFiles)
        => TypeConversionLayout.LayOutAsMovie(root, title, year, videoFiles);

    /// <summary>
    /// Lays the video file(s) out as a Series and delegates the file moves to <see cref="TypeConversionLayout"/>.
    /// Note the second argument is the SERIES name (resolved by the caller), not the item's own title.
    /// </summary>
    private static (List<string> Moved, string ItemDir) LayOutAsSeries(
        string root,
        string seriesName,
        int? year,
        List<string> videoFiles,
        int? declaredSeason,
        int? declaredEpisode)
        => TypeConversionLayout.LayOutAsSeries(root, seriesName, year, videoFiles, declaredSeason, declaredEpisode);
}

/// <summary>
/// An explicit, user-supplied statement of series identity and numbering for a →Series conversion.
/// This is the small-scale sibling of the download-side "declared category" seam: a file name that
/// carries only an ordinal (<c>001 - Foo.mp4</c>) cannot itself say whether it is episode 1 of a show
/// or item 1 of a box set, and no amount of filename evidence resolves that. So the USER declares the
/// kind/identity and the parser supplies the number. Every field is optional; each one present
/// overrides the corresponding derived guess.
/// </summary>
public sealed class SeriesDeclaration
{
    /// <summary>Gets or sets the target series name (the show the episode belongs to). Null/blank ⇒ derive.</summary>
    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the season number. Null ⇒ parsed from the file name, else 1.</summary>
    public int? Season { get; set; }

    /// <summary>
    /// Gets or sets the episode number for the FIRST file (further files continue sequentially).
    /// Null ⇒ parsed from the file name, else the next free slot in the destination season folder.
    /// </summary>
    public int? Episode { get; set; }

    /// <summary>Gets a value indicating whether this declaration carries anything at all.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(SeriesName) && Season is null && Episode is null;
}

/// <summary>
/// The pure, filesystem-only layout logic for type conversion (Movie ↔ Series): folder/file naming,
/// NFO generation, and the collision-safe cross-device move. Extracted from
/// <see cref="LibraryMetadataService"/> so it can be unit-tested in isolation with real temp-dir moves
/// — the strongest proof short of a live Jellyfin server (dream W-057: the service itself needs
/// ILibraryManager/IProviderManager which aren't injectable in a unit test, but this layer isn't).
/// Movie: {root}/{Title (Year)}/{Title (Year)}{ext} + &lt;movie&gt; NFO.
/// Series: {root}/{Title}/Season 01/{Title} - S01Eyy{ext} + tvshow.nfo.
/// </summary>
internal static class TypeConversionLayout
{
    /// <summary>The result of a source ghost-folder cleanup attempt (WI-004). Non-fatal: none of these fails the convert.</summary>
    public enum GhostCleanupOutcome
    {
        /// <summary>Nothing to do — no container, it didn't exist, or a hard safety guard refused it.</summary>
        NothingToDo,

        /// <summary>The container still holds media (a sibling episode) — deliberately left intact.</summary>
        KeptHasMedia,

        /// <summary>The emptied container was removed.</summary>
        Removed,
    }

    /// <summary>Lays the video file(s) out as a Movie. Returns the moved paths and the new item directory.</summary>
    /// <param name="root">The target (movie) library root.</param>
    /// <param name="title">The item title.</param>
    /// <param name="year">The production year, when known.</param>
    /// <param name="videoFiles">The source video files to move.</param>
    /// <returns>The moved absolute paths and the new item directory (rescan target).</returns>
    public static (List<string> Moved, string ItemDir) LayOutAsMovie(string root, string title, int? year, List<string> videoFiles)
    {
        var folderName = TitleWithYear(title, year);
        var itemDir = Path.Combine(root, folderName);

        // Build the FULL plan first, then validate it, then move. A half-moved item (file 1 placed,
        // file 2 colliding) is far worse to recover from than a refusal that touched nothing.
        var plan = new List<(string Source, string Target)>();
        for (var i = 0; i < videoFiles.Count; i++)
        {
            var ext = Path.GetExtension(videoFiles[i]);
            var stem = videoFiles.Count == 1 || i == 0
                ? folderName
                : string.Format(CultureInfo.InvariantCulture, "{0} - part{1}", folderName, i + 1);
            plan.Add((videoFiles[i], Path.Combine(itemDir, stem + ext)));
        }

        var moved = ExecutePlan(plan);

        // The movie-level NFO belongs to the item we just placed into its own titled folder; a
        // pre-existing DIFFERENT movie in that folder would already have failed the move above.
        WriteText(Path.Combine(itemDir, folderName + ".nfo"), BuildMovieNfo(title, year));
        return (moved, itemDir);
    }

    /// <summary>
    /// Lays the video file(s) out as a Series under <c>{root}/{seriesName}/Season NN/</c>.
    ///
    /// <para><b>Episode numbers are never invented from the loop index.</b> That was the ConvertType
    /// data-loss bug: numbering from the index WITHIN THE CALL made every single-item conversion restart
    /// at <c>S01E01</c>, so converting a second episode into the same series folder targeted the exact
    /// path of the first — which the old silent-overwrite move then destroyed. Per file, the episode
    /// number comes from, in order of authority:</para>
    /// <list type="number">
    ///   <item>an explicit caller declaration (<paramref name="declaredSeason"/> /
    ///   <paramref name="declaredFirstEpisode"/>) — the user said so, it wins;</item>
    ///   <item>a real ordinal parsed out of the SOURCE file name (<c>SxxEyy</c>, <c>1x02</c>, or an
    ///   ordinal-prefixed name like <c>"001 - Foo.mp4"</c>) — see <see cref="EpisodeOrdinal"/>. This is
    ///   what preserves real numbering when an already-numbered Series is moved between libraries;</item>
    ///   <item>otherwise the next free slot in the DESTINATION season folder, read off disk (max
    ///   existing <c>Eyy</c> + 1). A continuation, not a restart: it cannot collide, so a second
    ///   conversion appends as <c>E02</c> instead of overwriting <c>E01</c>.</item>
    /// </list>
    /// <para>Every target is validated for collisions BEFORE anything moves, and the moves themselves
    /// use <see cref="FileCollisionPolicy.Fail"/>: for an episode the file name IS an identity claim,
    /// so two different files claiming it is a human decision, never an overwrite and never a silent
    /// <c>" (1)"</c> rename (which Jellyfin would ingest as a bogus alternate version).</para>
    /// </summary>
    /// <param name="root">The target (series) library root.</param>
    /// <param name="seriesName">
    /// The SERIES name — never an episode's title. Callers converting a mis-detected episode must derive
    /// it (see <see cref="ResolveSeriesName"/>) or take the user's explicit declaration; passing the
    /// converted item's own name is exactly the "N one-episode series" bug.
    /// </param>
    /// <param name="year">The series year, when known (written into tvshow.nfo only when it is created).</param>
    /// <param name="videoFiles">The source video files to move.</param>
    /// <param name="declaredSeason">An explicit season number from the user, or null.</param>
    /// <param name="declaredFirstEpisode">An explicit episode number for the FIRST file (subsequent files continue from it), or null.</param>
    /// <returns>The moved absolute paths and the new item directory (rescan target).</returns>
    public static (List<string> Moved, string ItemDir) LayOutAsSeries(
        string root,
        string seriesName,
        int? year,
        List<string> videoFiles,
        int? declaredSeason = null,
        int? declaredFirstEpisode = null)
    {
        var series = Sanitize(seriesName);
        var itemDir = Path.Combine(root, series);

        var plan = PlanSeriesTargets(itemDir, series, videoFiles, declaredSeason, declaredFirstEpisode);
        var moved = ExecutePlan(plan.Select(p => (p.Source, p.Target)).ToList());

        // tvshow.nfo is a WRITE-IF-ABSENT series-level artifact (I-139), not this item's own sidecar:
        // converting a second episode into an existing series must NOT rewrite that series' name/year to
        // the episode's. Only the first writer (the one that creates the series folder) seeds it.
        WriteTextIfAbsent(Path.Combine(itemDir, "tvshow.nfo"), BuildTvShowNfo(seriesName, year));

        WriteEpisodeSidecars(plan, seriesName);
        return (moved, itemDir);
    }

    /// <summary>
    /// Writes the per-episode <c>&lt;episodedetails&gt;</c> sidecar for every planned file that carried
    /// a descriptive name, so the episode shows a CLEAN title rather than the file-name stem.
    ///
    /// <para>Two carriers, on purpose, because they fail differently (both measured live against
    /// Jellyfin 10.11.11 with all metadata providers disabled). The FILE NAME is the durable one: it
    /// cannot be separated from the media, and with no sidecar and no provider Jellyfin displays the
    /// whole stem — so <c>"S01E01 - Wayside Story 1"</c> degrades to an ugly-but-complete title
    /// instead of a destroyed one. The SIDECAR is the correct one: it is the only thing that makes
    /// Jellyfin show exactly <c>"Wayside Story 1"</c>. Neither subsumes the other.</para>
    ///
    /// <para>No description ⇒ no sidecar. The sidecar exists solely to carry information that would
    /// otherwise be lost; writing an empty-titled one for <c>"001.mkv"</c> would carry nothing and
    /// would only pin a fabricated title in front of whatever a metadata provider could have supplied.
    /// Season/episode numbers are deliberately NOT written either: the file name is the proven
    /// authority for numbering here, and a second, silently-outranking source of the same fact is
    /// exactly the trap the download path hit (an NFO whose episode number contradicted the file name
    /// it sat beside). This sidecar asserts one thing — the title.</para>
    ///
    /// <para>Sidecar writing is best-effort: the files are already correctly placed and numbered by
    /// the time we get here, so a failure to write a title hint must not fail — or worse, half-undo —
    /// a completed convert.</para>
    /// </summary>
    /// <param name="plan">The executed plan (targets and their preserved descriptions).</param>
    /// <param name="seriesName">The series name, written as <c>&lt;showtitle&gt;</c>.</param>
    private static void WriteEpisodeSidecars(List<SeriesPlanEntry> plan, string seriesName)
    {
        foreach (var entry in plan)
        {
            if (string.IsNullOrWhiteSpace(entry.EpisodeTitle) || !File.Exists(entry.Target))
            {
                continue;
            }

            try
            {
                WriteText(
                    Path.ChangeExtension(entry.Target, ".nfo"),
                    EpisodeNfoBody.Build(entry.EpisodeTitle!, seriesName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlacementPermissionException)
            {
                // The video is placed and correctly numbered; the title hint is an enhancement.
                // Losing it must never turn a successful convert into a failed one.
            }
        }
    }

    /// <summary>
    /// The filesystem-safe descriptive name to carry over from a source file, or null when it states
    /// none. A description made up entirely of path-invalid characters sanitizes to nothing and is
    /// treated as absent rather than filed as the literal word "Untitled".
    /// </summary>
    /// <param name="source">The source file path.</param>
    /// <returns>The sanitized description, or null.</returns>
    private static string? DescriptionFor(string source)
    {
        var raw = EpisodeOrdinal.DescriptiveRemainder(Path.GetFileNameWithoutExtension(source));
        if (raw is null)
        {
            return null;
        }

        var safe = Sanitize(raw);
        return safe.Equals("Untitled", StringComparison.Ordinal) && !raw.Contains("Untitled", StringComparison.OrdinalIgnoreCase)
            ? null
            : safe;
    }

    /// <summary>One planned episode move: where it comes from, where it lands, and the description preserved for it.</summary>
    /// <param name="Source">The source file.</param>
    /// <param name="Target">The target path.</param>
    /// <param name="EpisodeTitle">The descriptive name carried over, or null when the source stated none.</param>
    private readonly record struct SeriesPlanEntry(string Source, string Target, string? EpisodeTitle);

    /// <summary>
    /// Builds the (source → target) plan for a series layout: resolves each file's season/episode by the
    /// authority order documented on <see cref="LayOutAsSeries"/>, then hard-validates the plan (no two
    /// sources aiming at one target, no target already occupied on disk) BEFORE any file moves.
    /// </summary>
    /// <param name="itemDir">The destination series directory.</param>
    /// <param name="series">The sanitized series name (used in file names).</param>
    /// <param name="videoFiles">The source files.</param>
    /// <param name="declaredSeason">Explicit season, or null.</param>
    /// <param name="declaredFirstEpisode">Explicit first-episode number, or null.</param>
    /// <returns>The validated move plan.</returns>
    /// <exception cref="FileCollisionException">A target is already occupied, or two sources resolve to the same target.</exception>
    private static List<SeriesPlanEntry> PlanSeriesTargets(
        string itemDir,
        string series,
        List<string> videoFiles,
        int? declaredSeason,
        int? declaredFirstEpisode)
    {
        var plan = new List<SeriesPlanEntry>();

        // Occupancy is keyed on the SEASON/EPISODE SLOT, never on the target path. Two files that
        // claim E01 collide even when their descriptive names (and therefore their file names) differ
        // — the episode number is the identity claim, the description is decoration. Path-keyed
        // checking would also have gone blind the moment the naming scheme changed: a season folder
        // holding the older "{Series} - S01E01.mkv" must still be seen as occupying E01.
        var taken = new HashSet<(int Season, int Episode)>();

        // Per-season "next free episode" counters, seeded lazily from what is ALREADY on disk in that
        // season folder — this is what makes numbering continue across separate conversion calls.
        var nextFree = new Dictionary<int, int>();

        // The series name is deliberately absent from the file name: Jellyfin takes the series from
        // the FOLDER (verified live), so repeating it here buys nothing and costs the room that the
        // episode's own descriptive name needs.
        string TargetFor(int season, int episode, string? description, string ext)
        {
            var marker = string.Format(CultureInfo.InvariantCulture, "S{0:D2}E{1:D2}", season, episode);
            var stem = string.IsNullOrEmpty(description) ? marker : marker + " - " + description;
            return Path.Combine(SeasonDir(itemDir, season), stem + ext);
        }

        for (var i = 0; i < videoFiles.Count; i++)
        {
            var source = videoFiles[i];
            var ext = Path.GetExtension(source);

            // Extracted from the SOURCE name regardless of how the number below is decided, so an
            // explicitly declared episode number still keeps the description ("001 - Foo" declared as
            // E05 ⇒ "S01E05 - Foo").
            var description = DescriptionFor(source);

            int season;
            int episode;

            if (declaredFirstEpisode is { } firstEpisode)
            {
                season = declaredSeason ?? 1;
                episode = firstEpisode + i;
            }
            else if (EpisodeOrdinal.TryParse(Path.GetFileNameWithoutExtension(source), out var parsedSeason, out var parsedEpisode))
            {
                season = declaredSeason ?? parsedSeason ?? 1;
                episode = parsedEpisode;
            }
            else
            {
                // No statement of a number anywhere: take the next slot that is free BOTH on disk and
                // within this plan. Considering the plan matters for a mixed batch (some files carry an
                // ordinal, some don't) — otherwise an unnumbered file could be assigned the slot a
                // numbered sibling already claimed, and a legitimate move would fail as a "collision".
                season = declaredSeason ?? 1;
                if (!nextFree.TryGetValue(season, out var next))
                {
                    next = NextFreeEpisodeNumber(SeasonDir(itemDir, season));
                }

                while (taken.Contains((season, next)) || FindEpisodeSlotHolder(SeasonDir(itemDir, season), next) is not null)
                {
                    next++;
                }

                episode = next;
                nextFree[season] = next + 1;
            }

            var target = TargetFor(season, episode, description, ext);

            // Validate NOW, before a single byte moves. Reaching here with an occupied slot means an
            // EXPLICIT claim (declared or parsed) collided — a human decision, so refuse loudly.
            if (!taken.Add((season, episode)))
            {
                throw SafeFileMove.Collision(target);
            }

            if (FindEpisodeSlotHolder(SeasonDir(itemDir, season), episode) is { } holder)
            {
                // The REFUSE half of the shared occupied-slot policy. The download placer REROUTES on
                // this same condition; a user-initiated re-file refuses instead, and the reasoning for
                // the asymmetry — plus this message — lives in Media.OccupiedSlotRouting so the two
                // dispositions stay one policy rather than drifting into two. Do not inline the text.
                throw new FileCollisionException(
                    Media.OccupiedSlotRouting.DescribeRefusal(series, season, episode, holder),
                    holder);
            }

            plan.Add(new SeriesPlanEntry(source, target, description));
        }

        return plan;
    }

    /// <summary>Builds the <c>Season NN</c> directory path for a season number.</summary>
    /// <param name="itemDir">The series directory.</param>
    /// <param name="season">The season number (0 ⇒ "Season 00", Jellyfin's specials folder).</param>
    /// <returns>The season directory path.</returns>
    public static string SeasonDir(string itemDir, int season)
        => Path.Combine(itemDir, string.Format(CultureInfo.InvariantCulture, "Season {0:D2}", season));

    /// <summary>
    /// Reads the highest episode number already present in a season folder and returns the next one
    /// (1 when the folder is absent/empty). Disk is the source of truth here precisely because a
    /// per-call loop index is not: numbering must continue across independent conversion calls.
    /// </summary>
    /// <param name="seasonDir">The destination season directory (may not exist).</param>
    /// <returns>The next free episode number.</returns>
    public static int NextFreeEpisodeNumber(string seasonDir)
    {
        if (!Directory.Exists(seasonDir))
        {
            return 1;
        }

        var highest = 0;
        foreach (var file in Directory.EnumerateFiles(seasonDir))
        {
            if (!Media.EpisodeSlots.IsMediaFile(file))
            {
                continue;
            }

            if (EpisodeOrdinal.TryParse(Path.GetFileNameWithoutExtension(file), out _, out var episode)
                && episode > highest)
            {
                highest = episode;
            }
        }

        return highest + 1;
    }

    /// <summary>
    /// Returns the media file in <paramref name="seasonDir"/> that already claims
    /// <paramref name="episode"/>, or null when the slot is free.
    ///
    /// <para>Occupancy must be judged by the episode NUMBER a file states, not by whether one exact
    /// path exists. The two differ the moment file names carry a descriptive suffix: <c>S01E01.mkv</c>,
    /// <c>S01E01 - Foo.mkv</c> and the older <c>Wayside - S01E01.mkv</c> are three different paths all
    /// claiming episode 1, and a path-keyed check would happily file a second one beside the first —
    /// which Jellyfin then ingests as duplicate versions of one episode with unrecoverable ordering.
    /// This also keeps the never-overwrite guarantee true for libraries laid out by an older build.</para>
    /// </summary>
    /// <param name="seasonDir">The destination season directory (may not exist).</param>
    /// <param name="episode">The episode number to test.</param>
    /// <returns>The occupying file's path, or null.</returns>
    /// <remarks>
    /// Delegates to <see cref="Media.EpisodeSlots.FindHolder"/>, which is now the single implementation
    /// of "is this episode slot taken" for ALL THREE paths that need it — this move/convert path, the
    /// download placer (<c>NaiveMediaPlacer</c>), and the season-pack child builder. The rule used to
    /// live only here while the placer judged occupancy by path existence, which is precisely how a
    /// second encode (or a library laid out by an older build) could land beside an existing episode.
    /// Behaviour is unchanged: the shared type uses the same media-extension set and the same
    /// <see cref="EpisodeOrdinal"/> parser this method always used.
    /// </remarks>
    public static string? FindEpisodeSlotHolder(string seasonDir, int episode)
        => Media.EpisodeSlots.FindHolder(seasonDir, episode);

    /// <summary>
    /// Executes a validated (source → target) plan with <see cref="FileCollisionPolicy.Fail"/>, so a
    /// collision that appears between validation and the move still refuses rather than overwrites.
    /// </summary>
    /// <param name="plan">The validated plan.</param>
    /// <returns>The final absolute paths, in plan order.</returns>
    private static List<string> ExecutePlan(List<(string Source, string Target)> plan)
    {
        var moved = new List<string>();
        foreach (var (source, target) in plan)
        {
            var placed = MoveInto(target, source);
            if (placed is not null)
            {
                moved.Add(placed);
            }
        }

        return moved;
    }

    /// <summary>
    /// Decides which name a Series layout should use, given how much evidence the item actually carries.
    /// The rule that matters: <b>an episode's own title is never a series name</b>.
    ///
    /// <para>Authority order: an explicit user declaration → the item's own name when the item IS a
    /// Series (a cross-library move of a real show) → the name of the GROUPING FOLDER the file sits in,
    /// but only under evidence that the folder groups episodes (it is not the library root, it is not
    /// just this item's own titled folder, it holds several video files, and this item's file name
    /// carries an episode ordinal) → otherwise the item's own name.</para>
    ///
    /// <para>The evidence gate is deliberately narrow. <c>&lt;Movies&gt;/Wayside/001 - Foo.mp4</c> ⇒
    /// "Wayside" (the real-world bug: a CC series that landed flat as N standalone movies). But
    /// <c>&lt;Movies&gt;/Action/Die Hard.mkv</c> ⇒ "Die Hard", NOT "Action", because no ordinal makes
    /// that file look episodic. Where evidence is absent we do the non-destructive thing and use the
    /// item's own name; the caller can always declare the series name explicitly.</para>
    /// </summary>
    /// <param name="itemName">The item's own name (a movie/episode title, or a series name when itemIsSeries).</param>
    /// <param name="year">The item's production year, when known (used to recognise its own "Title (Year)" folder).</param>
    /// <param name="itemIsSeries">True when the item being laid out is already a Series.</param>
    /// <param name="sourceContainer">The directory the item's files currently live in, or null.</param>
    /// <param name="sourceRoot">The source library root, or null when unknown.</param>
    /// <param name="videoFiles">The item's own video files (their names are the ordinal evidence).</param>
    /// <param name="declared">An explicit series name from the user, or null/blank.</param>
    /// <returns>The series name to lay out under.</returns>
    public static string ResolveSeriesName(
        string itemName,
        int? year,
        bool itemIsSeries,
        string? sourceContainer,
        string? sourceRoot,
        IReadOnlyList<string> videoFiles,
        string? declared = null)
    {
        if (!string.IsNullOrWhiteSpace(declared))
        {
            return declared!.Trim();
        }

        if (itemIsSeries || string.IsNullOrWhiteSpace(sourceContainer) || !Directory.Exists(sourceContainer))
        {
            return itemName;
        }

        // The item's own titled folder is not grouping evidence — it IS the item.
        var folderName = Path.GetFileName(Normalize(sourceContainer!));
        if (string.IsNullOrWhiteSpace(folderName)
            || folderName.Equals(Sanitize(itemName), StringComparison.OrdinalIgnoreCase)
            || folderName.Equals(TitleWithYear(itemName, year), StringComparison.OrdinalIgnoreCase))
        {
            return itemName;
        }

        // Loose files directly in the library root have no grouping folder to borrow a name from.
        if (!string.IsNullOrWhiteSpace(sourceRoot) && SameRoot(sourceContainer!, sourceRoot!))
        {
            return itemName;
        }

        // Evidence 1: the folder holds SEVERAL video files (it groups things).
        var siblingVideos = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(sourceContainer!))
            {
                if (Media.EpisodeSlots.IsMediaFile(file))
                {
                    siblingVideos++;
                    if (siblingVideos > 1)
                    {
                        break;
                    }
                }
            }
        }
        catch (IOException)
        {
            return itemName;
        }
        catch (UnauthorizedAccessException)
        {
            return itemName;
        }

        if (siblingVideos < 2)
        {
            return itemName;
        }

        // Evidence 2: this item's own file name looks episodic (carries a real ordinal).
        var looksEpisodic = videoFiles.Any(f =>
            EpisodeOrdinal.TryParse(Path.GetFileNameWithoutExtension(f), out _, out _));

        return looksEpisodic ? folderName : itemName;
    }

    /// <summary>Builds a minimal Jellyfin-readable &lt;movie&gt; NFO carrying title + year (providers fill the rest on rescan).</summary>
    /// <param name="title">The movie title.</param>
    /// <param name="year">The year, when known.</param>
    /// <returns>The NFO XML body.</returns>
    public static string BuildMovieNfo(string title, int? year)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<movie>");
        sb.AppendLine("  <title>" + Xml(title) + "</title>");
        if (year is > 0)
        {
            sb.AppendLine("  <year>" + year.Value.ToString(CultureInfo.InvariantCulture) + "</year>");
        }

        sb.AppendLine("</movie>");
        return sb.ToString();
    }

    /// <summary>Builds a minimal series-level tvshow.nfo (title + optional year); providers fill the rest on rescan.</summary>
    /// <param name="title">The series title.</param>
    /// <param name="year">The year, when known.</param>
    /// <returns>The NFO XML body.</returns>
    public static string BuildTvShowNfo(string title, int? year)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<tvshow>");
        sb.AppendLine("  <title>" + Xml(title) + "</title>");
        if (year is > 0)
        {
            sb.AppendLine("  <year>" + year.Value.ToString(CultureInfo.InvariantCulture) + "</year>");
        }

        sb.AppendLine("</tvshow>");
        return sb.ToString();
    }

    /// <summary>Produces the "Title (Year)" movie folder/file stem (year omitted when unknown), sanitized.</summary>
    /// <param name="title">The title.</param>
    /// <param name="year">The year, when known.</param>
    /// <returns>The sanitized stem.</returns>
    public static string TitleWithYear(string title, int? year)
    {
        var t = Sanitize(title);
        return year is > 0 ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", t, year.Value) : t;
    }

    /// <summary>Replaces invalid filename characters with spaces; empty/blank → "Untitled".</summary>
    /// <param name="name">The raw name.</param>
    /// <returns>A filesystem-safe name.</returns>
    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Untitled" : cleaned;
    }

    /// <summary>
    /// True when two library roots are the same directory (normalized: full path, trailing separators
    /// trimmed, case-insensitive). Used by the convert no-op guard so relocating to the same root is
    /// rejected rather than silently re-filing the item as the same category.
    /// </summary>
    /// <param name="a">First root.</param>
    /// <param name="b">Second root.</param>
    /// <returns>True when they resolve to the same directory.</returns>
    public static bool SameRoot(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="path"/> is the same as, or nested under, <paramref name="root"/>
    /// (normalized). Used to determine which configured root an item currently lives in.
    /// </summary>
    /// <param name="path">The item path to test.</param>
    /// <param name="root">The candidate library root.</param>
    /// <returns>True when path is at or under root.</returns>
    public static bool PathIsUnder(string path, string root)
    {
        var np = Normalize(path);
        var nr = Normalize(root);
        if (string.Equals(np, nr, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return np.StartsWith(nr + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The decision + delete for the source ghost-folder cleanup after a cross-library / convert-type
    /// move (WI-004 / W-066 trap 1), factored PURE so it is unit-testable with real temp dirs — the
    /// strongest proof short of a live server. This deliberately does NOT catch permission/IO errors
    /// (except reporting them as a distinct outcome via probing): the caller wraps it for logging +
    /// non-fatal annotation, and a test can observe a real deletion or a real denial.
    ///
    /// <para>"Empty" is decided by remaining <b>media</b>, not by requiring zero files (WI-004): a
    /// leftover <c>.nfo</c>/poster or an empty <c>Season 01/</c> subfolder is fine to remove, but ANY
    /// remaining video file (a sibling episode of a multi-episode Series) HARD-blocks removal. When
    /// media remains we return <see cref="GhostCleanupOutcome.KeptHasMedia"/> and delete nothing — bias
    /// toward leaving something behind over deleting too much.</para>
    ///
    /// <para>Hard guards (checked before any delete): the container must exist; it must NOT be the
    /// destination or under the destination root; and it must NOT be at/under a configured library ROOT
    /// (<paramref name="sourceRoot"/>) — we only ever delete the item's own container (and its emptied
    /// media subfolders), never the library root that holds sibling shows/movies. Removal is bottom-up:
    /// empty media-free subfolders first, then the container itself, but we stop at (never remove) the
    /// source root.</para>
    /// </summary>
    /// <param name="container">The source container dir, or null (no-op).</param>
    /// <param name="targetRoot">The destination library root — never delete at/under it.</param>
    /// <param name="newItemDir">The destination item dir — never delete it.</param>
    /// <param name="sourceRoot">The source library ROOT (the item lived under it) — never delete it or walk above it. May be null when unknown; then only the container itself is considered.</param>
    /// <returns>The cleanup outcome (Removed / KeptHasMedia / NothingToDo).</returns>
    public static GhostCleanupOutcome RemoveEmptyMediaGhostFolder(string? container, string targetRoot, string newItemDir, string? sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(container) || !Directory.Exists(container))
        {
            return GhostCleanupOutcome.NothingToDo;
        }

        // Safety: never touch the destination or anything under the destination root.
        if (SameRoot(container, newItemDir) || PathIsUnder(container, targetRoot))
        {
            return GhostCleanupOutcome.NothingToDo;
        }

        // Safety: never delete a library ROOT itself (the folder that holds sibling shows/movies), and
        // never a container that IS the source root. We only clean the item's own container. When the
        // source root is unknown we still refuse to delete anything that looks like a filesystem root.
        if (!string.IsNullOrWhiteSpace(sourceRoot) && SameRoot(container, sourceRoot!))
        {
            return GhostCleanupOutcome.NothingToDo;
        }

        if (IsFilesystemRoot(container))
        {
            return GhostCleanupOutcome.NothingToDo;
        }

        // HARD block: any remaining media file anywhere under the container means real content is still
        // there (a sibling episode of a multi-episode Series). Leave everything; a full scan handles it.
        if (ContainsMedia(container))
        {
            return GhostCleanupOutcome.KeptHasMedia;
        }

        // No media remains. The container holds only non-media residue (NFO/poster) and/or empty
        // subfolders (an emptied "Season 01/"). Delete it recursively — recursive:true so an emptied
        // Season subfolder + a leftover tvshow.nfo don't block the Series-ghost cleanup. This is the
        // WI-004 fix: the old strict "zero entries" guard never cleaned a converted Series (its Season
        // subdir + tvshow.nfo always lingered). We only reach here after ContainsMedia() returned false.
        Directory.Delete(container, recursive: true);
        return GhostCleanupOutcome.Removed;
    }

    /// <summary>True when any file with a known media extension exists anywhere under <paramref name="dir"/>.</summary>
    /// <param name="dir">The directory to scan recursively.</param>
    /// <returns>True when at least one media file remains.</returns>
    public static bool ContainsMedia(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (Media.EpisodeSlots.IsMediaFile(file))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="path"/> normalizes to a filesystem root (no parent) — never delete it.</summary>
    private static bool IsFilesystemRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(full);
            return string.IsNullOrEmpty(parent);
        }
        catch (Exception)
        {
            return true; // If we can't reason about it, refuse to delete.
        }
    }

    private static string Normalize(string p)
    {
        try
        {
            var full = Path.GetFullPath(p);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    /// <summary>
    /// Moves <paramref name="source"/> to the exact <paramref name="target"/> path via the shared
    /// <see cref="SafeFileMove"/> with <see cref="FileCollisionPolicy.Fail"/>.
    ///
    /// <para>This used to be its own copy of the move logic, and that copy carried the data-loss bug:
    /// its single <c>catch (IOException)</c> was commented as the cross-device fallback but also caught
    /// plain "target already exists", then fell through to <c>File.Copy(…, overwrite: true)</c> —
    /// destroying the file that was already there, silently. Both concerns now live in
    /// <see cref="SafeFileMove"/>, which distinguishes them and cannot overwrite.</para>
    /// </summary>
    /// <param name="target">The exact absolute target path.</param>
    /// <param name="source">The source file to move.</param>
    /// <returns>The final path, or null if the move was skipped (never, under Fail).</returns>
    private static string? MoveInto(string target, string source)
        => SafeFileMove.Move(source, target, FileCollisionPolicy.Fail);

    private static void WriteText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, content);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw PlacementPermissions.Denied(dir, ex);
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> only when <paramref name="path"/> does not already exist —
    /// the "write-if-absent shared artifact" semantics the download placer already uses for
    /// <c>tvshow.nfo</c> (I-139). A series-level sidecar belongs to the SERIES, not to whichever item
    /// happened to be filed into it last, so an existing one must never be rewritten with a
    /// single episode's title.
    /// </summary>
    /// <param name="path">The sidecar path.</param>
    /// <param name="content">The content to seed when creating it.</param>
    private static void WriteTextIfAbsent(string path, string content)
    {
        if (File.Exists(path))
        {
            return;
        }

        WriteText(path, content);
    }

    private static string Xml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}

/// <summary>
/// Pulls a REAL episode ordinal out of a file name, for the library re-ingest layout. Deliberately
/// narrow: it recognises only the three shapes that unambiguously state a number, and returns false
/// for everything else so the caller falls back to a non-destructive next-free slot instead of
/// inventing one.
///
/// <list type="bullet">
///   <item><c>S01E02</c> / <c>s1e2</c> — season + episode (this is what preserves real numbering when
///   an already-correct Series is moved between libraries).</item>
///   <item><c>1x02</c> — season + episode.</item>
///   <item><c>"001 - Anything"</c> — an ordinal-PREFIXED name: episode only, season unknown. Requires a
///   separator (<c>- – _ .</c>) after 1–3 digits, which is what keeps <c>"2012.mkv"</c> or
///   <c>"2 Fast 2 Furious.mkv"</c> from being read as episode numbers.</item>
/// </list>
///
/// <para>This is intentionally NOT the torrent backend's <c>ReleaseNameParser</c>: that one scores
/// scene release names with a trust gate, this one answers a single narrow question about one file
/// name inside a conversion the user explicitly asked for.</para>
/// </summary>
internal static class EpisodeOrdinal
{
    // The season group allows up to FOUR digits on purpose: SVT content dates shows by YEAR and the
    // pipeline carries the year in SeasonNumber (a documented SVT quirk, I-098), so real file names in
    // this library look like "Show - S2024E05". Clamping to 2 digits would silently renumber those.
    private static readonly System.Text.RegularExpressions.Regex _seasonEpisode = new(
        @"[Ss](\d{1,4})[\s._-]*[Ee](\d{1,3})",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex _crossNotation = new(
        @"(?<![\dA-Za-z])(\d{1,2})[xX](\d{1,3})(?![\dA-Za-z])",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex _leadingOrdinal = new(
        @"^\s*(\d{1,3})\s*[-–_.]",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A stem that is nothing but a short number — a bare ordinal carrying no description.</summary>
    private static readonly System.Text.RegularExpressions.Regex _bareOrdinal = new(
        @"^\d{1,3}$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Leading whitespace plus at most one separator, i.e. the join between an ordinal and its description.</summary>
    private static readonly System.Text.RegularExpressions.Regex _leadingSeparator = new(
        @"^\s*[-–_.]?\s*",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Cap on the preserved description, leaving headroom for the "SxxEyy - " prefix and the extension.</summary>
    private const int MaxRemainderLength = 150;

    /// <summary>
    /// Tries to read a season/episode pair out of a file name (extension already stripped).
    /// </summary>
    /// <param name="fileNameWithoutExtension">The file name to inspect.</param>
    /// <param name="season">The parsed season, or null when the shape carries only an episode number.</param>
    /// <param name="episode">The parsed episode number (only valid when this returns true).</param>
    /// <returns>True when a real ordinal was found; false when the name states no number.</returns>
    public static bool TryParse(string? fileNameWithoutExtension, out int? season, out int episode)
    {
        season = null;
        episode = 0;

        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension))
        {
            return false;
        }

        var name = fileNameWithoutExtension!;

        var m = _seasonEpisode.Match(name);
        if (m.Success)
        {
            season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return episode > 0;
        }

        m = _crossNotation.Match(name);
        if (m.Success)
        {
            season = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return episode > 0;
        }

        m = _leadingOrdinal.Match(name);
        if (m.Success)
        {
            episode = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return episode > 0;
        }

        return false;
    }

    /// <summary>
    /// Extracts the DESCRIPTIVE part of a file name — the human-meaningful text that is not the
    /// ordinal — so a re-ingest layout can carry it across instead of destroying it.
    ///
    /// <para><b>Why this is needed at all.</b> Measured against a live Jellyfin 10.11.11 with every
    /// metadata provider disabled: Jellyfin resolves the SERIES from the folder and the SEASON/EPISODE
    /// from the file name, but it has no notion of an episode TITLE in a file name — the only named
    /// capture groups in its entire episode-expression list (<c>Emby.Naming</c>) are
    /// <c>seriesname</c>, <c>seasonnumber</c>, <c>epnumber</c> and <c>endingepnumber</c>, and trailing
    /// text is swallowed by <c>[^\\/]*$</c>. With no provider match and no NFO, an episode's displayed
    /// name is the WHOLE file-name stem, verbatim. That is precisely why the old
    /// <c>{Series} - SxxEyy</c> layout was lossy for Creative-Commons/archive.org content: it rewrote
    /// <c>"001 - Wayside Story 1"</c> to a stem containing no trace of "Wayside Story 1", and only a
    /// TMDb match made that look survivable.</para>
    ///
    /// <para>The rule: everything AFTER the ordinal match is the description; when no ordinal is
    /// stated at all, the whole name is the description (a plain <c>"Wayside Story 1.mkv"</c> is all
    /// title). Text BEFORE the ordinal is dropped — in practice that is the redundant series name,
    /// which Jellyfin takes from the folder anyway (verified live: files carrying no series name at
    /// all resolved into the correct series).</para>
    ///
    /// <para>Known edge, accepted deliberately: a title that legitimately BEGINS with a separator
    /// character (<c>".hack//Sign"</c>) loses that leading character when it directly follows an
    /// <c>SxxEyy</c> marker, because one leading separator is stripped. Dot-separated scene names
    /// (<c>"S01E01.The.Title"</c>) are far more common in this domain than dot-initial titles, and the
    /// alternative — keeping the dot — is wrong far more often.</para>
    /// </summary>
    /// <param name="fileNameWithoutExtension">The file name to inspect (extension already stripped).</param>
    /// <returns>The descriptive remainder, or null when the name is nothing but an ordinal.</returns>
    public static string? DescriptiveRemainder(string? fileNameWithoutExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension))
        {
            return null;
        }

        var name = fileNameWithoutExtension!;

        // Same three shapes, same precedence as TryParse — the remainder is defined by whichever
        // ordinal the numbering logic itself would have used, so the two can never disagree about
        // where the number ends and the description begins.
        foreach (var rx in new[] { _seasonEpisode, _crossNotation, _leadingOrdinal })
        {
            var m = rx.Match(name);
            if (m.Success)
            {
                return Clean(name[(m.Index + m.Length)..]);
            }
        }

        // A stem that is NOTHING but a short number ("001.mkv") is a bare ordinal with no description,
        // even though TryParse rejects it (it demands a separator before it will read a number out of
        // a name). Without this it would fall through to "no ordinal ⇒ the whole name is the title"
        // and produce the absurd "S01E01 - 001.mkv". The 1–3 digit bound is _leadingOrdinal's own, and
        // it is what keeps a genuinely numeric TITLE — "2012.mkv" — from being erased as an ordinal.
        return _bareOrdinal.IsMatch(name.Trim()) ? null : Clean(name);
    }

    /// <summary>
    /// Trims the leading separator run (whitespace plus at most ONE <c>- – _ .</c>) and any trailing
    /// separator junk, then caps the length so the composed file name stays comfortably inside the
    /// 255-byte limit every common filesystem imposes.
    /// </summary>
    /// <param name="value">The raw remainder.</param>
    /// <returns>The cleaned remainder, or null when nothing meaningful is left.</returns>
    private static string? Clean(string value)
    {
        var trimmed = _leadingSeparator.Replace(value, string.Empty).TrimEnd(' ', '-', '–', '_', '.');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        // A source stem can already sit near the filesystem limit; prefixing "SxxEyy - " would push it
        // over and turn a rename into an IOException. Truncating loses characters, failing loses the
        // whole convert.
        return trimmed.Length > MaxRemainderLength
            ? trimmed[..MaxRemainderLength].TrimEnd(' ', '-', '–', '_', '.')
            : trimmed;
    }
}

/// <summary>
/// Outcome of a <see cref="LibraryMetadataService.ConvertTypeAsync"/> call. Distinguishes not-found,
/// rejected (validation), permission-denied, and success (rescan pending) so the controller can map
/// each to the right HTTP status without leaking exceptions.
/// </summary>
public sealed class ConvertTypeResult
{
    private ConvertTypeResult(ConvertTypeOutcome outcome, string? error, ConvertTypeResultDto? dto)
    {
        Outcome = outcome;
        Error = error;
        Dto = dto;
    }

    /// <summary>The outcome category.</summary>
    public enum ConvertTypeOutcome
    {
        /// <summary>The item id did not resolve to a library item.</summary>
        NotFoundOutcome,

        /// <summary>The request was valid JSON but not a permitted conversion (bad state/type/config).</summary>
        RejectedOutcome,

        /// <summary>The move target is not writable by the Jellyfin service user.</summary>
        PermissionDeniedOutcome,

        /// <summary>
        /// The item still resolves by id but its files are gone (already moved/converted by a prior
        /// request) — a stale/superseded item. Maps to 409 Conflict.
        /// </summary>
        SupersededOutcome,

        /// <summary>Files were moved and a rescan was triggered; the new item id is not yet known.</summary>
        RescanPendingOutcome,
    }

    /// <summary>Gets the outcome category.</summary>
    public ConvertTypeOutcome Outcome { get; }

    /// <summary>Gets the error message for non-success outcomes, or null.</summary>
    public string? Error { get; }

    /// <summary>Gets the success payload for the rescan-pending outcome, or null.</summary>
    public ConvertTypeResultDto? Dto { get; }

    /// <summary>Creates a not-found result.</summary>
    /// <returns>The result.</returns>
    public static ConvertTypeResult NotFound() => new(ConvertTypeOutcome.NotFoundOutcome, null, null);

    /// <summary>Creates a rejected (validation) result.</summary>
    /// <param name="error">The user-facing reason.</param>
    /// <returns>The result.</returns>
    public static ConvertTypeResult Rejected(string error) => new(ConvertTypeOutcome.RejectedOutcome, error, null);

    /// <summary>Creates a permission-denied result.</summary>
    /// <param name="error">The actionable, fix-carrying message.</param>
    /// <returns>The result.</returns>
    public static ConvertTypeResult PermissionDenied(string error) => new(ConvertTypeOutcome.PermissionDeniedOutcome, error, null);

    /// <summary>Creates a superseded (stale-item) result — the item's files are already gone.</summary>
    /// <param name="error">The actionable "already moved, refresh" message.</param>
    /// <returns>The result.</returns>
    public static ConvertTypeResult Superseded(string error) => new(ConvertTypeOutcome.SupersededOutcome, error, null);

    /// <summary>Creates a rescan-pending success result.</summary>
    /// <param name="sourceItemId">The converted (now-deleted) item id.</param>
    /// <param name="targetType">The type converted to ("Movie", "Series", or "Other").</param>
    /// <param name="newRoot">The library root the files were moved into.</param>
    /// <param name="movedPaths">The absolute moved file paths.</param>
    /// <param name="itemDirectory">The absolute item directory the files were moved into (the stable rebind key).</param>
    /// <param name="title">The item title (fallback poll seed only).</param>
    /// <param name="warning">A non-fatal warning (e.g. source-cleanup permission problem), or null. Does NOT change the success outcome.</param>
    /// <returns>The result.</returns>
    public static ConvertTypeResult RescanPending(Guid sourceItemId, string targetType, string newRoot, IReadOnlyList<string> movedPaths, string itemDirectory, string title, string? warning = null)
    {
        // Reliable rebind: poll the deterministic by-PATH endpoint with the item directory (or any moved
        // file path) until it returns the freshly-scanned item. This is robust where a title/type search
        // is not — Jellyfin re-fetches metadata on rescan, so the new item's Name/type can drift from the
        // pre-move title. The old SourceItemId is deleted; do NOT re-use it.
        return new ConvertTypeResult(
            ConvertTypeOutcome.RescanPendingOutcome,
            null,
            new ConvertTypeResultDto
            {
                SourceItemId = sourceItemId.ToString("N", CultureInfo.InvariantCulture),
                TargetType = targetType,
                Status = "RescanPending",
                NewLibraryRoot = newRoot,
                MovedPaths = movedPaths,
                ItemDirectory = itemDirectory,
                Title = title,
                Warning = warning,
                Message = "Files moved and a library rescan was triggered. Resolve the re-typed item "
                    + "RELIABLY by path: poll GET /Jellyfetch/Metadata/Items/ByPath?path="
                    + $"{Uri.EscapeDataString(itemDirectory)} (or any MovedPaths entry) until it returns 200. "
                    + "Do not re-use SourceItemId (it is deleted), and prefer this over a title search "
                    + "(the rescan may rename the item).",
            });
    }
}
