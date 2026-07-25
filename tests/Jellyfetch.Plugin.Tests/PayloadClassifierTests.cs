using System.Collections.Generic;
using System.Linq;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Download.Torrents;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Tests for the Auto-path payload classifier. The important assertions here are the NEGATIVE ones:
/// what the classifier refuses to claim. A confident-but-wrong answer is the failure mode that
/// matters, because it silently mis-files content a human never gets asked about.
/// </summary>
public class PayloadClassifierTests
{
    private const long Mb = 1024 * 1024;
    private const long Gb = 1024 * Mb;

    private static PayloadFile F(string path, long len) => new(path, len);

    private static IReadOnlyList<PayloadFile> Episodes(int count, long size = 700 * Mb, string dir = "/s/Wayside")
        => Enumerable.Range(1, count)
            .Select(i => F($"{dir}/{i:D3} - Episode Title {i}.mp4", size))
            .ToList();

    // ==== CONFIDENT: the payload declares its own KIND ======================

    [Fact]
    public void Scene_markers_are_confident()
    {
        var files = new[]
        {
            F("/s/Show/Show.Name.S01E01.1080p.WEB.mkv", 1 * Gb),
            F("/s/Show/Show.Name.S01E02.1080p.WEB.mkv", 1 * Gb),
        };

        var c = PayloadClassifier.Classify("Show.Name.S01.1080p.WEB", files);

        Assert.Equal(ClassificationStrength.Confident, c.Strength);
        Assert.Equal(MediaCategory.Series, c.ProposedCategory);
        Assert.True(PayloadClassifier.MayActAutomatically(c));
    }

