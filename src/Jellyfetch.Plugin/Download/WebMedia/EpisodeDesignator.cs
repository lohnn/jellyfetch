using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfetch.Plugin.Download.WebMedia;

/// <summary>
/// An <c>SxxEyy</c> episode designator recognised inside a web title, together with the series
/// name that is left once it is removed.
/// </summary>
/// <param name="Season">The season number the designator states.</param>
/// <param name="Episode">The (first) episode number the designator states.</param>
/// <param name="SeriesName">
/// The series identity with the designator removed, or null when nothing usable is left.
/// </param>
internal sealed record EpisodeDesignatorMatch(int Season, int Episode, string? SeriesName);

/// <summary>
/// Recognises an <c>SxxEyy</c> episode designator embedded in a WEB title (a yt-dlp
/// <c>title</c>/<c>series</c> field, a playlist name, or an svtplay-dl <c>&lt;showtitle&gt;</c>) and
/// splits it into the series identity plus the numbering it states.
///
/// <para><b>WHY THIS EXISTS.</b> A series folder name must not contain an episode designator. The
/// name this backend derives is not merely cosmetic: it is the key WI-050's occupied-slot router
/// groups on (<see cref="Media.OccupiedSlotRouting.PlanRerouting"/> buckets by the FIRST staging path
/// segment), and per I-241 Jellyfin takes series identity from the FOLDER, not the filename — so a
/// folder carrying <c>S01E01</c> is unrecoverable no matter how correct the file inside it is. Before
/// this type existed, <c>Show S01E01.mp4</c> and <c>Show S01E02.mp4</c> declared as one series
/// derived TWO different series names, landed in two one-episode folders, and therefore never
/// collided — so the occupied-slot router looked like it worked while never engaging at all.</para>
///
/// <para><b>WHY NOT <see cref="Torrents.ReleaseNameParser"/>.</b> It is correct for its own input and
/// wrong for this one; the difference is measured, not assumed (W-113). Running WebMedia's real
/// titles through it: <c>"Sverige! 2024"</c> → Movie titled <c>"Sverige!"</c>, <c>"Kalla fakta
/// 2019"</c> → Movie titled <c>"Kalla fakta"</c>, <c>"Building a PC in 2024 (4K)"</c> →
/// <c>"Building a PC in"</c>, <c>"Blade Runner 2049 Explained"</c> → <c>"Blade Runner"</c>, and
/// <c>"1080p Test Pattern"</c> → the EMPTY string at confidence 0.00. Those failures are not bugs in
/// it — a scene release name really does end at its first quality tag and really does carry its year
/// as a field. A human-authored web title does neither. What transfers cleanly is only the
/// high-precision <c>SxxEyy</c> rule, so only that is mirrored here, and it is mirrored STRICTER
/// (see below). The tag table, the year rule, the ordinal rules and the release-group stripping are
/// deliberately NOT brought across.</para>
///
/// <para><b>Three rules deliberately NOT implemented</b>, each because the measured false-positive
/// rate on web titles exceeds the benefit:</para>
/// <list type="bullet">
///   <item><c>NxNN</c> (<c>1x02</c>): <c>"Toyota 4x4 Off-road"</c>, <c>"3x3 grid"</c>,
///   <c>"2x speed"</c> are ordinary YouTube title text and would all parse as season/episode.</item>
///   <item>A bare <c>Sxx</c> with no episode part: <c>"Samsung Galaxy S24"</c> is a legitimate whole
///   title, and it is trailing, so no positional guard saves it.</item>
///   <item>Episode VOCABULARY (<c>"Episode 5"</c>, <c>"Del 2"</c>, <c>"Avsnitt 3"</c>,
///   <c>"Part 2"</c>): genuinely common in SVT/YouTube titles and genuinely often part of the title
///   (<c>"How to make sourdough - Part 2"</c>, <c>"Season 1 Recap"</c>). This is a real and separate
///   gap — an SVT slug fallback title of <c>"Avsnitt 2"</c> still becomes a series named
///   "Avsnitt 2" — but it needs its own evidence, not this one's.</item>
/// </list>
/// Pure and deterministic (no I/O, invariant culture), so the whole rule is unit-testable.
/// </summary>
internal static class EpisodeDesignator
{
    /// <summary>
    /// <c>S01E02</c>, <c>S1E4</c>, <c>S01 E01</c>, <c>S01.E01</c>, <c>S01E01E02</c>,
    /// <c>S01E01-E02</c>.
    ///
    /// <para>STRICTER than the torrent parser's equivalent in the one way that matters for prose:
    /// the <c>S</c> must not be preceded by an alphanumeric. Without that guard
    /// <c>"Bus1 E20 route"</c> parses as season 1 episode 20 of a series called "Bu" — the exact
    /// "S01E01 is a legitimate substring" hazard W-113 names. The torrent parser can afford the loose
    /// form because its input is dot-delimited scene names; a sentence cannot.</para>
    /// </summary>
    private static readonly Regex Designator = new(
        @"(?<![A-Za-z0-9])S(?<s>\d{1,2})[ ._-]{0,2}E(?<e>\d{1,3})(?![0-9])(?:[ ._-]{0,2}E\d{1,3}(?![0-9]))*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Separator/punctuation left dangling once the designator is cut out.</summary>
    private static readonly char[] EdgeNoise =
    {
        ' ', '\t', '-', '\u2013', '\u2014', '|', ':', '.', '_', ',', '/', '\u00b7',
    };

    /// <summary>
    /// Looks for an episode designator in <paramref name="name"/>.
    /// </summary>
    /// <param name="name">A candidate series name (may be null/blank).</param>
    /// <returns>
    /// The match, or null when the name carries no designator — which is the overwhelmingly common
    /// case for SVT programs and ordinary YouTube titles and must stay a byte-exact no-op.
    /// </returns>
    public static EpisodeDesignatorMatch? Parse(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var m = Designator.Match(name!);
        if (!m.Success
            || !int.TryParse(m.Groups["s"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
            || !int.TryParse(m.Groups["e"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var episode))
        {
            return null;
        }

        // The series identity is the text BEFORE the designator — the text AFTER it is the episode's
        // own name ("MY WEB SERIES S01E03 - The Reckoning"), never part of the show name.
        var head = Tidy(name!.Substring(0, m.Index));
        if (head.Length > 0)
        {
            return new EpisodeDesignatorMatch(season, episode, head);
        }

        // The designator LEADS the title ("S1E4: Deep Dive"). There is no show name in this string at
        // all, so fall back to the remainder — a one-episode series named after the video, which is
        // exactly what a lone declared-Series video already produces today. Better than a folder
        // literally called "S1E4 Deep Dive", which would then have "S01E04" appended to it again.
        var tail = Tidy(name.Substring(m.Index + m.Length));
        return new EpisodeDesignatorMatch(season, episode, tail.Length > 0 ? tail : null);
    }

    /// <summary>
    /// Collapses whitespace and trims the punctuation a removed designator leaves dangling. Unicode
    /// letters (notably å ä ö) are untouched — this only ever REMOVES edge separators.
    /// </summary>
    /// <param name="fragment">The fragment either side of the designator.</param>
    /// <returns>The tidied fragment, possibly empty.</returns>
    private static string Tidy(string fragment)
    {
        var collapsed = Regex.Replace(fragment, @"\s+", " ");
        return collapsed.Trim(EdgeNoise);
    }
}
