using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Download.WebMedia;
using Jellyfetch.Plugin.Media;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// The <c>SxxEyy</c>-in-the-series-name defect and its WI-050 consequence.
///
/// <para>THE BUG. Nothing in <c>Download/WebMedia/</c> read an episode designator at all. A
/// declared-Series item whose only name was a raw title (yt-dlp's generic extractor gives the file
/// stem; a YouTube uploader gives whatever they typed) had that whole string used as the SERIES name,
/// designator included — and the layout then appended a SECOND designator to it.</para>
///
/// <para>THE REPORT UNDERSTATED IT. The live observation was <c>"Grendlow Vashkirk Chronicle
/// S01E01"</c> → SeriesName with the token, season 1, episode 1, and read as "the token is parsed for
/// numbering and left in the name". The numbers were the S01E01 FLOOR
/// (<c>probed.SeasonNumber ?? 1</c>, <c>probed.EpisodeNumber ?? ordinal ?? 1</c>), which happens to
/// equal the probe file's own numbering. <see cref="Numbering_came_from_the_floor_not_the_token"/>
/// pins the case that separates the two: <c>S03E07</c>, where the floor is visibly wrong.</para>
///
/// <para>WHY IT IS A SEVERITY. Per I-241 Jellyfin takes series identity from the FOLDER, not the
/// filename, and WI-050's occupied-slot router buckets by that same folder name. Two episodes of one
/// show therefore derived two different series names, landed in two one-episode folders, and never
/// collided — the router could not engage.
/// <see cref="Two_episodes_of_one_show_now_share_a_folder_so_WI050_can_engage"/> measures that
/// directly, before and after, against a real directory.</para>
/// </summary>
public sealed class EpisodeDesignatorTests : IDisposable
{
    private static readonly MediaOrganizer Organizer = new();

    private readonly string _root;

    public EpisodeDesignatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jf-desig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ── The pure rule: what it MUST recognise ──

    [Theory]
    [InlineData("Grendlow Vashkirk Chronicle S01E01", "Grendlow Vashkirk Chronicle", 1, 1)]
    [InlineData("Grendlow Vashkirk Chronicle S03E07", "Grendlow Vashkirk Chronicle", 3, 7)]
    [InlineData("MY WEB SERIES S01E03 - The Reckoning", "MY WEB SERIES", 1, 3)]
    // Everything after the designator is discarded as episode-side text — including a stray extension
    // that survived into a generic-extractor title.
    [InlineData("Show.S02E10.mp4", "Show", 2, 10)]
    [InlineData("Show - S01 E05 - Thing", "Show", 1, 5)]
    [InlineData("Show S01.E05", "Show", 1, 5)]
    [InlineData("Show s1e4", "Show", 1, 4)]
    // Multi-episode files: the whole run is removed, the FIRST number is the slot.
    [InlineData("Show S01E01E02", "Show", 1, 1)]
    [InlineData("Show S01E01-E02 Double Bill", "Show", 1, 1)]
    // Swedish identity survives byte-exact — the point of FilenameSanitizer is not undone here.
    [InlineData("Så mycket bättre S03E04", "Så mycket bättre", 3, 4)]
    [InlineData("En oväntad förmögenhet S02E06 — Finalen", "En oväntad förmögenhet", 2, 6)]
    // A designator that LEADS the title leaves no show name; the remainder is the honest fallback.
    [InlineData("S1E4: Deep Dive", "Deep Dive", 1, 4)]
    public void Recognises_a_designator_and_returns_the_name_without_it(
        string input, string expectedName, int expectedSeason, int expectedEpisode)
    {
        var m = EpisodeDesignator.Parse(input);

        Assert.NotNull(m);
        Assert.Equal(expectedName, m!.SeriesName);
        Assert.Equal(expectedSeason, m.Season);
        Assert.Equal(expectedEpisode, m.Episode);
    }

    // ── The pure rule: what it MUST NOT touch (W-113) ──
    //
    // Every string below was run through Torrents/ReleaseNameParser first, and the ones marked
    // [ReleaseNameParser] are cases where reusing it wholesale would have MANGLED a legitimate web
    // title. That measurement is the evidence for mirroring only the SxxEyy rule and leaving the tag
    // table, the year rule and the ordinal rules on the torrent side of the fence.

