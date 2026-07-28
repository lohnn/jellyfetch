using System;
using System.Globalization;
using System.Text;
using Jellyfetch.Plugin.Media;

namespace Jellyfetch.Plugin.Download.WebMedia;

/// <summary>
/// Turns best-known <see cref="MediaMetadata"/> into Jellyfin-conventional
/// library-relative paths, and generates .nfo sidecar bodies. Pure and deterministic
/// (no I/O) so it is unit-testable in isolation and reusable — the torrent engine can
/// feed the same <see cref="MediaMetadata"/> in to get identical placement.
///
/// Conventions (Jellyfin naming docs):
///   Series → {SeriesName}/Season 01/{SeriesName} S01E02.ext          (under series root)
///   Movie  → {Title (Year)}/{Title (Year)}.ext                        (under movie root)
///   Other  → {Title (Year)}/{Title (Year)}.ext                        (under fallback root)
///
/// Used in <c>PreLaidOut</c> mode: the handler materializes files at these relative
/// paths inside the staging dir, and the core placer moves the tree verbatim under the
/// category's configured library root.
/// </summary>
internal sealed class MediaOrganizer
{
    /// <summary>
    /// Reconcile a tool-probe classification with the user's DECLARED category (contract #3, the
    /// declared-category seam) and return the metadata the LAYOUT must be built from.
    ///
    /// <para>WHY THIS EXISTS. Honouring the declaration only at the library-ROOT was proven live to be
    /// half a fix: a declared-Series URL landed in the TV Shows library still shaped like a movie
    /// (<c>Title (Year)/Title (Year).mp4</c> + a <c>&lt;movie&gt;</c> NFO), because this backend returns
    /// <c>PreLaidOut = true</c> and the placer moves that tree VERBATIM (I-125). Jellyfin then ingested
    /// it as a series with exactly one episode. The declaration has to reach the layout, and the layout
    /// is derived entirely from <see cref="MediaMetadata"/> — so the whole fix is: rewrite the metadata
    /// once, here, before <see cref="Plan"/> ever sees it.</para>
    ///
    /// <para>AUTHORITY ORDER. The declaration selects the KIND; the probe supplies the NUMBERS. A
    /// declaration NEVER invents a fact the probe already knew (a real <c>&lt;episode&gt;</c> from
    /// svtplay-dl always wins over any positional fallback), and <see cref="MediaCategory.Auto"/> is the
    /// exact identity function — no declaration means classify precisely as before.</para>
    /// </summary>
    /// <param name="probed">What the tool probe determined (never mutated).</param>
    /// <param name="declared">
    /// The user's declaration as stamped onto <see cref="DownloadItem.Category"/> by the core after
    /// resolve. <see cref="MediaCategory.Auto"/> ⇒ no declaration.
    /// </param>
    /// <param name="groupTitle">
    /// The resolve-time container title (playlist / SVT program name) for a fan-out child, else null.
    /// For a declared-Series playlist this — not the child's own video title — is the series name.
    /// </param>
    /// <param name="resolveOrdinal">
    /// The item's resolve-time position, persisted per item in the handler payload. Used as the episode
    /// number ONLY when the probe supplied none. See the remarks for how much this is worth.
    /// </param>
    /// <returns>Metadata whose <see cref="MediaMetadata.Category"/> is the effective category.</returns>
    /// <remarks>
    /// <para>HOW TRUSTWORTHY IS <paramref name="resolveOrdinal"/>? It depends on the source and the
    /// honest answer is "sometimes not at all":
    /// <list type="bullet">
    /// <item>SVT (svtplay-dl): derived from the episode-page SLUG (<c>4-motet</c> → 4), which is the
    /// real episode number — trustworthy.</item>
    /// <item>YouTube (yt-dlp): the position in the <c>entries</c> array, i.e. the playlist's own
    /// user-reorderable DISPLAY order (live-observed DESCENDING, with a Short at index 0). It is not a
    /// semantic episode number and nothing available to this backend can make it one.</item>
    /// </list>
    /// It is used anyway, for a reason that is about legibility rather than accuracy: it is the only
    /// signal that yields DISTINCT filenames across a fan-out. Numbering every child E01 instead would
    /// render every episode to the SAME path. That does not lose bytes — the placer's collision policy
    /// for media files is <c>UniqueSuffix</c> (verified live: a repeat submission landed as
    /// <c>… S01E01 (1).mp4</c>, the original untouched) — but it produces a season folder of
    /// <c>S01E01.mp4</c>, <c>S01E01 (1).mp4</c>, <c>S01E01 (2).mp4</c> whose NFOs ALL claim episode 1,
    /// which Jellyfin ingests as one episode plus N-1 duplicate versions of it, with the true ordering
    /// unrecoverable from disk. A possibly-misordered but enumerable series beats an unorderable pile.
    /// The ordinal is fixed at resolve and persisted per item, so it is NOT the "sequence number from a
    /// loop index local to one call" pattern that caused this PR's data-loss bug: a retry of one
    /// episode reproduces the same number.</para>
    /// <para>WHAT THIS CANNOT DO. It cannot seed the number from disk (the "next free episode" trick the
    /// ConvertType path uses), because a <c>PreLaidOut</c> backend is root-blind by design — the library
    /// root is resolved by the placer AFTER ExecuteAsync returns. So for a single declared-Series item
    /// with no probe episode number and no ordinal, S01E01 is a floor, not a determination.</para>
    /// </remarks>
    public static MediaMetadata ApplyDeclaration(
        MediaMetadata probed,
        MediaCategory declared,
        string? groupTitle,
        int? resolveOrdinal)
    {
        if (probed == null)
        {
            throw new ArgumentNullException(nameof(probed));
        }

        // No declaration ⇒ the probe's own classification stands. The ONLY thing that may still be
        // rewritten is an episode designator left inside the series NAME (see StripEpisodeDesignator);
        // for everything else — every non-Series item, and every Series whose name is clean, which is
        // effectively all real SVT/YouTube content — this is byte-for-byte the identity function.
        if (declared == MediaCategory.Auto)
        {
            return StripEpisodeDesignator(probed);
        }

        var probedCategory = Normalize(probed.Category);
        if (probedCategory == declared)
        {
            // The user confirmed what we detected; the probe's own richer metadata already fits.
            return StripEpisodeDesignator(probed);
        }

        return declared == MediaCategory.Series
            ? AsDeclaredSeries(probed, groupTitle, resolveOrdinal)
            : AsDeclaredTitled(probed, declared);
    }

