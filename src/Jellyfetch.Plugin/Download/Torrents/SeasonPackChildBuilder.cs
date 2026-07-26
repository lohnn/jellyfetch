using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Jellyfetch.Plugin.Download.Torrents;

/// <summary>
/// One episode extracted from a season-pack torrent: the source file on disk, its library-relative
/// destination path, and the per-episode metadata. Pure data — no I/O.
/// </summary>
/// <param name="SourceFile">Absolute path of the episode's video file inside the staging directory.</param>
/// <param name="RelativePath">
/// The library-ROOT-relative destination path (e.g. <c>"The Wire/Season 01/The Wire - S01E01.mkv"</c>).
/// Because a season pack is <c>PreLaidOut = true</c> — the placer moves the staging subtree verbatim
/// under the library root — this is simultaneously the staging-relative layout target AND the
/// library-relative path the manager resolves against <c>PlacementResult.LibraryRootUsed</c> for the
/// post-download child fan-out. One value, two consumers, no drift.
/// </param>
/// <param name="Metadata">Per-episode metadata for the child job (SeriesName / Season / Episode / Title / Year).</param>
/// <param name="EpisodeTitle">
/// The episode's own descriptive name recovered from the source file name, or null when the name
/// carried none (the normal case for scene releases). When set, the caller writes a
/// <c>&lt;episodedetails&gt;</c> sidecar — the ONLY carrier Jellyfin will read a clean title from,
/// since its episode expressions capture nothing but series/season/episode numbers.
/// </param>
public readonly record struct SeasonPackEpisode(
    string SourceFile,
    string RelativePath,
    MediaMetadata Metadata,
    string? EpisodeTitle);

/// <summary>
/// Whether something OUTSIDE the filename established that this content is a series. This is the
/// structural gate that lets <see cref="ParsedRelease.Ordinal"/> be used as an episode number.
///
/// <para>Ordinal-only naming ("001 - Foo.mp4") is irreducibly ambiguous between "episode N of a
/// series" and "item N of a numbered collection" — a numbered movie box set looks identical. No
/// filename heuristic can resolve that, so guessing would trade one silent misfile for another.
/// The split that IS sound: <b>the declaration selects the KIND, the parsed ordinal supplies the
/// NUMBER.</b></para>
///
/// <para>This is an explicit type rather than a bool or a confidence threshold on purpose: a
/// threshold is a magic number that a later cleanup can "simplify" into an implicit promotion,
/// whereas a caller must name <see cref="Declared"/> to opt in. <see cref="Undeclared"/> is the
/// default everywhere, so ordinals are inert unless someone deliberately declares intent.</para>
/// </summary>
public enum SeriesIntent
{
    /// <summary>
    /// Nothing outside the filename says this is a series. Ordinals must NOT be used as episode
    /// numbers; only genuine episodic markers (SxxEyy, 1x02) count. The safe default.
    /// </summary>
    Undeclared,

    /// <summary>
    /// The PAYLOAD's own structure implied a series (see <see cref="PayloadClassifier"/>) and the
    /// caller chose to act on that inference. Ordinals may be used as episode numbers, but the
    /// provenance is a guess, not a statement by the user — callers should surface it as such.
    /// Kept distinct from <see cref="Declared"/> so "we inferred" is never reported as "you said".
    /// </summary>
    Inferred,

    /// <summary>
    /// The user explicitly declared this content is a series (submission <c>Category=Series</c>), so
    /// the "is it a series?" question is already answered and a parsed ordinal may be trusted as the
    /// episode number.
    /// </summary>
    Declared,
}

