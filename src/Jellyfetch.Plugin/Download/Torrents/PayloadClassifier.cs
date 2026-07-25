using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Jellyfetch.Plugin.Download.Torrents;

/// <summary>How strongly the payload itself supports a classification.</summary>
public enum ClassificationStrength
{
    /// <summary>No episodic signal at all — behave as before.</summary>
    None,

    /// <summary>
    /// Suggestive but NOT provable from the payload. A numbered movie box set and a numbered season
    /// are genuinely indistinguishable at this level, so a human should confirm. The confidence
    /// score says how strong the suggestion is; it never turns into proof.
    /// </summary>
    Ambiguous,

    /// <summary>
    /// The payload declares its own episodic KIND (scene markers, or explicit episode vocabulary).
    /// Safe to act on under Auto.
    /// </summary>
    Confident,
}

/// <summary>One video file of a torrent payload, with the size the manifest declares.</summary>
/// <param name="Path">Absolute path of the file.</param>
/// <param name="Length">File length in bytes (from the torrent manifest).</param>
public readonly record struct PayloadFile(string Path, long Length);

/// <summary>
/// The classifier's answer: a proposal plus the evidence behind it. Deliberately NOT a verdict —
/// <see cref="Strength"/> tells the caller whether the payload settled the question or merely
/// suggested an answer.
/// </summary>
/// <param name="Strength">How strongly the payload supports the proposal.</param>
/// <param name="ProposedCategory">The category the evidence points at.</param>
/// <param name="SeriesConfidence">0..1 — how strongly the evidence points at Series.</param>
/// <param name="Summary">One line written for a human to settle at a glance.</param>
/// <param name="Evidence">The individual facts behind the proposal, most important first.</param>
public sealed record PayloadClassification(
    ClassificationStrength Strength,
    MediaCategory ProposedCategory,
    double SeriesConfidence,
    string Summary,
    IReadOnlyList<string> Evidence)
{
    /// <summary>
    /// Converts to the core's <see cref="ClassificationAmbiguity"/> contract — the backend's
    /// admission that it GUESSED. Returns null for <see cref="ClassificationStrength.Confident"/>
    /// and <see cref="ClassificationStrength.None"/>: a clean scene release is not a guess, and a
    /// marker that is always on is a marker nobody reads.
    /// </summary>
    /// <returns>The ambiguity record, or null when nothing was guessed.</returns>
    public ClassificationAmbiguity? ToAmbiguity()
    {
        if (Strength != ClassificationStrength.Ambiguous)
        {
            return null;
        }

        return new ClassificationAmbiguity
        {
            // The payload numbered its files and nothing else established kind.
            Reason = AmbiguityReason.OrdinalNumbering,
            Summary = Summary,
            Evidence = Evidence,

            // What the one-tap fix should offer instead of what we chose. We propose Series, so the
            // alternative a numbered box set would need is Movie.
            Alternatives = ProposedCategory == MediaCategory.Series
                ? new[] { MediaCategory.Movie }
                : new[] { MediaCategory.Series },
            Confidence = SeriesConfidence,
        };
    }
}

/// <summary>
/// Decides what a torrent payload can support about "is this a series?" — the <c>Auto</c> path, where
/// the user declared nothing.
///
/// <para><b>The asymmetry this is built on:</b> a torrent's file list is fixed by its infohash, so it
/// is identical for every peer and cannot be reordered by anyone. That makes ORDER trustworthy. It
/// says nothing about KIND. So sequence evidence is strong and kind evidence is scarce, and the two
/// must not be confused.</para>
///
/// <para><b>What this deliberately refuses to do:</b> treat bare sequential numbering as proof of a
/// series. "001 - Foo.mp4 … 012 - Foo.mp4" is exactly what a numbered season looks like AND exactly
/// what a numbered box set / anthology looks like. There is no tiebreaker in the payload that
/// separates them, so this class never returns <see cref="ClassificationStrength.Confident"/> for
/// bare ordinals no matter how many files there are. It raises or lowers CONFIDENCE using real
/// evidence and leaves the decision visible.</para>
///
/// <para>Pure and deterministic: no I/O, no clock, no media probing (we do not open the files, so
/// duration/codec are deliberately not used — inventing them would be a tiebreaker we cannot back).</para>
/// </summary>
public static class PayloadClassifier
{
    /// <summary>
    /// The ACT/ASK line for the <see cref="ClassificationStrength.Ambiguous"/> band: at or above
    /// this confidence the caller may act on the proposal (and flag it), below it the caller should
    /// leave the payload alone and let a human decide.
    ///
    /// <para>This is a product decision, not a fact about torrents — it is exposed as a named
    /// constant precisely so it can be moved (or replaced by a user setting) without touching the
    /// evidence logic. Nothing in the classifier itself depends on it.</para>
    /// </summary>
    public const double ActOnAmbiguousAtOrAbove = 0.60;