    /// <summary>
    /// Removes an <c>SxxEyy</c> episode designator from a Series item's SERIES NAME, and lets it
    /// supply the season/episode the probe did not know.
    ///
    /// <para>A series folder name that still contains <c>S01E01</c> is not a cosmetic defect. Per
    /// I-241 Jellyfin resolves series identity from the FOLDER, never the filename, so the folder is
    /// the one name that cannot be recovered from — and per WI-050 the occupied-slot router buckets
    /// collisions by exactly that folder name. Leaving the token in makes two episodes of one show
    /// derive two different series names, so they land in two one-episode folders and NEVER collide:
    /// the collision feature reads as working while never engaging. That is why this runs on the
    /// no-declaration path too and not only where the declaration overrode the probe.</para>
    ///
    /// <para>Authority is unchanged by this: the designator only ever FILLS values the probe left
    /// null. A real <c>&lt;episode&gt;</c> from svtplay-dl or a yt-dlp <c>episode_number</c> still
    /// wins outright, as it always has.</para>
    /// </summary>
    /// <param name="meta">The metadata to normalize (never mutated).</param>
    /// <returns>The same instance when there is nothing to strip, else a corrected copy.</returns>
    private static MediaMetadata StripEpisodeDesignator(MediaMetadata meta)
    {
        if (Normalize(meta.Category) != MediaCategory.Series)
        {
            return meta;
        }

        // Exactly the expression PlanEpisode uses to pick the folder name, so what is cleaned here is
        // precisely what ends up on disk and what OccupiedSlotRouting groups on (I-125: the router
        // reads the staging-relative path built from this value, so both see one derived name).
        var designator = EpisodeDesignator.Parse(meta.SeriesName ?? meta.Title);
        if (designator?.SeriesName is not { Length: > 0 } cleaned)
        {
            return meta;
        }

        return new MediaMetadata
        {
            Category = meta.Category,
            Title = meta.Title,
            SeriesName = cleaned,
            SeasonNumber = meta.SeasonNumber ?? designator.Season,
            EpisodeNumber = meta.EpisodeNumber ?? designator.Episode,
            Year = meta.Year,
        };
    }

