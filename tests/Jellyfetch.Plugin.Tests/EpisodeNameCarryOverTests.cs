using System;
using System.Collections.Generic;
using System.IO;
using Jellyfetch.Plugin.Api;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Media;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Proof that a Movie→Series conversion PRESERVES the episode's descriptive name instead of
/// destroying it.
///
/// <para>The bug: <c>LayOutAsSeries</c> renamed <c>"001 - Wayside Story 1.mkv"</c> to
/// <c>"Wayside Converted - S01E01.mkv"</c> and wrote only a series-level <c>tvshow.nfo</c>, so the
/// string "Wayside Story 1" existed nowhere on disk afterwards. It LOOKED survivable only because the
/// verification series happened to match TMDb, which re-supplied episode titles — for the
/// Creative-Commons/archive.org content that motivated the whole fix, nothing supplies them.</para>
///
/// <para>Measured against a live Jellyfin 10.11.11 with every metadata provider disabled, and encoded
/// as the assertions below: Jellyfin takes the SERIES from the folder and the SEASON/EPISODE from the
/// file name, but has NO file-name notion of an episode title (its episode expressions capture only
/// seriesname/seasonnumber/epnumber/endingepnumber) — with no sidecar it displays the whole file-name
/// stem. Hence two carriers: the name lives in the FILE NAME (durable, survives sidecar loss) and in
/// an <c>&lt;episodedetails&gt;</c> SIDECAR (the only thing that yields a clean title).</para>
/// </summary>
public sealed class EpisodeNameCarryOverTests : IDisposable
{
    private readonly string _work;
    private readonly string _seriesRoot;

    public EpisodeNameCarryOverTests()
    {
        _work = Path.Combine(Path.GetTempPath(), "jf-epname-" + Guid.NewGuid().ToString("N"));
        _seriesRoot = Path.Combine(_work, "tvshows");
        Directory.CreateDirectory(_seriesRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_work))
            {
                Directory.Delete(_work, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    // ───────────────────────── What counts as the descriptive part ─────────────────────────

    [Theory]
    // Ordinal-prefixed: the description is everything after the ordinal and its separator.
    [InlineData("001 - Wayside Story 1", "Wayside Story 1")]
    [InlineData("001-Wayside", "Wayside")]
    [InlineData("12. The Reckoning", "The Reckoning")]
    // SxxEyy / cross notation: the redundant series name BEFORE the marker is dropped (Jellyfin reads
    // the series off the folder), the text AFTER it is the description.
    [InlineData("The Show - S02E05 - Real Title", "Real Title")]
    [InlineData("show.s02e11.The.Title", "The.Title")]
    [InlineData("Show 3x04 Title", "Title")]
    // Nothing but an ordinal ⇒ no description at all (must NOT become an empty or dangling name).
    [InlineData("001", null)]
    [InlineData("The Show - S02E05", null)]
    [InlineData("S01E01 - ", null)]
    // No ordinal anywhere ⇒ the whole name is the description.
    [InlineData("Wayside Story 1", "Wayside Story 1")]
    [InlineData("2 Fast 2 Furious", "2 Fast 2 Furious")]
    // A stem that is nothing but a SHORT number is a bare ordinal; a longer one is a real title.
    [InlineData("2012", "2012")]
    [InlineData("", null)]
    public void DescriptiveRemainder_splits_ordinal_from_description(string stem, string? expected)
        => Assert.Equal(expected, EpisodeOrdinal.DescriptiveRemainder(stem));

    [Fact]
    public void A_very_long_description_is_capped_so_the_move_cannot_fail_on_name_length()
    {
        var remainder = EpisodeOrdinal.DescriptiveRemainder("001 - " + new string('x', 400));

        Assert.NotNull(remainder);
        Assert.True(remainder!.Length <= 150, $"expected the description to be capped, got {remainder.Length}");
    }

    // ───────────────────────── The file name carries the name ─────────────────────────

    [Fact]
    public void The_descriptive_name_survives_the_convert_in_the_file_name()
    {
        var src = MakeSource("001 - Wayside Story 1.mkv", "BYTES");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside Converted", null, new List<string> { src });

        // The exact regression: "Wayside Story 1" used to vanish entirely.
        Assert.Equal(Path.Combine(itemDir, "Season 01", "S01E01 - Wayside Story 1.mkv"), moved[0]);
        Assert.Equal("BYTES", File.ReadAllText(moved[0]));
    }

    [Fact]
    public void A_source_with_no_descriptive_part_produces_no_trailing_separator()
    {
        var src = MakeSource("001.mkv", "BYTES");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Bare", null, new List<string> { src });

        Assert.Equal(Path.Combine(itemDir, "Season 01", "S01E01.mkv"), moved[0]);
        Assert.DoesNotContain("S01E01 -", Path.GetFileName(moved[0]), StringComparison.Ordinal);
    }

    [Fact]
    public void A_source_that_is_all_title_and_no_ordinal_keeps_its_title_and_gets_a_number()
    {
        var src = MakeSource("Wayside Story 1.mkv", "BYTES");

        var (moved, _) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { src });

        Assert.EndsWith("S01E01 - Wayside Story 1.mkv", moved[0], StringComparison.Ordinal);
    }

    // ───────────────────────── The sidecar carries the clean title ─────────────────────────

    [Fact]
    public void An_episode_sidecar_carries_the_title_and_the_show_title()
    {
        var src = MakeSource("001 - Wayside Story 1.mkv", "BYTES");

        var (moved, _) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside Converted", null, new List<string> { src });

        var nfo = Path.ChangeExtension(moved[0], ".nfo");
        Assert.True(File.Exists(nfo), "expected a per-episode sidecar next to the placed file");

        var body = File.ReadAllText(nfo);
        Assert.Contains("<episodedetails>", body, StringComparison.Ordinal);
        Assert.Contains("<title>Wayside Story 1</title>", body, StringComparison.Ordinal);
        Assert.Contains("<showtitle>Wayside Converted</showtitle>", body, StringComparison.Ordinal);

        // Numbering is asserted by the FILE NAME alone. A sidecar that also states season/episode is a
        // second, silently-outranking source for a fact the name already carries correctly — exactly
        // the trap the download path hit when a stale NFO contradicted the name beside it.
        Assert.DoesNotContain("<season>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<episode>", body, StringComparison.Ordinal);
    }

    [Fact]
    public void No_description_means_no_sidecar_rather_than_an_empty_titled_one()
    {
        var src = MakeSource("001.mkv", "BYTES");

        var (moved, _) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Bare", null, new List<string> { src });

        // Nothing to preserve ⇒ write nothing, and leave the field open for a provider to fill.
        Assert.False(File.Exists(Path.ChangeExtension(moved[0], ".nfo")));
    }

    [Fact]
    public void The_series_level_tvshow_nfo_is_still_the_only_series_wide_sidecar()
    {
        var src = MakeSource("001 - Pilot.mkv", "BYTES");

        var (_, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", 2007, new List<string> { src });

        Assert.True(File.Exists(Path.Combine(itemDir, "tvshow.nfo")));
        Assert.Single(Directory.GetFiles(itemDir, "*.nfo"));
    }

    // ───────────── Never-overwrite still holds, now across BOTH naming schemes ─────────────

    [Fact]
    public void An_episode_slot_taken_by_an_OLD_format_file_still_refuses_loudly()
    {
        // A library laid out by an earlier build holds "Wayside - S01E01.mkv". The incoming file
        // targets "S01E01 - Something Else.mkv" — a DIFFERENT path claiming the SAME episode. A
        // path-keyed existence check would have filed it happily and left Jellyfin with two rival
        // copies of episode 1; occupancy is therefore keyed on the episode number.
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var occupied = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(occupied, "ALREADY-HERE");

        var src = MakeSource("001 - Something Else.mkv", "INCOMING");

        var ex = Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { src }));

        Assert.Equal(occupied, ex.TargetPath);
        Assert.Equal("ALREADY-HERE", File.ReadAllText(occupied));
        Assert.Equal("INCOMING", File.ReadAllText(src));
        Assert.Single(Directory.GetFiles(seasonDir, "*.mkv"));
    }