    [Fact]
    public void Explicit_episode_vocabulary_is_confident_even_without_scene_markers()
    {
        // "Episode 3" is KIND evidence: a numbered movie box set does not name its files that way.
        var files = new[]
        {
            F("/s/Doc/Episode 1 - The Beginning.mp4", 600 * Mb),
            F("/s/Doc/Episode 2 - The Middle.mp4", 600 * Mb),
            F("/s/Doc/Episode 3 - The End.mp4", 600 * Mb),
        };

        var c = PayloadClassifier.Classify("Some Documentary Series", files);

        Assert.Equal(ClassificationStrength.Confident, c.Strength);
        Assert.True(PayloadClassifier.MayActAutomatically(c));
        Assert.Contains(c.Evidence, e => e.Contains("Episode", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Season_pack_torrent_name_alone_is_confident()
    {
        var c = PayloadClassifier.Classify(
            "Wayside.School.Complete.Series",
            Episodes(4));

        Assert.Equal(ClassificationStrength.Confident, c.Strength);
    }

    // ==== AMBIGUOUS: bare ordinals — suggestive, never proven ===============

    [Fact]
    public void Bare_ordinals_are_never_confident_no_matter_how_many_files()
    {
        // THE REFUSAL. 24 contiguous, uniformly-sized, one-folder files is as strong as bare
        // numbering ever gets — and it still cannot prove KIND. If this ever returns Confident,
        // a numbered anthology will be silently mis-filed with no human ever asked.
        var c = PayloadClassifier.Classify("Wayside", Episodes(24));

        Assert.Equal(ClassificationStrength.Ambiguous, c.Strength);
        Assert.True(c.SeriesConfidence <= 0.85, "this band must never reach certainty");

        // The uncertainty must reach the human verbatim: the summary names BOTH readings rather
        // than presenting the guess as settled.
        Assert.Contains("series", c.Summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("collection of separate works", c.Summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_wayside_payload_is_confident_enough_to_act_on()
    {
        // The user's actual case: 3 small, uniform, contiguously-numbered files in one folder.
        var c = PayloadClassifier.Classify("Wayside", Episodes(3, 700 * Mb));

        Assert.Equal(ClassificationStrength.Ambiguous, c.Strength);
        Assert.True(
            PayloadClassifier.MayActAutomatically(c),
            $"expected to act on the Wayside shape, confidence was {c.SeriesConfidence}");
        Assert.Equal(MediaCategory.Series, c.ProposedCategory);
    }

    [Fact]
    public void A_feature_length_trilogy_is_NOT_acted_on_automatically()
    {
        // The false positive that matters: 3 contiguously-numbered films in one folder look exactly
        // like a 3-episode season by NUMBERING alone. Size is the only thing separating them, and it
        // is weak — so the right outcome is "don't act, ask", not "confidently movies".
        var files = new[]
        {
            F("/s/Trilogy/001 - The First Film.mkv", 6 * Gb),
            F("/s/Trilogy/002 - The Second Film.mkv", 7 * Gb),
            F("/s/Trilogy/003 - The Third Film.mkv", 6 * Gb),
        };

        var c = PayloadClassifier.Classify("Some Trilogy Collection", files);

        Assert.Equal(ClassificationStrength.Ambiguous, c.Strength);
        Assert.False(
            PayloadClassifier.MayActAutomatically(c),
            $"a feature-length numbered set must fall below the act line, was {c.SeriesConfidence}");
    }

    [Fact]
    public void Wildly_varying_sizes_lower_confidence()
    {
        var uniform = PayloadClassifier.Classify("X", Episodes(5, 700 * Mb));
        var varied = PayloadClassifier.Classify("X", new[]
        {
            F("/s/X/001 - A.mp4", 100 * Mb),
            F("/s/X/002 - B.mp4", 900 * Mb),
            F("/s/X/003 - C.mp4", 150 * Mb),
            F("/s/X/004 - D.mp4", 1200 * Mb),
            F("/s/X/005 - E.mp4", 200 * Mb),
        });

        Assert.True(
            varied.SeriesConfidence < uniform.SeriesConfidence,
            $"varied {varied.SeriesConfidence} should be below uniform {uniform.SeriesConfidence}");
    }

    [Fact]
    public void Gaps_in_the_sequence_lower_confidence()
    {
        var contiguous = PayloadClassifier.Classify("X", Episodes(4));
        var gappy = PayloadClassifier.Classify("X", new[]
        {
            F("/s/X/001 - A.mp4", 700 * Mb),
            F("/s/X/007 - B.mp4", 700 * Mb),
            F("/s/X/019 - C.mp4", 700 * Mb),
            F("/s/X/044 - D.mp4", 700 * Mb),
        });

        Assert.True(gappy.SeriesConfidence < contiguous.SeriesConfidence);
    }

    // ==== NONE: no signal at all ===========================================

    [Fact]
    public void A_single_video_file_has_no_series_signal()
    {
        var c = PayloadClassifier.Classify("Some.Movie.2019.1080p", new[] { F("/s/m/Some.Movie.2019.mkv", 5 * Gb) });

        Assert.Equal(ClassificationStrength.None, c.Strength);
        Assert.False(PayloadClassifier.MayActAutomatically(c));
    }

    [Fact]
    public void Unnumbered_files_have_no_series_signal()
    {
        var c = PayloadClassifier.Classify("Bundle", new[]
        {
            F("/s/b/interview.mp4", 300 * Mb),
            F("/s/b/behind the scenes.mp4", 250 * Mb),
            F("/s/b/trailer.mp4", 80 * Mb),
        });

        Assert.Equal(ClassificationStrength.None, c.Strength);
        Assert.False(PayloadClassifier.MayActAutomatically(c));
    }

    [Fact]
    public void Empty_payload_is_handled()
    {
        var c = PayloadClassifier.Classify("Nothing", System.Array.Empty<PayloadFile>());
        Assert.Equal(ClassificationStrength.None, c.Strength);
    }

    // ==== The evidence is written for a human ==============================

    [Fact]
    public void Summary_states_the_observation_and_asks_the_real_question()
    {
        // Core contract: Summary is rendered VERBATIM and must be the question the user answers.
        // It must describe what we SAW ("3 files numbered 001-003") and name the two readings we
        // genuinely cannot separate — not ask a bare "is this a series?".
        var c = PayloadClassifier.Classify("Wayside", Episodes(3));

        Assert.Contains("001", c.Summary);
        Assert.Contains("003", c.Summary);
        Assert.EndsWith("?", c.Summary);
        Assert.Contains("series", c.Summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("collection", c.Summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evidence_leads_with_the_actual_file_names()
    {
        // The user should recognise their own payload, not read our reasoning.
        var c = PayloadClassifier.Classify("Wayside", Episodes(3));

        Assert.Contains("001 - Episode Title 1.mp4", c.Evidence);
        Assert.Contains("003 - Episode Title 3.mp4", c.Evidence);
    }

    // ==== Conversion to the core's ClassificationAmbiguity contract =========

    [Fact]
    public void Ambiguous_converts_to_an_ambiguity_admission_with_the_right_alternative()
    {
        var c = PayloadClassifier.Classify("Wayside", Episodes(3));
        var a = c.ToAmbiguity();

        Assert.NotNull(a);
        Assert.Equal(AmbiguityReason.OrdinalNumbering, a!.Reason);
        Assert.Equal(c.Summary, a.Summary);
        Assert.Equal(c.SeriesConfidence, a.Confidence);

        // We proposed Series, so the one-tap fix must offer Movie.
        Assert.Equal(new[] { MediaCategory.Movie }, a.Alternatives.ToArray());
    }

    [Fact]
    public void Confident_and_no_signal_admit_nothing()
    {
        // A marker that is always on is a marker nobody reads: a clean scene release is NOT a guess.
        var scene = PayloadClassifier.Classify("Show.Name.S01.1080p", new[]
        {
            F("/s/Show/Show.Name.S01E01.1080p.mkv", 1 * Gb),
            F("/s/Show/Show.Name.S01E02.1080p.mkv", 1 * Gb),
        });
        var none = PayloadClassifier.Classify("Movie", new[] { F("/s/m/Movie.2019.mkv", 5 * Gb) });

        Assert.Null(scene.ToAmbiguity());
        Assert.Null(none.ToAmbiguity());
    }

    [Fact]
    public void Classification_is_deterministic_regardless_of_file_order()
    {
        var forward = Episodes(5);
        var reversed = forward.Reverse().ToList();

        var a = PayloadClassifier.Classify("Wayside", forward);
        var b = PayloadClassifier.Classify("Wayside", reversed);

        Assert.Equal(a.Strength, b.Strength);
        Assert.Equal(a.SeriesConfidence, b.SeriesConfidence);
        Assert.Equal(a.Summary, b.Summary);
    }
}