    /// <summary>
    /// Build series-shaped metadata for an item the probe did NOT think was episodic. Every field is
    /// either carried from the probe or derived from a fact we hold; nothing is fabricated except the
    /// S01E01 floor, which exists because a series episode must have SOME number to be filed at all.
    /// </summary>
    private static MediaMetadata AsDeclaredSeries(MediaMetadata probed, string? groupTitle, int? resolveOrdinal)
    {
        // Series-name authority: the probe's own series name (svtplay-dl <showtitle>, åäö intact) →
        // the container title from resolve (the playlist/program name — for a declared-Series playlist
        // this is THE series name, and the child's own title is the episode name) → the item's title,
        // which for a lone video is genuinely all we know and yields a one-episode series named after
        // the video. Plan() supplies "Unknown Series" if even that is blank.
        var seriesName = FirstNonBlank(probed.SeriesName, groupTitle, probed.Title);

        // Whichever of those three won, it may still carry an SxxEyy designator — most reachably when
        // it is probed.Title, because a declared-Series item the probe did NOT think was episodic is
        // exactly the case where the only name we hold is a raw uploader/file title. Split it: the
        // show name is what precedes the designator, the numbering is what the designator states.
        // See EpisodeDesignator for why this rule is narrow and why the torrent parser is not reused.
        var designator = EpisodeDesignator.Parse(seriesName);
        if (designator?.SeriesName is { Length: > 0 } cleaned)
        {
            seriesName = cleaned;
        }

        return new MediaMetadata
        {
            Category = MediaCategory.Series,

            // The episode title stays the item's own title, so the name the user recognizes survives
            // into the NFO even when the NUMBER is only a positional guess.
            Title = probed.Title,
            SeriesName = seriesName,

            // SVT quirk (I-118, docs/api.md): <season> is sometimes the year. Preserved verbatim when
            // the probe had one; only the absent case falls back to season 1.
            //
            // AUTHORITY ORDER, widened by one rung: probe → designator → resolve ordinal → floor. A
            // designator outranks the ordinal because it is a STATED number while the ordinal is a
            // position (live-observed to be YouTube's user-reorderable display order — see the
            // remarks on ApplyDeclaration). It ranks below the probe for the same reason it always
            // did: a real <episode> field beats text scraped from a title.
            //
            // This rung is why the reported defect was worse than it read. The live observation
            // ("S01E01" → season 1, episode 1) looked like the token being parsed for numbering; it
            // was the FLOOR below, which happens to equal S01E01. Nothing here read the token at all,
            // so "Show S03E07" filed as S01E01 — wrong folder AND wrong numbers.
            SeasonNumber = probed.SeasonNumber ?? designator?.Season ?? 1,
            EpisodeNumber = probed.EpisodeNumber ?? designator?.Episode ?? resolveOrdinal ?? 1,
            Year = probed.Year,
        };
    }

