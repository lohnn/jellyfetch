using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfetch.Plugin.Download.Torrents;

/// <summary>
/// The kind of media a release name most plausibly describes.
/// </summary>
public enum ReleaseKind
{
    /// <summary>Could not be determined — caller should fall back to unsorted placement.</summary>
    Unknown,

    /// <summary>Episodic content (has a season/episode designation).</summary>
    Episode,

    /// <summary>A whole season / batch of episodes with no single episode number.</summary>
    SeasonPack,

    /// <summary>A movie (year present, no episode markers).</summary>
    Movie
}

/// <summary>
/// How a <see cref="ParsedRelease.Ordinal"/> was recognised — see
/// <see cref="ParsedRelease.OrdinalKind"/> for why the distinction matters.
/// </summary>
public enum OrdinalSource
{
    /// <summary>No ordinal was found.</summary>
    None,

    /// <summary>Explicit episode vocabulary ("Episode 3", "Ep 3", "Part 3") — evidence of KIND.</summary>
    EpisodeWord,

    /// <summary>A bare sequence number ("001 - Foo") — evidence of ORDER only, never of kind.</summary>
    BareNumber,
}

/// <summary>
/// A structured, best-effort interpretation of a scene/community release name.
/// All fields are guesses; <see cref="Confidence"/> communicates how much to trust them.
/// Low confidence should route to an unsorted/ fallback rather than a wrong library slot.
/// </summary>
public readonly record struct ParsedRelease
{
    /// <summary>Gets the detected kind of media.</summary>
    public ReleaseKind Kind { get; init; }

    /// <summary>Gets the cleaned human title (series name for episodes, movie title for movies).</summary>
    public string Title { get; init; }

    /// <summary>
    /// Gets the EPISODE's own descriptive name — the text that follows the episode marker and
    /// precedes the release-metadata block — or null when the name carries none.
    ///
    /// <para>Null is the common and correct answer for scene releases:
    /// <c>The.Office.US.S03E01.720p.HDTV.x264-GRP</c> has no episode name, only quality tags, and
    /// inventing one from that remainder ("720p HDTV x264 GRP") would be worse than admitting there
    /// is none. But <c>Breaking.Bad.S05E14.Ozymandias.1080p.WEB-DL</c> genuinely does carry one, and
    /// so does the CC convention <c>001 - Wayside Christmas</c>. Telling those apart is the job of
    /// the same tag-boundary table used to clean series titles, which is why it lives here.</para>
    /// </summary>
    public string? EpisodeTitle { get; init; }

    /// <summary>Gets the release year, if one was found.</summary>
    public int? Year { get; init; }

    /// <summary>Gets the season number, for episodic content.</summary>
    public int? Season { get; init; }

    /// <summary>
    /// Gets the episode number(s). A single-episode release has one entry; a multi-episode
    /// file (S01E01E02) has several. Empty for movies and season packs.
    /// </summary>
    public IReadOnlyList<int> Episodes { get; init; }

    /// <summary>
    /// Gets a bare sequence number found in the name (e.g. <c>001</c> in <c>"001 - Foo.mp4"</c>,
    /// <c>3</c> in <c>"Episode 3 - Foo"</c>), or null when none was found.
    ///
    /// <para><b>An ordinal is deliberately NOT an episode claim.</b> Ordinal-only naming is
    /// irreducibly ambiguous between "episode N of a series" and "item N of a numbered collection"
    /// (numbered movie box sets, <c>"007 - ..."</c>). No filename evidence can resolve that, so
    /// setting this field NEVER changes <see cref="Kind"/> (it stays
    /// <see cref="ReleaseKind.Unknown"/>) and NEVER raises <see cref="Confidence"/>. It therefore
    /// cannot promote content to Series on its own — the low confidence keeps it below every trust
    /// gate.</para>
    ///
    /// <para>It becomes an episode number ONLY when a caller supplies
    /// <see cref="SeriesIntent.Declared"/> — i.e. the user (or the target library's collection type)
    /// declared this content is a series. <b>The declaration selects the KIND; the ordinal only
    /// supplies the NUMBER.</b> That gating is structural: this value is inert unless a declaration
    /// is passed in, so it cannot be "tidied up" into an implicit promotion. Consumed by
    /// <see cref="SeasonPackChildBuilder.Build"/>.</para>
    ///
    /// <para>Trustworthy for ORDER, untrustworthy for KIND: a torrent's file list is fixed by its
    /// infohash and identical for every peer, so the sequence the uploader published is stable —
    /// unlike a YouTube playlist position, which is user-reorderable metadata about the content.</para>
    /// </summary>
    public int? Ordinal { get; init; }

    /// <summary>
    /// Gets HOW <see cref="Ordinal"/> was found. This distinction is the difference between
    /// evidence of ORDER and evidence of KIND:
    /// <list type="bullet">
    ///   <item><see cref="OrdinalSource.EpisodeWord"/> — the payload itself used episode vocabulary
    ///   ("Episode 3", "Ep 3", "Part 3"). A numbered movie box set does not name its files that way,
    ///   so this IS kind evidence and can support classifying a payload as a series.</item>
    ///   <item><see cref="OrdinalSource.BareNumber"/> — just a sequence number ("001 - Foo"). This is
    ///   order evidence ONLY. A numbered box set and a numbered season are indistinguishable here.</item>
    /// </list>
    /// </summary>
    public OrdinalSource OrdinalKind { get; init; }

    /// <summary>Gets a 0..1 confidence score. Below ~0.5 should be treated as unsorted.</summary>
    public double Confidence { get; init; }

    /// <summary>Gets the original name this was parsed from.</summary>
    public string Source { get; init; }
}