    [Fact]
    public void Two_different_descriptions_claiming_one_episode_number_collide_and_move_nothing()
    {
        var a = MakeSource("001 - First Name.mkv", "A");
        var b = MakeSource("001 - Second Name.mkv", "B");

        Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Rival", null, new List<string> { a, b }));

        Assert.False(Directory.Exists(Path.Combine(_seriesRoot, "Rival", "Season 01")));
        Assert.Equal("A", File.ReadAllText(a));
        Assert.Equal("B", File.ReadAllText(b));
    }

    [Fact]
    public void Sequential_converts_still_number_from_disk_while_keeping_their_own_names()
    {
        var first = MakeSource("Alpha Tale.mkv", "A");
        var second = MakeSource("Beta Tale.mkv", "B");

        var (moved1, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Seq", null, new List<string> { first });
        var (moved2, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Seq", null, new List<string> { second });

        Assert.EndsWith("S01E01 - Alpha Tale.mkv", moved1[0], StringComparison.Ordinal);
        Assert.EndsWith("S01E02 - Beta Tale.mkv", moved2[0], StringComparison.Ordinal);
        Assert.Equal("A", File.ReadAllText(moved1[0]));
        Assert.Equal("B", File.ReadAllText(moved2[0]));
    }

    // ───────────────────────── The shared NFO body ─────────────────────────

    [Fact]
    public void EpisodeNfoBody_omits_every_field_it_was_not_given()
    {
        var body = EpisodeNfoBody.Build("Just A Title");

        Assert.Contains("<title>Just A Title</title>", body, StringComparison.Ordinal);
        foreach (var tag in new[] { "<showtitle>", "<season>", "<episode>", "<plot>", "<aired>" })
        {
            Assert.DoesNotContain(tag, body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EpisodeNfoBody_escapes_markup_in_titles()
    {
        var body = EpisodeNfoBody.Build("Tom & Jerry <best>", "A \"Show\"");

        Assert.Contains("<title>Tom &amp; Jerry &lt;best&gt;</title>", body, StringComparison.Ordinal);
        Assert.Contains("<showtitle>A &quot;Show&quot;</showtitle>", body, StringComparison.Ordinal);
    }

    private string MakeSource(string name, string content)
    {
        var dir = Path.Combine(_work, "src");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }
}