    [Theory]
    // Ordinary SVT program names.
    [InlineData("En oväntad förmögenhet")]
    [InlineData("Historien om Sverige")]
    [InlineData("Uppdrag granskning")]
    [InlineData("Go'kväll")]
    [InlineData("Bäst i test")]
    // [ReleaseNameParser] → Movie titled "Sverige!" / "Kalla fakta": a trailing year is part of these.
    [InlineData("Sverige! 2024")]
    [InlineData("Kalla fakta 2019")]
    // [ReleaseNameParser] → ordinal 85.
    [InlineData("Sommaren -85")]
    // [ReleaseNameParser] → the EMPTY title at confidence 0.00; the tag table eats a real title.
    [InlineData("1080p Test Pattern")]
    // [ReleaseNameParser] → "Blade Runner" (year 2049) / "Building a PC in" (year 2024).
    [InlineData("Blade Runner 2049 Explained")]
    [InlineData("Building a PC in 2024 (4K)")]
    // Episode VOCABULARY is deliberately out of scope: these are titles, not designators.
    [InlineData("How to make sourdough - Part 2")]
    [InlineData("Season 1 Recap")]
    [InlineData("Del 3 av 8")]
    [InlineData("Avsnitt 2")]
    [InlineData("The Show | Episode 5 | Something Happens")]
    // NxNN is deliberately out of scope: these would all parse as season x episode.
    [InlineData("Toyota 4x4 Off-road")]
    [InlineData("Solving the 3x3 in 10 seconds")]
    [InlineData("Rendering at 1920x1080")]
    // A bare Sxx is deliberately out of scope: this is a whole, legitimate, TRAILING title.
    [InlineData("Samsung Galaxy S24")]
    [InlineData("Galaxy S24 Ultra review")]
    // THE substring hazard W-113 names: without the "not preceded by an alphanumeric" guard this
    // reads as season 1 episode 20 of a series called "Bu". The torrent parser DOES read it that way;
    // it can afford to, because its input is dot-delimited scene names rather than prose.
    [InlineData("Bus1 E20 route")]
    [InlineData("Kurs1 Elev4")]
    [InlineData("Podcast #147: The One About Rust")]
    public void Leaves_a_title_that_carries_no_designator_completely_alone(string input)
    {
        Assert.Null(EpisodeDesignator.Parse(input));
    }

    [Fact]
    public void The_substring_guard_is_the_documented_difference_from_the_torrent_parser()
    {
        // Same input, two parsers, two answers — recorded so the divergence reads as a decision.
        var torrent = Jellyfetch.Plugin.Download.Torrents.ReleaseNameParser.Parse("Bus1 E20 route");
        Assert.Equal(Jellyfetch.Plugin.Download.Torrents.ReleaseKind.Episode, torrent.Kind);
        Assert.Equal("Bu", torrent.Title);

        Assert.Null(EpisodeDesignator.Parse("Bus1 E20 route"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Null_and_blank_are_not_a_designator(string? input)
    {
        Assert.Null(EpisodeDesignator.Parse(input));
    }

    [Fact]
    public void A_name_that_is_ONLY_a_designator_yields_numbers_but_no_name()
    {
        // Nothing is left to call the show. Numbers are still usable; the caller keeps whatever name
        // it had rather than being handed an empty one.
        var m = EpisodeDesignator.Parse("S04E11");

        Assert.NotNull(m);
        Assert.Equal(4, m!.Season);
        Assert.Equal(11, m.Episode);
        Assert.Null(m.SeriesName);
    }

    // ── Cardinality 1 (I-135): a single declared-Series item ──

    [Fact]
    public void Numbering_came_from_the_floor_not_the_token()
    {
        // The case the live probe could not distinguish. Before: SeriesName kept the token and the
        // numbers were the 1/1 floor, so S03E07 filed as S01E01 — wrong folder AND wrong slot.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Other,
            Title = "Grendlow Vashkirk Chronicle S03E07",
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, groupTitle: null, resolveOrdinal: null);

        Assert.Equal("Grendlow Vashkirk Chronicle", meta.SeriesName);
        Assert.Equal(3, meta.SeasonNumber);
        Assert.Equal(7, meta.EpisodeNumber);

        var plan = Organizer.Plan(meta);
        Assert.Equal(
            "Grendlow Vashkirk Chronicle/Season 03/Grendlow Vashkirk Chronicle S03E07.mp4",
            plan.VideoRelativePath(".mp4"));
    }

    [Fact]
    public void The_reported_run_no_longer_doubles_the_token()
    {
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Other,
            Title = "Grendlow Vashkirk Chronicle S01E01",
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, groupTitle: null, resolveOrdinal: null);
        var plan = Organizer.Plan(meta);

        // Was: "Grendlow Vashkirk Chronicle S01E01/Season 01/Grendlow Vashkirk Chronicle S01E01 S01E01.mp4"
        Assert.Equal(
            "Grendlow Vashkirk Chronicle/Season 01/Grendlow Vashkirk Chronicle S01E01.mp4",
            plan.VideoRelativePath(".mp4"));
        Assert.Equal("Grendlow Vashkirk Chronicle/tvshow.nfo", plan.TvShowNfoRelativePath);
    }

    // ── Authority order: the designator FILLS, it never overrules ──

    [Fact]
    public void A_real_probe_episode_number_still_outranks_the_designator()
    {
        // svtplay-dl's <episode> is a stated fact from the service; a title is scraped text.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Other,
            Title = "Min Serie S09E09",
            SeasonNumber = 2,
            EpisodeNumber = 4,
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, resolveOrdinal: 77);

        Assert.Equal("Min Serie", meta.SeriesName);
        Assert.Equal(2, meta.SeasonNumber);
        Assert.Equal(4, meta.EpisodeNumber);
    }

