using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Download.Torrents;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Unit tests for the pure season-pack → per-episode child mapping. No torrent, no filesystem:
/// the builder is deterministic over (parsed pack, video file paths).
/// </summary>
public class SeasonPackChildBuilderTests
{
    private static string Rel(params string[] parts) => Path.Combine(parts);

    private static ParsedRelease Pack(string title, int? season = null, int? year = null) => new()
    {
        Kind = ReleaseKind.SeasonPack,
        Title = title,
        Season = season,
        Year = year,
        Episodes = System.Array.Empty<int>(),
        Confidence = 0.8,
        Source = title,
    };

    // ---- Core: a real season pack fans out into one spec per episode --------

    [Fact]
    public void SeasonPack_produces_one_child_per_episode_with_correct_metadata()
    {
        var pack = Pack("The Wire", season: 1, year: 2002);
        var files = new[]
        {
            "/staging/The.Wire.S01E01.1080p.mkv",
            "/staging/The.Wire.S01E02.1080p.mkv",
            "/staging/The.Wire.S01E03.1080p.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Equal(3, episodes.Count);

        for (var i = 0; i < 3; i++)
        {
            var e = episodes[i];
            Assert.Equal(files[i], e.SourceFile);
            Assert.Equal(MediaCategory.Series, e.Metadata.Category);
            Assert.Equal("The Wire", e.Metadata.SeriesName);
            Assert.Equal(1, e.Metadata.SeasonNumber);
            Assert.Equal(i + 1, e.Metadata.EpisodeNumber);
            Assert.Equal(2002, e.Metadata.Year);
        }

        // Library-relative layout: {Series}/Season NN/{Series} - SxxEyy.ext
        Assert.Equal(Rel("The Wire", "Season 01", "S01E01.mkv"), episodes[0].RelativePath);
        Assert.Equal(Rel("The Wire", "Season 01", "S01E02.mkv"), episodes[1].RelativePath);
        Assert.Equal(Rel("The Wire", "Season 01", "S01E03.mkv"), episodes[2].RelativePath);
    }

    // ---- Single file: builder still returns one spec (no fan-out is the
    //      manager's job — it only groups when Children.Count > 1) -----------

    [Fact]
    public void Single_episode_file_yields_a_single_spec()
    {
        var pack = Pack("Severance", season: 1);
        var files = new[] { "/staging/Severance.S01E05.2160p.mkv" };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Single(episodes);
        Assert.Equal(5, episodes[0].Metadata.EpisodeNumber);
        Assert.Equal(Rel("Severance", "Season 01", "S01E05.mkv"), episodes[0].RelativePath);
    }

    [Fact]
    public void Empty_input_yields_no_specs()
    {
        Assert.Empty(SeasonPackChildBuilder.Build(Pack("Whatever"), System.Array.Empty<string>()));
        Assert.Empty(SeasonPackChildBuilder.Build(Pack("Whatever"), null!));
    }

    // ---- Season number: per-file wins, else pack, else default 1 -----------

    [Fact]
    public void Per_file_season_overrides_pack_season()
    {
        // Pack parsed as season 1, but the files are actually season 2 episodes.
        var pack = Pack("Show Name", season: 1);
        var files = new[]
        {
            "/staging/Show.Name.S02E01.mkv",
            "/staging/Show.Name.S02E02.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.All(episodes, e => Assert.Equal(2, e.Metadata.SeasonNumber));
        Assert.Equal(Rel("Show Name", "Season 02", "S02E01.mkv"), episodes[0].RelativePath);
    }

    [Fact]
    public void Missing_season_everywhere_defaults_to_one()
    {
        // A file that parses to an episode with no season is unusual; use 1x-form to force season.
        var pack = Pack("Show Name"); // no pack season
        var files = new[] { "/staging/Show.Name.1x04.mkv" };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Single(episodes);
        Assert.Equal(1, episodes[0].Metadata.SeasonNumber);
        Assert.Equal(4, episodes[0].Metadata.EpisodeNumber);
    }

    // ---- Episode number that can't be pinned: keep original name, group it -

    [Fact]
    public void File_without_episode_number_keeps_original_name_under_series_folder()
    {
        var pack = Pack("Planet Earth", season: 1);
        var files = new[]
        {
            "/staging/Planet.Earth.S01E01.mkv",
            "/staging/extras-behind-the-scenes.mkv", // no SxxEyy → can't pin an episode
        };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Equal(2, episodes.Count);
        // The un-pinnable file keeps its own filename directly under the series folder.
        Assert.Equal(Rel("Planet Earth", "extras-behind-the-scenes.mkv"), episodes[1].RelativePath);
        Assert.Null(episodes[1].Metadata.EpisodeNumber);
        // But it still carries the series so it groups with the pack.
        Assert.Equal("Planet Earth", episodes[1].Metadata.SeriesName);
        // Pack season carried onto the unpinned child's metadata (season-folder placement).
        Assert.Equal(1, episodes[1].Metadata.SeasonNumber);
    }

    // ---- Series name comes from the pack even if per-file title is weak ----

    [Fact]
    public void Series_name_defaults_to_pack_title_when_per_file_title_is_low_confidence()
    {
        var pack = Pack("The Office", season: 3);
        // Bare "S03E01.mkv" parses as an episode with an EMPTY title (low series confidence),
        // so the pack's series name must be used.
        var files = new[] { "/staging/S03E01.mkv" };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Single(episodes);
        Assert.Equal("The Office", episodes[0].Metadata.SeriesName);
        Assert.Equal(Rel("The Office", "Season 03", "S03E01.mkv"), episodes[0].RelativePath);
    }

    [Fact]
    public void Blank_pack_title_falls_back_to_Unknown()
    {
        var pack = Pack("   ", season: 1);
        var files = new[] { "/staging/S01E01.mkv" };

        var episodes = SeasonPackChildBuilder.Build(pack, files);

        Assert.Equal("Unknown", episodes[0].Metadata.SeriesName);
        Assert.Equal(Rel("Unknown", "Season 01", "S01E01.mkv"), episodes[0].RelativePath);
    }

    // ---- ToChildren: 1:1 mapping onto the manager's DownloadChild contract --

    [Fact]
    public void ToChildren_maps_relative_path_and_metadata_verbatim()
    {
        var pack = Pack("Fringe", season: 2, year: 2009);
        var files = new[]
        {
            "/staging/Fringe.S02E01.mkv",
            "/staging/Fringe.S02E02.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(pack, files);
        var children = SeasonPackChildBuilder.ToChildren(episodes);

        Assert.Equal(episodes.Count, children.Count);
        for (var i = 0; i < children.Count; i++)
        {
            Assert.Equal(episodes[i].RelativePath, children[i].RelativePath);
            Assert.Same(episodes[i].Metadata, children[i].Metadata);
            Assert.Equal("Fringe", children[i].Metadata.SeriesName);
            Assert.Equal(2, children[i].Metadata.SeasonNumber);
            Assert.Equal(i + 1, children[i].Metadata.EpisodeNumber);
        }
    }

    [Fact]
    public void ToChildren_on_empty_is_empty()
    {
        Assert.Empty(SeasonPackChildBuilder.ToChildren(System.Array.Empty<SeasonPackEpisode>()));
    }

    // ---- Contract invariant (library-driven placement v2, I-125): every produced
    //      RelativePath is library-ROOT-RELATIVE, never absolute. The placer resolves it
    //      via Path.Combine(LibraryRootUsed, RelativePath); a rooted RelativePath would make
    //      Path.Combine discard the root and drop the file outside the library. This holds
    //      regardless of how LibraryRootUsed is resolved (configured path vs queried library id). ----

    [Theory]
    [InlineData("/staging/abs/The.Wire.S01E01.mkv")]      // absolute source path
    [InlineData("/staging/abs/extras-no-episode.mkv")]     // absolute source, un-pinnable episode
    public void Every_relative_path_is_root_relative_never_absolute(string absoluteSource)
    {
        var pack = Pack("The Wire", season: 1);
        var episodes = SeasonPackChildBuilder.Build(pack, new[] { absoluteSource });
        var children = SeasonPackChildBuilder.ToChildren(episodes);

        foreach (var e in episodes)
        {
            Assert.False(Path.IsPathRooted(e.RelativePath),
                $"RelativePath must be library-root-relative, was rooted: '{e.RelativePath}'");
        }

        foreach (var c in children)
        {
            Assert.False(Path.IsPathRooted(c.RelativePath),
                $"DownloadChild.RelativePath must be library-root-relative, was rooted: '{c.RelativePath}'");

            // Sanity: Path.Combine(root, relative) actually lands UNDER the root (proves the placer's
            // resolution model works for whatever library root is chosen, incl. an explicit LibraryId).
            var combined = Path.GetFullPath(Path.Combine("/some/library/root", c.RelativePath));
            Assert.StartsWith(Path.GetFullPath("/some/library/root"), combined, System.StringComparison.Ordinal);
        }
    }

    // ==== ORDINAL packs: the declaration selects the KIND, the ordinal supplies the NUMBER ====

    private static ParsedRelease OrdinalPack(string title) => new()
    {
        // What ReleaseNameParser actually returns for a bare container name like "Wayside":
        // Unknown kind, low confidence, no season, no episodes.
        Kind = ReleaseKind.Unknown,
        Title = title,
        Season = null,
        Year = null,
        Episodes = System.Array.Empty<int>(),
        Confidence = 0.25,
        Source = title,
    };

    private static readonly string[] WaysideFiles =
    {
        "/staging/Wayside/001 - Wayside Christmas.mp4",
        "/staging/Wayside/002 - Bad News Bus.mp4",
        "/staging/Wayside/003 - Sideways Stories.mp4",
    };

    [Fact]
    public void Declared_series_turns_ordinals_into_a_real_season_tree()
    {
        // THE USER'S BUG. Before: flat "Wayside/001 - ....mp4", null season/episode, filed as
        // standalone movies. Recognising the pack alone was NOT enough (that still produced the flat
        // passthrough) — the ordinal has to become the episode number for BOTH the layout and the
        // metadata. This asserts both axes at once.
        var episodes = SeasonPackChildBuilder.Build(
            OrdinalPack("Wayside"), WaysideFiles, SeriesIntent.Declared);

        Assert.Equal(3, episodes.Count);

        Assert.Equal(Rel("Wayside", "Season 01", "S01E01 - Wayside Christmas.mp4"), episodes[0].RelativePath);
        Assert.Equal(Rel("Wayside", "Season 01", "S01E02 - Bad News Bus.mp4"), episodes[1].RelativePath);
        Assert.Equal(Rel("Wayside", "Season 01", "S01E03 - Sideways Stories.mp4"), episodes[2].RelativePath);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(MediaCategory.Series, episodes[i].Metadata.Category);
            Assert.Equal("Wayside", episodes[i].Metadata.SeriesName);
            Assert.Equal(1, episodes[i].Metadata.SeasonNumber);   // was NULL before the fix
            Assert.Equal(i + 1, episodes[i].Metadata.EpisodeNumber); // was NULL before the fix
        }
    }

    [Fact]
    public void Undeclared_ordinals_are_ignored_the_gate_holds()
    {
        // THE GATE, from the other side. With no declaration the ordinals must NOT become episode
        // numbers — otherwise a numbered movie box set ("001 - Movie A", "002 - Movie B") would be
        // silently mis-filed as a series, trading one bug for another.
        var episodes = SeasonPackChildBuilder.Build(
            OrdinalPack("Wayside"), WaysideFiles); // default = Undeclared

        Assert.All(episodes, e => Assert.Null(e.Metadata.EpisodeNumber));
        Assert.All(episodes, e => Assert.DoesNotContain("Season 01", e.RelativePath));
        // Files are preserved under the series folder with their original names — never renumbered.
        Assert.Equal(Rel("Wayside", "001 - Wayside Christmas.mp4"), episodes[0].RelativePath);
    }

    [Fact]
    public void Ordinal_numbering_is_not_positional_and_output_is_sorted_by_episode()
    {
        // Numbers come from the PARSED ORDINAL, never a loop index (index-based numbering is the bug
        // that makes the convert path restart at E01 and overwrite the previous episode). Input is
        // deliberately out of order and has a gap (no 002): each file must keep its OWN number, and
        // the OUTPUT must come back sorted by episode regardless of the order it arrived in.
        var files = new[]
        {
            "/staging/Wayside/003 - Third.mp4",
            "/staging/Wayside/001 - First.mp4",
            "/staging/Wayside/010 - Tenth.mp4",
        };

        var episodes = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), files, SeriesIntent.Declared);

        // Each source file kept its own parsed number (no positional renumbering)...
        Assert.Equal(1, episodes.Single(e => e.SourceFile.Contains("First")).Metadata.EpisodeNumber);
        Assert.Equal(3, episodes.Single(e => e.SourceFile.Contains("Third")).Metadata.EpisodeNumber);
        Assert.Equal(10, episodes.Single(e => e.SourceFile.Contains("Tenth")).Metadata.EpisodeNumber);

        // ...and the output is in episode order, not manifest order.
        Assert.Equal(new int?[] { 1, 3, 10 }, episodes.Select(e => e.Metadata.EpisodeNumber).ToArray());
        Assert.Equal(Rel("Wayside", "Season 01", "S01E10 - Tenth.mp4"), episodes[2].RelativePath);
    }