/// <summary>
/// Parses scene/community torrent release names into structured <see cref="ParsedRelease"/> guesses.
///
/// Design principles:
/// <list type="bullet">
///   <item>Never throw. An unparseable name returns <see cref="ReleaseKind.Unknown"/> with low confidence.</item>
///   <item>Prefer under-claiming to mis-claiming: ambiguous input yields lower confidence so the
///   caller routes it to an unsorted fallback rather than the wrong library folder.</item>
///   <item>Pure and deterministic — no I/O, no clock, no culture surprises (invariant parsing).</item>
/// </list>
/// </summary>
public static class ReleaseNameParser
{
    // Episode patterns, most-specific first. All case-insensitive.
    // S01E02, S01E02E03, S01E02-E03. Extra episodes MUST carry an explicit E (or -E)
    // so we don't swallow the quality tag that follows (e.g. ".1080p").
    private static readonly Regex SxxExx = new(
        @"[._ \-]?S(?<s>\d{1,2})[._ \-]?E(?<e>\d{1,3})(?<extra>(?:[._ \-]?E\d{1,3})*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 1x02, 01x02, 1x02-1x03. Extra episodes must be full NxNN groups.
    private static readonly Regex NxNN = new(
        @"[._ \-](?<s>\d{1,2})x(?<e>\d{1,3})(?<extra>(?:[._ \-]\d{1,2}x\d{1,3})*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Season pack: "S01" / "Season 1" / "Series 1" NOT immediately followed by an episode
    // marker (E\d or x\d). A quality tag or end-of-string after the season number is fine.
    private static readonly Regex SeasonOnly = new(
        @"[._ \-](?:S(?<s>\d{1,2})|Season[._ \-]?(?<s2>\d{1,2})|Series[._ \-]?(?<s3>\d{1,2}))(?![Ee]\d|x\d|\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "Complete" season-pack hint.
    private static readonly Regex CompleteHint = new(
        @"[._ \-]COMPLETE[._ \-]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A 4-digit year 1900..2099, as a delimited token.
    private static readonly Regex Year = new(
        @"(?<![\d])(?<y>(?:19|20)\d{2})(?![\d])", RegexOptions.Compiled);

    // ---- ORDINAL recognition (see ParsedRelease.Ordinal) --------------------
    // These run ONLY in the final Unknown fallback, after every episodic and movie rule has already
    // failed. That placement is deliberate and is what makes the change regression-free: a name that
    // classifies today (scene episode, season pack, movie-with-year) never reaches this code, so no
    // existing classification can be altered by an ordinal.

    // An explicit episode-ish word plus a number: "Episode 3", "Ep. 3", "Part 3", "Pt 3".
    // Preferred over a bare number because the word is stronger evidence of ordering intent.
    private static readonly Regex EpisodeWordOrdinal = new(
        @"\b(?:episodes?|ep|parts?|pt)[._ \-]*(?<n>\d{1,3})(?![\dp])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A bare, delimited 1..3 digit token: "001 - Foo", "01 Foo", "1 - Foo", "Wayside 001".
    // Bounded to 3 digits so a 4-digit year ("2001 - A Space Odyssey", "Blade Runner 2049") can
    // never be read as an ordinal, and the (?![\dp]) guard keeps resolutions ("720p") out.
    private static readonly Regex BareOrdinal = new(
        @"(?<![\w\d])(?<n>\d{1,3})(?![\dp])(?=[._ \-]|$)",
        RegexOptions.Compiled);

    // A trailing scene release-group suffix: "... - GRP" / "... -FLUX". Requires the trailing token to
    // be all-caps or digits so an ordinary hyphenated title survives.
    private static readonly Regex TrailingGroup = new(
        @"^(?<head>.*\S)\s*-\s*(?<grp>[A-Z0-9]{2,})$",
        RegexOptions.Compiled);

    // A leading ordinal we can also strip off the display title ("001 - Foo" => "Foo").
    private static readonly Regex LeadingOrdinalPrefix = new(
        @"^\s*\d{1,3}(?![\dp])\s*[-._ ]+\s*",
        RegexOptions.Compiled);

    // Tokens that mark the end of a title and the start of quality/tags. Everything from the
    // first of these onward is stripped when deriving a clean title.
    private static readonly string[] TagTokens =
    {
        "1080p", "2160p", "720p", "480p", "4k", "uhd", "hdr", "hdr10", "dv", "dolby",
        "web-dl", "webdl", "webrip", "web", "bluray", "blu-ray", "bdrip", "brrip", "dvdrip",
        "hdtv", "pdtv", "hdrip", "remux", "x264", "x265", "h264", "h265", "hevc", "avc",
        "xvid", "divx", "aac", "ac3", "dts", "dd5", "ddp5", "atmos", "flac", "mp3",
        "10bit", "8bit", "proper", "repack", "internal", "limited", "extended", "unrated",
        "multi", "dual", "dubbed", "subbed", "hardsub", "amzn", "nf", "dsnp", "hmax", "hulu",
    };

    private static readonly HashSet<string> TagSet =
        new(TagTokens, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Parse a release name (a directory or file name; extension is ignored if present).
    /// </summary>
    /// <param name="rawName">The release name. Null/empty yields an Unknown low-confidence result.</param>
    /// <returns>A best-effort structured interpretation. Never throws.</returns>
    public static ParsedRelease Parse(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return Unknown(rawName ?? string.Empty);

        var name = StripExtension(rawName.Trim());

        // 1) Try episodic S01E02 / S01E02E03 form.
        var m = SxxExx.Match(name);
        if (m.Success)
            return BuildEpisode(name, m, delimiterIsX: false);

        // 2) Try 1x02 form.
        m = NxNN.Match(name);
        if (m.Success)
            return BuildEpisode(name, m, delimiterIsX: true);

        // 3) Season pack (S01 / Season 1 / Complete) with no episode.
        var sp = SeasonOnly.Match(name);
        bool complete = CompleteHint.IsMatch("." + name + ".");
        if (sp.Success || complete)
        {
            int? season = null;
            if (sp.Success)
            {
                var sVal = sp.Groups["s"].Success ? sp.Groups["s"].Value
                    : sp.Groups["s2"].Success ? sp.Groups["s2"].Value
                    : sp.Groups["s3"].Value;
                if (int.TryParse(sVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sn))
                    season = sn;
            }

            int cutIndex = sp.Success ? sp.Index : FirstTagIndex(name);
            var title = CleanTitle(name, cutIndex);
            var (year, _) = ExtractYear(name, title);

            double conf = 0.6;
            if (season.HasValue) conf += 0.15;
            if (complete) conf += 0.1;
            if (!string.IsNullOrEmpty(title)) conf += 0.05;

            return new ParsedRelease
            {
                Kind = ReleaseKind.SeasonPack,
                Title = title,
                Season = season,
                Year = year,
                Episodes = Array.Empty<int>(),
                Confidence = Math.Min(conf, 0.9),
                Source = rawName,
            };
        }

        // 4) Movie: a year token with no episode markers.
        var ym = Year.Match(name);
        if (ym.Success)
        {
            var year = int.Parse(ym.Groups["y"].Value, CultureInfo.InvariantCulture);
            var title = CleanTitle(name, ym.Index);
            double conf = 0.7;
            if (string.IsNullOrEmpty(title))
            {
                // Year with no leading title text — weak.
                title = CleanTitle(name, FirstTagIndex(name));
                conf = 0.4;
            }

            return new ParsedRelease
            {
                Kind = ReleaseKind.Movie,
                Title = title,
                Year = year,
                Season = null,
                Episodes = Array.Empty<int>(),
                Confidence = Math.Min(conf, 0.9),
                Source = rawName,
            };
        }

        // 5) Nothing recognizable. Return a cleaned title with low confidence so the caller can still
        //    show *something* but routes to unsorted.
        //
        //    Before giving up, look for a bare ORDINAL ("001 - Foo", "Episode 3", "Wayside 004").
        //    This is the CC / archive.org naming convention that carries no scene markers. Note what
        //    does NOT change here: Kind stays Unknown and Confidence stays 0.25 (below the 0.5 trust
        //    gate every caller applies), so an ordinal alone can never make this look like a series.
        //    Only a caller passing SeriesIntent.Declared may turn it into an episode number.
        var tagCut = FirstTagIndex(name);
        var fallbackTitle = CleanTitle(name, tagCut);
        var ordinal = ExtractOrdinal(name, tagCut, out var ordinalSource, out var ordinalEnd);

        // The text after the ordinal is the episode's own name ("001 - Wayside Christmas" =>
        // "Wayside Christmas"). Same extraction as the scene path, so a numbered file whose
        // remainder is only quality tags correctly yields nothing.
        var ordinalEpisodeTitle = ordinal.HasValue ? ExtractEpisodeTitle(name, ordinalEnd, string.Empty) : null;

        if (ordinal.HasValue)
        {
            // "001 - Wayside Christmas" reads better as the episode title "Wayside Christmas".
            var stripped = LeadingOrdinalPrefix.Replace(fallbackTitle, string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(stripped))
            {
                fallbackTitle = stripped;
            }
        }

        return new ParsedRelease
        {
            Kind = ReleaseKind.Unknown,
            Title = fallbackTitle,
            Year = null,
            Season = null,
            Episodes = Array.Empty<int>(),
            Ordinal = ordinal,
            OrdinalKind = ordinalSource,
            EpisodeTitle = ordinalEpisodeTitle,
            Confidence = string.IsNullOrEmpty(fallbackTitle) ? 0.0 : 0.25,
            Source = rawName,
        };
    }

    /// <summary>
    /// Finds a bare sequence number in the portion of the name before the quality/tag block, so
    /// resolution and codec tokens ("1080p", "x264", "DD5.1") can't be mistaken for an ordinal.
    /// Prefers an explicit episode-ish word over a bare number. Returns null when nothing plausible
    /// is present, or when the number is out of the sane 1..999 ordinal range (so "000" is rejected).
    /// </summary>
    /// <param name="name">The extension-stripped release name.</param>
    /// <param name="tagIndex">Index of the first quality/tag token (search stops before it).</param>
    /// <param name="source">How the ordinal was found (episode vocabulary vs a bare number).</param>
    /// <returns>The ordinal, or null.</returns>
    private static int? ExtractOrdinal(string name, int tagIndex, out OrdinalSource source, out int endIndex)
    {
        var limit = tagIndex <= 0 || tagIndex > name.Length ? name.Length : tagIndex;
        var head = name[..limit];
        endIndex = -1;

        source = OrdinalSource.EpisodeWord;
        var m = EpisodeWordOrdinal.Match(head);
        if (!m.Success)
        {
            source = OrdinalSource.BareNumber;
            m = BareOrdinal.Match(head);
        }

        if (m.Success
            && int.TryParse(m.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            && n >= 1
            && n <= 999)
        {
            endIndex = m.Index + m.Length;
            return n;
        }

        source = OrdinalSource.None;
        return null;
    }

    private static ParsedRelease BuildEpisode(string name, Match m, bool delimiterIsX)
    {
        int season = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
        var episodes = new List<int> { int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) };

        // Multi-episode extras: E03, -E03, x03, 03.
        var extra = m.Groups["extra"].Value;
        if (!string.IsNullOrEmpty(extra))
        {
            foreach (Match em in Regex.Matches(extra, @"\d{1,3}"))
            {
                if (int.TryParse(em.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ev))
                    episodes.Add(ev);
            }
        }

        var title = CleanTitle(name, m.Index);
        var (year, _) = ExtractYear(name, title);
        var episodeTitle = ExtractEpisodeTitle(name, m.Index + m.Length, title);

        double conf = 0.85;
        if (!string.IsNullOrEmpty(title)) conf += 0.1;
        if (episodes.Count > 1) conf -= 0.0; // multi-ep is still confident
        conf = Math.Min(conf, 0.98);

        // A title that is empty is suspicious for an episode.
        if (string.IsNullOrEmpty(title)) conf = 0.5;

        return new ParsedRelease
        {
            Kind = ReleaseKind.Episode,
            Title = title,
            EpisodeTitle = episodeTitle,
            Season = season,
            Episodes = episodes,
            Year = year,
            Confidence = conf,
            Source = name,
        };
    }

    /// <summary>
    /// Extracts the descriptive remainder that follows an episode marker, or null when what follows
    /// is release metadata (or nothing). Cuts at the first quality/tag token using the SAME table
    /// that ends a series title, then discards results that are not plausibly a name.
    /// </summary>
    /// <param name="name">The extension-stripped release name.</param>
    /// <param name="afterMarker">Index just past the episode/ordinal marker.</param>
    /// <param name="seriesTitle">The series name, used to reject a remainder that merely repeats it.</param>
    /// <returns>The episode's descriptive name, or null when there isn't one.</returns>
    private static string? ExtractEpisodeTitle(string name, int afterMarker, string seriesTitle)
    {
        if (afterMarker < 0 || afterMarker >= name.Length)
        {
            return null;
        }

        var rest = name[afterMarker..];

        // Stop at the release-metadata block. For a pure scene name this cut lands at index 0 and
        // correctly yields nothing at all.
        var candidate = CleanTitle(rest, FirstTagIndex(rest));
        candidate = StripTrailingReleaseGroup(candidate);

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        // A remainder that is only digits/punctuation is a part number or stray marker, not a name.
        if (!candidate.Any(char.IsLetter))
        {
            return null;
        }

        // "Wayside - 001 - Wayside" tells us nothing the folder doesn't already say.
        if (!string.IsNullOrWhiteSpace(seriesTitle)
            && string.Equals(candidate, seriesTitle, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return candidate;
    }

    /// <summary>
    /// Removes a trailing scene release-group suffix ("-GRP", "-FLUX"). Best-effort and deliberately
    /// conservative: only an ALL-CAPS/digit token after a hyphen qualifies, so a genuine hyphenated
    /// episode name ("Part Two - The Return") is left alone.
    /// </summary>
    private static string StripTrailingReleaseGroup(string candidate)
    {
        var m = TrailingGroup.Match(candidate);
        if (!m.Success)
        {
            return candidate;
        }

        var head = m.Groups["head"].Value.Trim();
        return string.IsNullOrWhiteSpace(head) ? candidate : head;
    }

    // ---- helpers -----------------------------------------------------------

    private static ParsedRelease Unknown(string source) => new()
    {
        Kind = ReleaseKind.Unknown,
        Title = string.Empty,
        Episodes = Array.Empty<int>(),
        Confidence = 0.0,
        Source = source,
    };

    private static string StripExtension(string name)
    {
        // Only strip known media/container extensions so "S01.2160p" isn't mangled.
        var ext = new[] { ".mkv", ".mp4", ".avi", ".mov", ".ts", ".m4v", ".wmv", ".flv" };
        foreach (var e in ext)
        {
            if (name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
                return name[..^e.Length];
        }
        return name;
    }

    /// <summary>Index of the first quality/tag token, or name length if none.</summary>
    private static int FirstTagIndex(string name)
    {
        int best = name.Length;
        foreach (var token in Tokenize(name))
        {
            if (TagSet.Contains(token.value))
            {
                best = Math.Min(best, token.index);
            }
        }
        return best;
    }

    private static (int? year, int index) ExtractYear(string name, string title)
    {
        foreach (Match ym in Year.Matches(name))
        {
            // Ignore a year that is actually part of the title we already kept
            // (e.g. "Blade Runner 2049" — the 2049 is > 2038 but still plausibly a title number).
            var y = int.Parse(ym.Groups["y"].Value, CultureInfo.InvariantCulture);
            // Prefer years that appear after the title text (typical release layout).
            return (y, ym.Index);
        }
        return (null, -1);
    }

    /// <summary>
    /// Build a clean, human-readable title from the portion of the name before <paramref name="cutIndex"/>.
    /// Replaces dots/underscores with spaces, collapses whitespace, trims trailing separators.
    /// </summary>
    private static string CleanTitle(string name, int cutIndex)
    {
        if (cutIndex < 0 || cutIndex > name.Length) cutIndex = name.Length;
        var head = name[..cutIndex];

        // Normalize separators.
        var spaced = head.Replace('.', ' ').Replace('_', ' ');
        // Release group / bracket noise at the end.
        spaced = Regex.Replace(spaced, @"[\[\(\{].*$", " ");
        // Strip a trailing "COMPLETE" season-pack marker that precedes the tag block.
        spaced = Regex.Replace(spaced, @"\bCOMPLETE\b", " ", RegexOptions.IgnoreCase);
        // Collapse dashes used as separators, but keep intra-word hyphens rare — simplest: to space.
        spaced = spaced.Replace(" - ", " ");
        // Collapse whitespace.
        spaced = Regex.Replace(spaced, @"\s+", " ").Trim(' ', '-', '.', '_');

        return spaced;
    }

    private static IEnumerable<(string value, int index)> Tokenize(string name)
    {
        foreach (Match tok in Regex.Matches(name, @"[A-Za-z0-9]+"))
            yield return (tok.Value, tok.Index);
    }
}