    [Fact]
    public void The_designator_outranks_the_positional_resolve_ordinal()
    {
        // The ordinal is a POSITION (live-observed as YouTube's user-reorderable display order); the
        // designator is a STATED number. Stated beats positional.
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "Min Serie S02E05" };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, resolveOrdinal: 1);

        Assert.Equal(2, meta.SeasonNumber);
        Assert.Equal(5, meta.EpisodeNumber);
    }

    [Fact]
    public void With_no_designator_the_ordinal_and_the_floor_are_untouched()
    {
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "Ett vanligt avsnitt" };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, resolveOrdinal: 3);

        Assert.Equal("Ett vanligt avsnitt", meta.SeriesName);
        Assert.Equal(1, meta.SeasonNumber);
        Assert.Equal(3, meta.EpisodeNumber);
    }

    // ── The no-declaration path: the probe's own Series classification is cleaned too ──

    [Fact]
    public void An_auto_classified_series_whose_probe_name_carries_a_token_is_cleaned()
    {
        // Reachable without any declaration: a yt-dlp extractor that echoes the video title into
        // `series`, or an svtplay-dl NFO with no <showtitle> so PlanEpisode falls back to <title>.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series,
            Title = "Kapitel Ett S01E01",
            SeriesName = null,
            EpisodeNumber = 1,
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Auto, null, null);

        Assert.Equal("Kapitel Ett", meta.SeriesName);
        Assert.Equal(1, meta.EpisodeNumber);
        Assert.Equal("Kapitel Ett/Season 01/Kapitel Ett S01E01.mp4", Organizer.Plan(meta).VideoRelativePath(".mp4"));
    }

    [Fact]
    public void Auto_is_still_the_identity_INSTANCE_when_there_is_nothing_to_strip()
    {
        // The overwhelmingly common path must stay a literal no-op, not a defensive copy.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series,
            Title = "Motet",
            SeriesName = "En oväntad förmögenhet",
            SeasonNumber = 1,
            EpisodeNumber = 4,
        };

        Assert.Same(probed, MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Auto, "grp", 9));
        Assert.Same(probed, MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "grp", 9));
    }

    // ── I-237 / I-139: the sidecars must not assert the name the folder no longer uses ──

    [Fact]
    public void The_nfo_sidecars_agree_with_the_cleaned_folder()
    {
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Other,
            Title = "Grendlow Vashkirk Chronicle S02E03",
        };
        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, null);

        // tvshow.nfo is the series-level artifact keyed by the derived folder (I-139) — a stale name
        // here would out-assert a correct folder (I-237).
        var tvshow = Organizer.BuildTvShowNfo(meta.SeriesName!);
        Assert.Contains("<title>Grendlow Vashkirk Chronicle</title>", tvshow, StringComparison.Ordinal);
        Assert.DoesNotContain("S02E03", tvshow, StringComparison.Ordinal);

        // The episode sidecar's <showtitle> is the identity claim; it must match the folder. Its
        // <title> is the episode's DISPLAY name and deliberately keeps the raw title — inventing an
        // episode name out of the remainder is a separate heuristic with its own failure modes.
        var episodeNfo = Organizer.BuildEpisodeNfo(meta, plot: null, aired: null);
        Assert.Contains("<showtitle>Grendlow Vashkirk Chronicle</showtitle>", episodeNfo, StringComparison.Ordinal);
        Assert.Contains("<season>2</season>", episodeNfo, StringComparison.Ordinal);
        Assert.Contains("<episode>3</episode>", episodeNfo, StringComparison.Ordinal);
    }

    // ── Cardinality 2 (I-135): fan-out children, and the group parent ──

    [Fact]
    public void Fanout_children_with_tokenised_titles_converge_on_ONE_series_folder()
    {
        // The playlist/SVT case. Each child probes itself and gets its own raw title; before the fix
        // three children produced THREE one-episode series. This is the cardinality I-135 warns a
        // single-item verification does not cover.
        var childTitles = new[] { "Chronicle S01E01", "Chronicle S01E02", "Chronicle S01E03" };
        var relatives = new List<string>();

        for (var i = 0; i < childTitles.Length; i++)
        {
            var probed = new MediaMetadata { Category = MediaCategory.Other, Title = childTitles[i] };
            var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, groupTitle: null, resolveOrdinal: i + 1);
            relatives.Add(Organizer.Plan(meta).VideoRelativePath(".mp4"));
        }

        Assert.Equal(
            new[]
            {
                "Chronicle/Season 01/Chronicle S01E01.mp4",
                "Chronicle/Season 01/Chronicle S01E02.mp4",
                "Chronicle/Season 01/Chronicle S01E03.mp4",
            },
            relatives);
        Assert.Single(relatives.Select(r => r.Split('/')[0]).Distinct());
    }

    [Fact]
    public void A_group_title_that_carries_a_token_is_cleaned_for_the_children_too()
    {
        // The group parent's own Title is display text and stays whatever the playlist is really
        // called; what must be clean is the SERIES NAME the children derive from it.
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "Avsnitt 2" };

        var meta = MediaOrganizer.ApplyDeclaration(
            probed, MediaCategory.Series, groupTitle: "Chronicle S01E01", resolveOrdinal: 2);

        Assert.Equal("Chronicle", meta.SeriesName);
        Assert.Equal("Avsnitt 2", meta.Title);
    }

    // ── The WI-050 invariant (W-106): the router keys on this name ──

    [Fact]
    public void Two_episodes_of_one_show_now_share_a_folder_so_WI050_can_engage()
    {
        // BEFORE (reproduced from the old derivation): the series name was the raw title, so two
        // episodes of one show produced two DIFFERENT first path segments.
        var before = new[] { "Chronicle S01E01", "Chronicle S01E02" }
            .Select(t => Organizer.Plan(new MediaMetadata
            {
                Category = MediaCategory.Series,
                Title = t,
                SeriesName = t,        // <- what FirstNonBlank used to hand through unchanged
                SeasonNumber = 1,
                EpisodeNumber = 1,     // <- the floor, identical for both
            }).VideoRelativePath(".mp4"))
            .ToArray();

        Assert.Equal(2, before.Select(p => p.Split('/')[0]).Distinct().Count());

        // Neither can ever see the other: they are in different series folders. The router is handed
        // an already-populated root and still finds nothing to route.
        var seriesRoot = Path.Combine(_root, "Shows");
        Directory.CreateDirectory(Path.Combine(seriesRoot, "Chronicle S01E01", "Season 01"));
        File.WriteAllText(
            Path.Combine(seriesRoot, "Chronicle S01E01", "Season 01", "Chronicle S01E01 S01E01.mp4"), "incumbent");
        Assert.Empty(OccupiedSlotRouting.PlanRerouting(seriesRoot, new[] { before[1] }));

        // AFTER: both derive "Chronicle", and their episode numbers come from the designator, so
        // episode 2 correctly JOINS the show instead of founding a second one — and is not rerouted,
        // because slot 2 is free.
        var after = new[] { "Chronicle S01E01", "Chronicle S01E02" }
            .Select(t => Organizer.Plan(
                MediaOrganizer.ApplyDeclaration(
                    new MediaMetadata { Category = MediaCategory.Other, Title = t },
                    MediaCategory.Series, null, null)).VideoRelativePath(".mp4"))
            .ToArray();

        Assert.Single(after.Select(p => p.Split('/')[0]).Distinct());

        var cleanRoot = Path.Combine(_root, "Shows2");
        Directory.CreateDirectory(Path.Combine(cleanRoot, "Chronicle", "Season 01"));
        File.WriteAllText(Path.Combine(cleanRoot, "Chronicle", "Season 01", "Chronicle S01E01.mp4"), "incumbent");

        Assert.Empty(OccupiedSlotRouting.PlanRerouting(cleanRoot, new[] { after[1] }));

        // …and a genuine re-download of episode 1 NOW collides, which is the whole point of WI-050
        // and was unreachable while the token stayed in the name.
        var rerouted = OccupiedSlotRouting.PlanRerouting(cleanRoot, new[] { after[0] });
        Assert.Equal("Chronicle (2)", Assert.Contains("Chronicle", rerouted));
    }
}