    /// <summary>
    /// Build movie/other-shaped metadata for an item the probe thought was an episode — the mirror of
    /// the bug this method's sibling fixes, and just as real: without it a declared-Movie SVT episode
    /// would move a <c>{Series}/Season NN/</c> tree verbatim into the Movies library.
    /// </summary>
    private static MediaMetadata AsDeclaredTitled(MediaMetadata probed, MediaCategory declared)
    {
        // A titled item has no series identity — dropping these also keeps them out of JobDto, so the
        // app does not show "Season 1 Episode 2" for something filed as a movie.
        //
        // Title: an episode title alone is often unidentifiable as a film ("Avsnitt 2"), so when the
        // probe knew a distinct series name we COMPOSE the two known facts ("Show - Avsnitt 2") rather
        // than pick one. Composition is not invention; no third fact is conjured, and the alternative
        // is a folder the user cannot recognize.
        var title = probed.Title;
        if (!string.IsNullOrWhiteSpace(probed.SeriesName) &&
            !string.Equals(probed.SeriesName!.Trim(), title?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            title = string.IsNullOrWhiteSpace(title)
                ? probed.SeriesName!.Trim()
                : probed.SeriesName!.Trim() + " - " + title!.Trim();
        }

        return new MediaMetadata
        {
            Category = declared,
            Title = title ?? string.Empty,
            SeriesName = null,
            SeasonNumber = null,
            EpisodeNumber = null,
            Year = probed.Year,
        };
    }

    private static MediaCategory Normalize(MediaCategory category)
        => category == MediaCategory.Auto ? MediaCategory.Other : category;

    private static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c;
            }
        }

        return null;
    }

    /// <summary>Compute the library-relative layout for an item.</summary>
    public PlacementPlan Plan(MediaMetadata meta)
    {
        if (meta == null)
        {
            throw new ArgumentNullException(nameof(meta));
        }

        var category = meta.Category == MediaCategory.Auto ? MediaCategory.Other : meta.Category;
        return category switch
        {
            MediaCategory.Series => PlanEpisode(meta),
            MediaCategory.Movie => PlanTitled(meta, MediaCategory.Movie),
            _ => PlanTitled(meta, MediaCategory.Other),
        };
    }

    private static PlacementPlan PlanEpisode(MediaMetadata meta)
    {
        var series = FilenameSanitizer.Sanitize(meta.SeriesName ?? meta.Title, "Unknown Series");
        var season = meta.SeasonNumber ?? 1;
        var episode = meta.EpisodeNumber ?? 0;
        var seasonFolder = string.Format(CultureInfo.InvariantCulture, "Season {0:D2}", season);
        var stem = string.Format(CultureInfo.InvariantCulture, "{0} S{1:D2}E{2:D2}", series, season, episode);

        return new PlacementPlan(
            category: MediaCategory.Series,
            relativeDirectory: series + "/" + seasonFolder,
            fileStem: stem,
            tvShowNfoRelativePath: series + "/tvshow.nfo");
    }

    private static PlacementPlan PlanTitled(MediaMetadata meta, MediaCategory category)
    {
        var titled = TitleWithYear(meta.Title, meta.Year);
        return new PlacementPlan(category, relativeDirectory: titled, fileStem: titled, tvShowNfoRelativePath: null);
    }

    private static string TitleWithYear(string? title, int? year)
    {
        var t = FilenameSanitizer.Sanitize(title, "Untitled");
        return year is > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", t, year.Value)
            : t;
    }

    /// <summary>Jellyfin-readable NFO sidecar body: episodedetails for episodes, movie otherwise.</summary>
    public string BuildNfo(MediaMetadata meta)
    {
        if (meta == null)
        {
            throw new ArgumentNullException(nameof(meta));
        }

        return meta.Category == MediaCategory.Series ? BuildEpisodeNfo(meta) : BuildMovieNfo(meta);
    }

    /// <summary>
    /// Build a Jellyfin <c>&lt;episodedetails&gt;</c> NFO body, carrying over the plot/aired fields
    /// svtplay-dl already provided — the episode-shaped twin of <see cref="BuildMovieNfo"/>.
    ///
    /// <para>Needed because svtplay-dl's own probe NFO is reused VERBATIM only when svtplay-dl itself
    /// called the item an episode. When the USER's declaration overrode a Movie/Other probe, that NFO
    /// describes a different kind of thing and carries no (or a contradicting) <c>&lt;episode&gt;</c>,
    /// while the filename we just chose asserts SxxEyy — and Jellyfin's NFO reader outranks the
    /// filename, so shipping the stale NFO would have Jellyfin disagree with the file we named. Emit a
    /// consistent one instead, keeping the free-text metadata verbatim.</para>
    /// </summary>
    /// <param name="meta">Resolved metadata (title, series, season, episode).</param>
    /// <param name="plot">Plot/description carried from the source NFO, or null.</param>
    /// <param name="aired">Aired date string carried verbatim from the source NFO, or null.</param>
    /// <returns>The <c>&lt;episodedetails&gt;</c> NFO XML body.</returns>
    public string BuildEpisodeNfo(MediaMetadata meta, string? plot, string? aired)
    {
        if (meta == null)
        {
            throw new ArgumentNullException(nameof(meta));
        }

        return BuildEpisodeNfoInternal(meta, plot, aired);
    }

    /// <summary>
    /// Build a Jellyfin <c>&lt;movie&gt;</c> NFO body, carrying over any rich fields svtplay-dl
    /// already provided (plot, aired date) so switching a standalone SVT film from svtplay-dl's
    /// <c>&lt;episodedetails&gt;</c> probe NFO to a correctly-rooted <c>&lt;movie&gt;</c> NFO does not
    /// DROP that metadata. Title/year come from the resolved <see cref="MediaMetadata"/>; plot/aired
    /// are passed through VERBATIM from the source NFO (never fabricated, never massaged — I-118).
    /// The aired date is emitted as <c>&lt;premiered&gt;</c> (Jellyfin's movie-release date tag)
    /// with an <c>&lt;aired&gt;</c> alias for readers that prefer it.
    /// </summary>
    /// <param name="meta">Resolved metadata (title, year).</param>
    /// <param name="plot">Plot/description carried from the source NFO, or null.</param>
    /// <param name="aired">Aired/premiere date string carried verbatim from the source NFO, or null.</param>
    /// <returns>The <c>&lt;movie&gt;</c> NFO XML body.</returns>
    public string BuildMovieNfo(MediaMetadata meta, string? plot, string? aired)
    {
        if (meta == null)
        {
            throw new ArgumentNullException(nameof(meta));
        }

        return BuildMovieNfoInternal(meta, plot, aired);
    }

    /// <summary>Series-level tvshow.nfo body (title only — providers fill the rest).</summary>
    public string BuildTvShowNfo(string seriesName)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<tvshow>");
        sb.AppendLine("  <title>" + Xml(seriesName) + "</title>");
        sb.AppendLine("</tvshow>");
        return sb.ToString();
    }

    private static string BuildEpisodeNfo(MediaMetadata meta) => BuildEpisodeNfoInternal(meta, plot: null, aired: null);

    // The XML BODY is rendered by the shared Jellyfetch.Plugin.Media.EpisodeNfoBody so the download
    // path and the library re-ingest path cannot drift (I-139 / W-058 were each fixed in one of the
    // two parallel paths and not the other). The SEMANTICS below stay here because they are this
    // path's own: svtplay-dl's probe always states a kind, so an unknown season/episode is defaulted
    // (1 / 0) and always emitted, whereas the re-ingest path omits both and lets the filename speak.
    // Output is byte-identical to the previous inline builder — MediaOrganizerTests /
    // WebMediaDeclaredCategoryTests assert the element shape.
    private static string BuildEpisodeNfoInternal(MediaMetadata meta, string? plot, string? aired) =>
        EpisodeNfoBody.Build(
            meta.Title,
            meta.SeriesName,
            meta.SeasonNumber ?? 1,
            meta.EpisodeNumber ?? 0,
            plot,
            aired);

    private static string BuildMovieNfo(MediaMetadata meta) => BuildMovieNfoInternal(meta, plot: null, aired: null);

    private static string BuildMovieNfoInternal(MediaMetadata meta, string? plot, string? aired)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<movie>");
        sb.AppendLine("  <title>" + Xml(meta.Title) + "</title>");
        if (meta.Year is > 0)
        {
            sb.AppendLine("  <year>" + meta.Year!.Value.ToString(CultureInfo.InvariantCulture) + "</year>");
        }

        // Carried over verbatim from svtplay-dl's probe NFO when present (do not fabricate).
        if (!string.IsNullOrWhiteSpace(plot))
        {
            sb.AppendLine("  <plot>" + Xml(plot!.Trim()) + "</plot>");
        }

        if (!string.IsNullOrWhiteSpace(aired))
        {
            var a = Xml(aired!.Trim());
            sb.AppendLine("  <premiered>" + a + "</premiered>");
            sb.AppendLine("  <aired>" + a + "</aired>");
        }

        sb.AppendLine("</movie>");
        return sb.ToString();
    }

    private static string Xml(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal)
         .Replace("<", "&lt;", StringComparison.Ordinal)
         .Replace(">", "&gt;", StringComparison.Ordinal)
         .Replace("\"", "&quot;", StringComparison.Ordinal);
}
