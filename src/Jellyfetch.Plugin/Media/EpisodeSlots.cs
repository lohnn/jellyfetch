using System;
using System.Collections.Generic;
using System.IO;

namespace Jellyfetch.Plugin.Media;

/// <summary>
/// The single place that answers "does a file already claim episode N in this season folder?".
///
/// <para><b>Why occupancy is keyed on the SLOT, not on a path.</b> A guard that asks
/// <c>File.Exists(target)</c> is defeated the moment two differently-named files can encode the same
/// <c>(season, episode)</c> identity — and in this repo three different naming conventions coexist in
/// real libraries: <c>Wayside - S01E01.mkv</c> (older build), <c>S01E01 - Pull My Pigtail.mkv</c>
/// (newer build, after the episode-name carry-over), and any second encode of the same episode. All
/// three are different paths making the SAME claim, so a path-keyed check reports "free" and files
/// them side by side. Measured on Jellyfin 10.11.11 with metadata providers disabled: two files
/// claiming one episode produce TWO Episode items, each with one MediaSource — Jellyfin does not
/// merge them into one item with two versions. The result is duplicate rows with unrecoverable
/// ordering, which is the user-visible bug this type exists to prevent.</para>
///
/// <para><b>Why a neutral namespace.</b> Three paths need this answer: the download placer
/// (<c>Download/NaiveMediaPlacer</c>), the library re-ingest / type-conversion layout
/// (<c>Api/TypeConversionLayout</c> via <c>LibraryMetadataService</c>), and the season-pack child
/// builder (<c>Download/Torrents/SeasonPackChildBuilder</c>). Two bugs in this repo already came from
/// fixing something in ONE of several parallel paths and not the others (I-139's write-if-absent
/// sidecar, W-058's collision policy), so the rule that judges occupancy lives in exactly one place
/// and every path calls it rather than re-deriving it.</para>
///
/// <para>Occupancy is judged from the files ACTUALLY PRESENT on disk, parsed for the number they
/// state — never from a path-existence test, and never from a counter local to one call. Disk is the
/// authority precisely because it outlives any single operation: the download path and the move path
/// are invoked independently and repeatedly, and a per-call index cannot see what the other did
/// (I-230).</para>
/// </summary>
public static class EpisodeSlots
{
    /// <summary>
    /// Extensions that count as a PAYLOAD claim on an episode slot. Sidecars (.nfo, .srt) name the
    /// episode too, but they are companions to a media file rather than claimants of the slot —
    /// treating them as occupants would make a subtitle block the episode it belongs to.
    /// </summary>
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".flv", ".webm", ".ts", ".m2ts", ".mpg", ".mpeg", ".vob",
    };

    /// <summary>
    /// Whether a path names a media PAYLOAD file (as opposed to a sidecar or anything else).
    ///
    /// <para>Exposed so that every question of the form "is there still real media here?" reads ONE
    /// list. Three call sites in <c>Api/LibraryMetadataService</c> — next-free-episode seeding and the
    /// two ghost-folder-cleanup guards — used to carry a private duplicate of this set. The lists were
    /// identical, which is precisely the hazard: a divergence would make "the slot is free" and "the
    /// folder still holds media" disagree about the same file, and nothing would fail loudly. One
    /// list, every consumer.</para>
    /// </summary>
    /// <param name="path">A file path or name.</param>
    /// <returns>True when the extension marks it as media payload.</returns>
    public static bool IsMediaFile(string? path)
        => !string.IsNullOrEmpty(path) && MediaExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Returns the media file in <paramref name="seasonDir"/> that already claims
    /// <paramref name="episode"/>, or <c>null</c> when the slot is free.
    /// </summary>
    /// <param name="seasonDir">The destination season directory. A missing directory is "free".</param>
    /// <param name="episode">The episode number to test.</param>
    /// <returns>The occupying file's path, or null.</returns>
    public static string? FindHolder(string seasonDir, int episode)
    {
        if (string.IsNullOrWhiteSpace(seasonDir) || !Directory.Exists(seasonDir))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(seasonDir))
        {
            if (!MediaExtensions.Contains(Path.GetExtension(file)))
            {
                continue;
            }

            if (TryReadEpisodeNumber(Path.GetFileNameWithoutExtension(file), out var existing) &&
                existing == episode)
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the episode number a file name states.
    ///
    /// <para>This delegates to <c>Api.EpisodeOrdinal</c> rather than matching <c>SxxEyy</c> itself, and
    /// that is load-bearing: the move path already judged occupancy with that parser, which recognises
    /// <c>S01E02</c>, cross notation (<c>1x02</c>) AND bare leading ordinals (<c>001 - Foo.mkv</c> —
    /// the archive.org/CC shape that started this whole bug family). A fresh purpose-built
    /// <c>SxxEyy</c>-only regex here would have looked correct while silently failing to see ordinal
    /// libraries — writing a narrower rule for a second consumer and quietly breaking a case the
    /// shared one handled is exactly the trap I-242 names. One parser, both paths.</para>
    ///
    /// <para>LAYERING WART, stated rather than hidden: <c>EpisodeOrdinal</c> lives inside
    /// <c>Api/LibraryMetadataService.cs</c>, so this neutral type reaches "upward" into Api. It is
    /// internal to the same assembly so this compiles and cannot leak, but the type belongs beside
    /// this one in <c>Media/</c>. Moving it is a rename in a file owned by jellyfin-plugin, so it is
    /// published to them as a suggestion rather than taken unilaterally.</para>
    /// </summary>
    /// <param name="fileNameWithoutExtension">The name to inspect.</param>
    /// <param name="episode">The parsed episode number, valid only when this returns true.</param>
    /// <returns>True when the name states an episode number.</returns>
    public static bool TryReadEpisodeNumber(string? fileNameWithoutExtension, out int episode)
        => Api.EpisodeOrdinal.TryParse(fileNameWithoutExtension, out _, out episode);
}