/// <summary>
/// Pure, deterministic mapping from a parsed season pack + its video files to per-episode
/// <see cref="SeasonPackEpisode"/> specs. Extracted from the torrent handler so the SAME computation
/// drives BOTH (1) the physical file layout (<see cref="SeasonPackEpisode.SourceFile"/> →
/// <see cref="SeasonPackEpisode.RelativePath"/>) and (2) the post-download child fan-out
/// (<see cref="DownloadResult.Children"/>) — they can never disagree because they read one list.
///
/// No I/O, no clock: given the same inputs it always yields the same specs, so it is fully unit-testable
/// without touching a real torrent or filesystem.
/// </summary>
public static class SeasonPackChildBuilder
{
    /// <summary>
    /// Builds one <see cref="SeasonPackEpisode"/> per video file. Series name comes from the pack's
    /// parse; season/episode/title are refined per-file. A file whose episode number can't be pinned
    /// keeps its original file name under the series folder (still grouped, never dropped).
    /// </summary>
    /// <param name="pack">The parsed top-level (torrent-name) release — supplies series name, season, year.</param>
    /// <param name="videoFiles">Absolute paths of the pack's video files (junk already filtered).</param>
    /// <param name="intent">
    /// Whether something outside the filename declared this a series. Defaults to
    /// <see cref="SeriesIntent.Undeclared"/> — ordinals are ignored unless a caller explicitly opts
    /// in with <see cref="SeriesIntent.Declared"/>. Genuine episodic markers (SxxEyy, 1x02) are
    /// honored regardless.
    /// </param>
    /// <returns>
    /// One spec per input file, in a DETERMINISTIC order: by season, then episode number (files with
    /// no pinnable number last), then file name. Deliberately NOT input order — see the sorting note
    /// in the body.
    /// </returns>
    public static IReadOnlyList<SeasonPackEpisode> Build(
        ParsedRelease pack,
        IReadOnlyList<string> videoFiles,
        SeriesIntent intent = SeriesIntent.Undeclared)
    {
        if (videoFiles is null || videoFiles.Count == 0)
        {
            return Array.Empty<SeasonPackEpisode>();
        }

        var seriesName = string.IsNullOrWhiteSpace(pack.Title) ? "Unknown" : pack.Title;
        var seasonFolderName = Sanitize(seriesName);

        // Two files must never resolve to the same destination: that is exactly the shape of the
        // destructive convert-path bug (a colliding target silently overwriting a sibling episode).
        // We track claimed destinations and disambiguate instead of clobbering — no episode can be
        // lost by a numbering mistake.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Claims on the (season, episode) SLOT, kept separate from claims on the destination PATH.
        // They are different guarantees: the path set stops two files landing on one name, the slot
        // set stops two differently-named files asserting one episode. A rename that puts variable
        // text in the stem defeats the path set on its own.
        var claimedSlots = new HashSet<(int Season, int Episode)>();

        // ORDER IS NOT AN INPUT. videoFiles arrives as manager.Files — the TORRENT MANIFEST's order,
        // which is neither alphabetical nor episode order and differs between payloads. A real
        // .torrent caught this: children came out E03, E01, E02 (correct numbers, wrong order), which
        // every hand-written unit fixture had hidden by listing files already in episode order.
        // Sorting the INPUT (not the output) also makes the destination-claim order below
        // deterministic, so identical payloads always produce identical layouts.
        var ordered = videoFiles
            .Select(file =>
            {
                var perFile = ReleaseNameParser.Parse(Path.GetFileNameWithoutExtension(file));

                // Episode number precedence: a genuine episodic marker always wins. A parsed ORDINAL
                // is used ONLY when a series was declared (SeriesIntent.Declared) — the declaration
                // answers "is it a series?", the ordinal answers "which one?". Numbers come from the
                // PARSED value, never from a loop index: index-based numbering is what makes the
                // convert path restart at E01 and overwrite the previous episode.
                var number = perFile.Episodes.Count > 0
                    ? perFile.Episodes[0]
                    : intent != SeriesIntent.Undeclared
                        ? perFile.Ordinal
                        : null;

                return (File: file, Parsed: perFile, Number: number);
            })
            .OrderBy(x => x.Parsed.Season ?? pack.Season ?? 1)
            .ThenBy(x => x.Number ?? int.MaxValue)
            .ThenBy(x => Path.GetFileName(x.File), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var episodes = new List<SeasonPackEpisode>(videoFiles.Count);
        foreach (var (file, perFile, episodeNumber) in ordered)
        {
            var season = perFile.Season ?? pack.Season ?? 1;

            // Prefer a per-file series name only when the file itself parsed confidently as an
            // episode; otherwise fall back to the pack's series name (more reliable single signal).
            var episodeSeries = perFile.Kind == ReleaseKind.Episode
                                && perFile.Confidence >= 0.8
                                && !string.IsNullOrWhiteSpace(perFile.Title)
                ? perFile.Title
                : seriesName;

            // The episode's own descriptive name, when the source name carried one. Null for scene
            // releases, where the text after the marker is quality tags rather than a title.
            var episodeTitle = perFile.EpisodeTitle;

            var ext = Path.GetExtension(file);
            string relativeTarget;

            // SLOT-KEYED CLAIM, not path-keyed. Now that the descriptive name rides in the stem,
            // "S01E01 - Foo.mkv" and "S01E01 - Bar.mkv" are DIFFERENT PATHS claiming the SAME
            // episode — a path-keyed guard sails straight past them. Two files claiming one slot is
            // the ambiguity we refuse to resolve silently, so the loser falls back to its original
            // name and stays visibly unnumbered rather than becoming a second, contradictory E01.
            var slotFree = !episodeNumber.HasValue || claimedSlots.Add((season, episodeNumber.Value));

            if (episodeNumber.HasValue && slotFree)
            {
                // Rename only what Jellyfin REQUIRES. Season/episode must be in the file name; the
                // series name must NOT (it comes from the folder — the filename's seriesname group is
                // redundant), and the descriptive remainder is kept so the name is not destroyed on
                // disk. Without a sidecar Jellyfin shows this stem verbatim as the episode name:
                // ugly but complete, which is the right degradation.
                var stem = episodeTitle is { Length: > 0 }
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "S{0:D2}E{1:D2} - {2}",
                        season,
                        episodeNumber.Value,
                        Sanitize(episodeTitle))
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "S{0:D2}E{1:D2}",
                        season,
                        episodeNumber.Value);

                relativeTarget = Path.Combine(
                    seasonFolderName,
                    string.Format(CultureInfo.InvariantCulture, "Season {0:D2}", season),
                    stem + ext);
            }
            else
            {
                // Either no episode number could be pinned (and no declaration lets us use an
                // ordinal), or the slot was already claimed by an earlier file. Keep the ORIGINAL
                // name under the series folder: we refuse to invent a number, because a wrong number
                // that collides with a sibling is far worse than a file that is merely un-renamed.
                // Visibly unnumbered beats silently misnumbered.
                relativeTarget = Path.Combine(seasonFolderName, Path.GetFileName(file));
            }

            // Ambiguity guard: if this destination is already claimed (duplicate episode numbers, or
            // two same-named files from different payload subfolders), fall back to the original file
            // name, then to a " (n)" suffix. Every input file keeps a distinct destination.
            relativeTarget = Disambiguate(relativeTarget, seasonFolderName, file, claimed);

            var metadata = new MediaMetadata
            {
                Category = MediaCategory.Series,
                SeriesName = seriesName,
                SeasonNumber = episodeNumber.HasValue ? season : pack.Season,
                EpisodeNumber = episodeNumber,
                Year = pack.Year,
                // Title carries the episode's display title: its own name when the release gave us
                // one, otherwise the series name as the best available label (the placer/DTO uses
                // this as the child row's Title). Kept consistent with the single-episode path.
                Title = episodeTitle is { Length: > 0 } ? episodeTitle : episodeSeries,
            };

            // Only advertise a sidecar for a properly numbered episode: an un-renamed fallback file
            // has no reliable slot to assert, and a sidecar asserting the wrong episode is worse
            // than none.
            var sidecarTitle = episodeNumber.HasValue && slotFree ? episodeTitle : null;

            episodes.Add(new SeasonPackEpisode(file, relativeTarget, metadata, sidecarTitle));
        }