    [Fact]
    public void Output_order_is_independent_of_input_order()
    {
        // Regression guard for the bug a REAL .torrent exposed: manager.Files arrives in the torrent
        // manifest's order, so identical payloads must not produce different layouts or child orders.
        var forward = new[]
        {
            "/staging/Wayside/001 - A.mp4",
            "/staging/Wayside/002 - B.mp4",
            "/staging/Wayside/003 - C.mp4",
        };
        var shuffled = new[] { forward[2], forward[0], forward[1] };

        var a = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), forward, SeriesIntent.Declared);
        var b = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), shuffled, SeriesIntent.Declared);

        Assert.Equal(
            a.Select(e => e.RelativePath).ToArray(),
            b.Select(e => e.RelativePath).ToArray());
        Assert.Equal(
            a.Select(e => e.SourceFile).ToArray(),
            b.Select(e => e.SourceFile).ToArray());
    }

    [Fact]
    public void Genuine_episode_markers_still_win_over_ordinals()
    {
        // A file carrying a real SxxEyy must use it even when a leading ordinal is also present.
        var files = new[] { "/staging/X/005 - Show.Name.S02E07.mkv" };
        var episodes = SeasonPackChildBuilder.Build(OrdinalPack("Show Name"), files, SeriesIntent.Declared);

        Assert.Equal(2, episodes[0].Metadata.SeasonNumber);
        Assert.Equal(7, episodes[0].Metadata.EpisodeNumber);
    }

    [Fact]
    public void Files_without_any_ordinal_keep_original_names_even_when_declared()
    {
        // Ambiguity policy: we refuse to invent a number. Visibly un-renamed beats silently
        // misnumbered — and it never collides with a real episode.
        var files = new[]
        {
            "/staging/Wayside/001 - First.mp4",
            "/staging/Wayside/behind-the-scenes.mp4",
        };

        var episodes = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), files, SeriesIntent.Declared);

        Assert.Equal(Rel("Wayside", "Season 01", "S01E01 - First.mp4"), episodes[0].RelativePath);
        Assert.Equal(Rel("Wayside", "behind-the-scenes.mp4"), episodes[1].RelativePath);
        Assert.Null(episodes[1].Metadata.EpisodeNumber);
    }

    // ---- Collision safety: no two files may ever claim one destination ------

    [Fact]
    public void Duplicate_episode_numbers_never_collide_no_file_is_lost()
    {
        // Two files resolving to the same episode number (a PROPER/REPACK pair, or duplicate
        // ordinals across payload subfolders) must NOT share a destination — that is exactly the
        // shape of the destructive overwrite bug on the convert path.
        var files = new[]
        {
            "/staging/Wayside/001 - First.mp4",
            "/staging/Wayside/extras/001 - First Alt.mp4",
        };

        var episodes = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), files, SeriesIntent.Declared);

        Assert.Equal(2, episodes.Count);
        Assert.NotEqual(episodes[0].RelativePath, episodes[1].RelativePath);
        Assert.Equal(files.Length, episodes.Select(e => e.RelativePath).Distinct().Count());
    }

    [Fact]
    public void Scene_duplicates_proper_repack_also_never_collide()
    {
        // Pre-existing latent hazard, independent of ordinals: these two both render to
        // "Show Name - S01E01.mkv".
        var files = new[]
        {
            "/staging/X/Show.Name.S01E01.1080p.WEB.mkv",
            "/staging/X/Show.Name.S01E01.PROPER.1080p.WEB.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(Pack("Show Name", 1), files);

        Assert.NotEqual(episodes[0].RelativePath, episodes[1].RelativePath);
        Assert.Equal(2, episodes.Select(e => e.RelativePath).Distinct().Count());
    }

    // ==== Keep the episode name: rename only what Jellyfin requires =========

    [Fact]
    public void Descriptive_episode_name_survives_in_the_file_name_and_the_sidecar()
    {
        // "001 - Wayside Christmas.mp4" must NOT collapse to "S01E01 - Wayside Christmas.mp4". The series
        // prefix is redundant (Jellyfin reads the series from the FOLDER); the SxxEyy marker is
        // required; the descriptive remainder must survive on disk.
        var episodes = SeasonPackChildBuilder.Build(
            OrdinalPack("Wayside"), WaysideFiles, SeriesIntent.Declared);

        Assert.Equal(
            Rel("Wayside", "Season 01", "S01E01 - Wayside Christmas.mp4"),
            episodes[0].RelativePath);
        Assert.Equal(
            Rel("Wayside", "Season 01", "S01E02 - Bad News Bus.mp4"),
            episodes[1].RelativePath);

        // Second carrier: the sidecar is the ONLY thing that yields a CLEAN title, because
        // Jellyfin's episode expressions capture no title group at all.
        Assert.Equal("Wayside Christmas", episodes[0].EpisodeTitle);
        Assert.Equal("Bad News Bus", episodes[1].EpisodeTitle);

        // And the child row shows the episode's own name, not the series name repeated.
        Assert.Equal("Wayside Christmas", episodes[0].Metadata.Title);
    }

    [Fact]
    public void A_scene_release_with_no_episode_name_gets_a_bare_marker_and_NO_sidecar()
    {
        // The remainder here is release metadata, not a title. Naively preserving it would produce
        // "S03E01 - 720p HDTV x264 GROUP.mkv" plus an NFO asserting that as the episode name —
        // worse than the old behaviour. An honest "no title here" is the right answer.
        var files = new[]
        {
            "/staging/Office/The.Office.US.S03E01.720p.HDTV.x264-GROUP.mkv",
            "/staging/Office/The.Office.US.S03E02.720p.HDTV.x264-GROUP.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(Pack("The Office US", 3), files);

        Assert.Equal(Rel("The Office US", "Season 03", "S03E01.mkv"), episodes[0].RelativePath);
        Assert.Equal(Rel("The Office US", "Season 03", "S03E02.mkv"), episodes[1].RelativePath);
        Assert.Null(episodes[0].EpisodeTitle);
        Assert.Null(episodes[1].EpisodeTitle);
    }

    [Fact]
    public void A_real_scene_episode_title_is_kept()
    {
        var files = new[]
        {
            "/staging/BB/Breaking.Bad.S05E14.Ozymandias.1080p.WEB-DL.mkv",
            "/staging/BB/Breaking.Bad.S05E15.Granite.State.1080p.WEB-DL.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(Pack("Breaking Bad", 5), files);

        Assert.Equal(Rel("Breaking Bad", "Season 05", "S05E14 - Ozymandias.mkv"), episodes[0].RelativePath);
        Assert.Equal("Ozymandias", episodes[0].EpisodeTitle);
        Assert.Equal("Granite State", episodes[1].EpisodeTitle);
    }

    // ---- The trap: a name-carrying rename must not defeat the slot guard ----

    [Fact]
    public void Two_files_claiming_one_episode_slot_cannot_both_be_numbered()
    {
        // THE TRAP. With the description in the stem, "S01E01 - Foo.mkv" and "S01E01 - Bar.mkv" are
        // DIFFERENT PATHS claiming the SAME EPISODE — a path-keyed guard passes both and the library
        // silently gets two contradictory E01s. The loser must fall back to its original name.
        var files = new[]
        {
            "/staging/Wayside/001 - First Take.mp4",
            "/staging/Wayside/001 - Alternate Take.mp4",
        };

        var episodes = SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), files, SeriesIntent.Declared);

        var numbered = episodes.Where(e => e.RelativePath.Contains("S01E01")).ToList();
        Assert.Single(numbered);

        // Both files still exist, at distinct destinations — nothing is lost or overwritten.
        Assert.Equal(2, episodes.Select(e => e.RelativePath).Distinct().Count());

        // The loser asserts no episode: a sidecar claiming the wrong episode is worse than none.
        var loser = episodes.Single(e => !e.RelativePath.Contains("S01E01"));
        Assert.Null(loser.EpisodeTitle);
    }

    [Fact]
    public void Scene_proper_repack_pair_also_cannot_double_claim_a_slot()
    {
        var files = new[]
        {
            "/staging/X/Show.Name.S01E01.1080p.WEB.mkv",
            "/staging/X/Show.Name.S01E01.PROPER.1080p.WEB.mkv",
        };

        var episodes = SeasonPackChildBuilder.Build(Pack("Show Name", 1), files);

        Assert.Single(episodes.Where(e => e.RelativePath.Contains("S01E01.mkv")));
        Assert.Equal(2, episodes.Select(e => e.RelativePath).Distinct().Count());
    }

    [Fact]
    public void All_ordinal_children_stay_root_relative_and_share_one_root()
    {
        // I-125 invariant must survive the ordinal path too.
        var children = SeasonPackChildBuilder.ToChildren(
            SeasonPackChildBuilder.Build(OrdinalPack("Wayside"), WaysideFiles, SeriesIntent.Declared));

        const string root = "/media/tv";
        var seriesFolder = Path.GetFullPath(Path.Combine(root, "Wayside"));
        foreach (var c in children)
        {
            Assert.False(Path.IsPathRooted(c.RelativePath), $"rooted: '{c.RelativePath}'");
            var full = Path.GetFullPath(Path.Combine(root, c.RelativePath));
            Assert.StartsWith(seriesFolder, full, System.StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Whole_pack_lands_under_one_resolved_root()
    {
        // A season pack is one transfer → one library. Confirm all children share a common top-level
        // folder so a SINGLE resolved LibraryRootUsed (e.g. from a LibraryId) places the entire pack.
        var pack = Pack("The Wire", season: 1);
        var files = new[]
        {
            "/staging/The.Wire.S01E01.mkv",
            "/staging/The.Wire.S01E02.mkv",
            "/staging/The.Wire.S01E03.mkv",
        };

        var children = SeasonPackChildBuilder.ToChildren(SeasonPackChildBuilder.Build(pack, files));

        const string root = "/media/tv";
        var resolved = children
            .Select(c => Path.GetFullPath(Path.Combine(root, c.RelativePath)))
            .ToList();

        // Every episode resolves under the single series folder beneath the one root.
        var seriesFolder = Path.GetFullPath(Path.Combine(root, "The Wire"));
        Assert.All(resolved, p => Assert.StartsWith(seriesFolder, p, System.StringComparison.Ordinal));
    }

    // ---- Contract guard: a >1 pack yields >1 children (so the manager fans
    //      out), a 1-file pack yields exactly 1 (so it does NOT). ------------

    [Fact]
    public void Child_count_matches_episode_count_so_manager_grouping_threshold_is_honored()
    {
        var multi = SeasonPackChildBuilder.ToChildren(
            SeasonPackChildBuilder.Build(Pack("Show", 1), new[]
            {
                "/s/Show.S01E01.mkv", "/s/Show.S01E02.mkv",
            }));
        Assert.True(multi.Count > 1, "a real pack must produce >1 children so the manager groups it");

        var single = SeasonPackChildBuilder.ToChildren(
            SeasonPackChildBuilder.Build(Pack("Show", 1), new[] { "/s/Show.S01E01.mkv" }));
        Assert.Single(single); // manager will NOT fan out — stays a single job
    }
}