    // A season's episodes are near-identical in length; a box set of different films is not. Used as
    // a modest confidence nudge only — never as a gate.
    private const double UniformSizeMaxSpread = 0.25;

    // Feature-length files are weak evidence AGAINST an episodic reading. Weak, and treated as such:
    // long-form documentaries and film anthologies break it, which is why it only shifts confidence.
    private const long FeatureLengthBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Classifies a payload from its file list. Returns <see cref="ClassificationStrength.None"/> for
    /// anything that shows no episodic structure, leaving existing behaviour untouched.
    /// </summary>
    /// <param name="torrentName">The torrent's own name (often the only series-level signal).</param>
    /// <param name="videoFiles">The payload's video files (junk already filtered).</param>
    /// <returns>The proposal plus its evidence.</returns>
    public static PayloadClassification Classify(string? torrentName, IReadOnlyList<PayloadFile> videoFiles)
    {
        if (videoFiles is null || videoFiles.Count == 0)
        {
            return NoSignal("No video files in the payload.");
        }

        var top = ReleaseNameParser.Parse(torrentName);
        var parsed = videoFiles
            .Select(f => (File: f, Parse: ReleaseNameParser.Parse(Path.GetFileNameWithoutExtension(f.Path))))
            .ToList();

        var sceneEpisodes = parsed.Count(p => p.Parse.Kind == ReleaseKind.Episode);
        var episodeWords = parsed.Count(p => p.Parse.OrdinalKind == OrdinalSource.EpisodeWord);
        var bareOrdinals = parsed
            .Where(p => p.Parse.OrdinalKind == OrdinalSource.BareNumber && p.Parse.Ordinal.HasValue)
            .Select(p => p.Parse.Ordinal!.Value)
            .OrderBy(n => n)
            .ToList();

        var evidence = new List<string>();

        // ---- CONFIDENT: the payload declares its own KIND ---------------------

        if (top.Kind is ReleaseKind.SeasonPack or ReleaseKind.Episode)
        {
            evidence.Add($"The torrent name parses as {(top.Kind == ReleaseKind.SeasonPack ? "a season pack" : "an episode")}.");
            return Confident(evidence, $"Torrent name \"{Trim(torrentName)}\" identifies episodic content.");
        }

        if (sceneEpisodes >= 2)
        {
            evidence.Add($"{sceneEpisodes} of {videoFiles.Count} files carry season/episode markers (S01E02 style).");
            return Confident(evidence, $"{sceneEpisodes} files are named with explicit season/episode numbers.");
        }

        if (episodeWords >= 2)
        {
            // "Episode 3" / "Ep 3" / "Part 3" is vocabulary a numbered box set does not use.
            evidence.Add($"{episodeWords} of {videoFiles.Count} files name themselves \"Episode\"/\"Ep\"/\"Part\" plus a number.");
            return Confident(evidence, $"{episodeWords} files are explicitly labelled as episodes.");
        }

        // ---- AMBIGUOUS: sequence evidence only -------------------------------

        if (videoFiles.Count < 2 || bareOrdinals.Count < 2)
        {
            return NoSignal(videoFiles.Count < 2
                ? "Single video file with no episode markers."
                : "No consistent numbering across the payload's video files.");
        }

        // Every number must be distinct, otherwise it isn't a sequence at all.
        var distinct = bareOrdinals.Distinct().ToList();
        var numbered = distinct.Count;
        var span = distinct[^1] - distinct[0] + 1;
        var contiguous = numbered == span;
        var coverage = span > 0 ? (double)numbered / span : 0;
        var oneFolder = parsed
            .Select(p => Path.GetDirectoryName(p.File.Path) ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == 1;

        var sizes = videoFiles.Select(f => f.Length).Where(l => l > 0).ToList();
        var meanSize = sizes.Count > 0 ? sizes.Average() : 0;
        var uniform = IsUniform(sizes);
        var featureLength = meanSize >= FeatureLengthBytes;

        // Evidence per the core's contract: short CONCRETE observed facts, the file names themselves
        // first, so the user recognises their own payload rather than reading our reasoning. The core
        // truncates at ClassificationAmbiguity.MaxEvidence, so emitting generously is fine.
        evidence.AddRange(parsed
            .OrderBy(p => p.Parse.Ordinal ?? int.MaxValue)
            .Select(p => Path.GetFileName(p.File.Path)));

        evidence.Add(sizes.Count > 0 && uniform
            ? $"All {numbered} files are about {Human(meanSize)} each."
            : sizes.Count > 0
                ? $"File sizes vary (average {Human(meanSize)})."
                : $"{numbered} numbered files.");

        if (!contiguous)
        {
            evidence.Add($"Numbering has gaps: {numbered} files spanning positions {Format(distinct[0])}-{Format(distinct[^1])}.");
        }

        if (featureLength)
        {
            evidence.Add("Each file is feature-length in size, which is more typical of films than episodes.");
        }

        // Confidence: sequence quality is the backbone; size is a nudge. This is a probability, not a
        // proof — the KIND question is genuinely unresolved and the strength below says so.
        var confidence = 0.40;
        confidence += coverage >= 0.99 ? 0.12 : coverage >= 0.8 ? 0.06 : 0.0;
        confidence += oneFolder ? 0.05 : 0.0;
        confidence += uniform ? 0.10 : -0.10;
        confidence += Math.Min(0.15, Math.Max(0, numbered - 2) * 0.03);
        confidence += featureLength ? -0.15 : 0.03;
        confidence = Math.Clamp(confidence, 0.05, 0.85); // never certainty: this band cannot prove kind

        // The Summary is rendered VERBATIM to the user and must be the QUESTION they answer. It states
        // what we observed and names the two readings we genuinely cannot separate — that honesty is
        // the whole point: numbering cannot tell a season from a numbered box set.
        var summary =
            $"{numbered} similarly-named video files numbered {Format(distinct[0])}-{Format(distinct[^1])}"
            + (sizes.Count > 0 && uniform ? $", about {Human(meanSize)} each" : string.Empty)
            + (oneFolder ? ", in one folder" : string.Empty)
            + " — episodes of a series, or a numbered collection of separate works?";

        return new PayloadClassification(
            ClassificationStrength.Ambiguous,
            MediaCategory.Series,
            Math.Round(confidence, 2),
            summary,
            evidence);
    }

    /// <summary>
    /// Whether the caller may act on a classification without asking a human: proven payloads always,
    /// suggestive ones only above the <see cref="ActOnAmbiguousAtOrAbove"/> line.
    /// </summary>
    /// <param name="classification">The classification to judge.</param>
    /// <returns>True when the proposal may be applied automatically.</returns>
    public static bool MayActAutomatically(PayloadClassification classification)
        => classification.Strength == ClassificationStrength.Confident
           || (classification.Strength == ClassificationStrength.Ambiguous
               && classification.SeriesConfidence >= ActOnAmbiguousAtOrAbove);

    private static bool IsUniform(IReadOnlyList<long> sizes)
    {
        if (sizes.Count < 2)
        {
            return false;
        }

        var mean = sizes.Average();
        if (mean <= 0)
        {
            return false;
        }

        // Max relative deviation from the mean — simpler to explain to a human than a std-dev, and
        // it punishes a single wildly different file (a bundled extra) the way a person would.
        var spread = sizes.Max(s => Math.Abs(s - mean)) / mean;
        return spread <= UniformSizeMaxSpread;
    }

    private static PayloadClassification Confident(List<string> evidence, string summary)
        => new(ClassificationStrength.Confident, MediaCategory.Series, 0.95, summary, evidence);

    private static PayloadClassification NoSignal(string why)
        => new(ClassificationStrength.None, MediaCategory.Other, 0.0, why, new[] { why });

    private static string Format(int n) => n.ToString("D3", CultureInfo.InvariantCulture);

    private static string Trim(string? s)
        => string.IsNullOrWhiteSpace(s) ? "(unnamed)" : (s!.Length <= 60 ? s : s[..57] + "...");

    private static string Human(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", bytes, units[i]);
    }
}