        return episodes;
    }

    /// <summary>
    /// Maps episode specs to the <see cref="DownloadChild"/> contract the manager consumes for
    /// post-download fan-out: library-relative path + per-episode metadata, one child per episode.
    /// </summary>
    /// <param name="episodes">The per-episode specs from <see cref="Build"/>.</param>
    /// <returns>The child descriptors, in input order.</returns>
    public static IReadOnlyList<DownloadChild> ToChildren(IReadOnlyList<SeasonPackEpisode> episodes)
        => episodes
            .Select(e => new DownloadChild { RelativePath = e.RelativePath, Metadata = e.Metadata })
            .ToList();

    /// <summary>
    /// Guarantees a unique destination for every input file. Tries the computed target, then the
    /// original file name under the series folder, then a " (n)" suffix — re-checking each candidate
    /// (the same re-checking loop shape the placer uses). Never returns an already-claimed path, so a
    /// numbering collision can never translate into an overwrite.
    /// </summary>
    private static string Disambiguate(
        string preferred,
        string seriesFolder,
        string sourceFile,
        HashSet<string> claimed)
    {
        if (claimed.Add(preferred))
        {
            return preferred;
        }

        var original = Path.Combine(seriesFolder, Path.GetFileName(sourceFile));
        if (claimed.Add(original))
        {
            return original;
        }

        var dir = Path.GetDirectoryName(preferred) ?? seriesFolder;
        var stem = Path.GetFileNameWithoutExtension(preferred);
        var ext = Path.GetExtension(preferred);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(
                dir,
                string.Format(CultureInfo.InvariantCulture, "{0} ({1}){2}", stem, i, ext));
            if (claimed.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Unknown" : cleaned;
    }
}
