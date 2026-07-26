using System;
using System.Collections.Generic;
using System.IO;
using Jellyfetch.Plugin.Api;
using Jellyfetch.Plugin.Download;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Proof for the ConvertType / ChangeLibrary DATA-LOSS fix. The bug was a composition of three
/// separately-harmless-looking defects in <c>TypeConversionLayout</c>:
///
/// <list type="number">
///   <item><b>Silent overwrite.</b> <c>File.Move(overwrite: false)</c> throws <see cref="IOException"/>
///   for BOTH "cross-device rename" and "target already exists"; the single catch was commented as the
///   cross-device fallback and fell through to <c>File.Copy(…, overwrite: true)</c>.</item>
///   <item><b>Per-call E01 restart.</b> Episode numbers came from the loop index within one call, so
///   every single-item conversion produced <c>S01E01</c>.</item>
///   <item><b>Series identity clobber.</b> The series folder was named after the converted item (an
///   EPISODE's title) and <c>tvshow.nfo</c> was written unconditionally.</item>
/// </list>
///
/// <para>1 + 2 composed into active destruction: convert episode 1 → <c>X - S01E01.ext</c>; convert
/// episode 2 → same target → Move throws → Copy overwrites → <b>episode 1's bytes are gone</b>. These
/// tests exercise the real filesystem (real files, real moves, real byte checks) because that is the
/// only thing that can prove absence of destruction — a green assertion on a mocked filesystem proves
/// nothing here (W-057 / SHADOW-010).</para>
/// </summary>
public sealed class TypeConversionSafetyTests : IDisposable
{
    private readonly string _work;
    private readonly string _seriesRoot;

    public TypeConversionSafetyTests()
    {
        _work = Path.Combine(Path.GetTempPath(), "jf-convsafe-" + Guid.NewGuid().ToString("N"));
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
            // best effort
        }
    }

    /// <summary>Creates a source video file with distinctive bytes, in a per-item source folder.</summary>
    private string MakeSource(string folder, string name, string content)
    {
        var dir = Path.Combine(_work, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // ───────────────────────── THE headline scenario ─────────────────────────

    [Fact]
    public void Two_converts_into_the_same_series_folder_keep_BOTH_episodes()
    {
        // THE bug, reproduced as the user would hit it: a CC series that landed as N standalone movies,
        // converted to Series one item at a time. Before the fix the second convert destroyed the first.
        var first = MakeSource("src", "001 - Wayside Pilot.mp4", "EPISODE-ONE-BYTES");
        var second = MakeSource("src", "002 - Wayside Second.mp4", "EPISODE-TWO-BYTES");

        var (moved1, itemDir1) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", 2007, new List<string> { first });
        var (moved2, itemDir2) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", 2007, new List<string> { second });

        // Same series folder — that is the whole point; the two converts must coexist inside it.
        Assert.Equal(itemDir1, itemDir2);
        Assert.Equal(Path.Combine(_seriesRoot, "Wayside"), itemDir1);

        // Distinct episode files, numbered from the source ordinals (NOT restarting at E01).
        Assert.Equal(Path.Combine(itemDir1, "Season 01", "S01E01 - Wayside Pilot.mp4"), moved1[0]);
        Assert.Equal(Path.Combine(itemDir1, "Season 01", "S01E02 - Wayside Second.mp4"), moved2[0]);

        // BOTH files still exist, with their ORIGINAL bytes. This is the assertion the old code failed.
        Assert.True(File.Exists(moved1[0]), "episode 1 must survive the second conversion");
        Assert.True(File.Exists(moved2[0]));
        Assert.Equal("EPISODE-ONE-BYTES", File.ReadAllText(moved1[0]));
        Assert.Equal("EPISODE-TWO-BYTES", File.ReadAllText(moved2[0]));

        // And the sources really were moved, not copied.
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void Two_converts_with_NO_derivable_ordinal_append_instead_of_overwriting()
    {
        // Worst case: nothing in either file name says which episode it is. Numbering must still not
        // restart — it continues from what is already on disk in the destination season folder.
        var first = MakeSource("src", "alpha.mkv", "ALPHA");
        var second = MakeSource("src", "beta.mkv", "BETA");

        var (moved1, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "No Numbers", null, new List<string> { first });
        var (moved2, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "No Numbers", null, new List<string> { second });

        Assert.EndsWith("S01E01 - alpha.mkv", moved1[0], StringComparison.Ordinal);
        Assert.EndsWith("S01E02 - beta.mkv", moved2[0], StringComparison.Ordinal);
        Assert.Equal("ALPHA", File.ReadAllText(moved1[0]));
        Assert.Equal("BETA", File.ReadAllText(moved2[0]));
    }

    [Fact]
    public void Ten_sequential_converts_produce_ten_surviving_episodes()
    {
        // Scale check: the user stopped after ONE convert. Had they continued, every subsequent convert
        // would have eaten the previous file. Ten in a row must yield ten distinct, intact episodes.
        var expected = new List<string>();
        for (var i = 1; i <= 10; i++)
        {
            var src = MakeSource("src10", $"{i:D3} - Episode {i}.mp4", $"BYTES-{i}");
            var (moved, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Ten", null, new List<string> { src });
            expected.Add(moved[0]);
        }

        var seasonDir = Path.Combine(_seriesRoot, "Ten", "Season 01");
        Assert.Equal(10, Directory.GetFiles(seasonDir, "*.mp4").Length);
        for (var i = 1; i <= 10; i++)
        {
            Assert.Equal($"BYTES-{i}", File.ReadAllText(expected[i - 1]));
            Assert.EndsWith($"S01E{i:D2} - Episode {i}.mp4", expected[i - 1], StringComparison.Ordinal);
        }
    }

    // ───────────────────────── Collisions fail loudly, never destroy ─────────────────────────

    [Fact]
    public void A_declared_episode_number_that_is_already_taken_fails_and_moves_NOTHING()
    {
        // The user says "this is S01E01" but S01E01 already exists with different content. Refuse.
        var existingDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(existingDir);
        var occupied = Path.Combine(existingDir, "Wayside - S01E01.mp4");
        File.WriteAllText(occupied, "ALREADY-HERE");

        var src = MakeSource("src", "some other file.mp4", "INCOMING");

        var ex = Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { src }, declaredSeason: 1, declaredFirstEpisode: 1));

        Assert.Equal(occupied, ex.TargetPath);
        Assert.Equal("ALREADY-HERE", File.ReadAllText(occupied));   // untouched
        Assert.True(File.Exists(src), "a refused conversion must not consume the source");
        Assert.Equal("INCOMING", File.ReadAllText(src));
    }

    [Fact]
    public void A_multi_file_plan_that_collides_moves_NOTHING_at_all()
    {
        // Pre-flight validation: the whole plan is checked before the first byte moves, so a collision on
        // file 2 does not leave file 1 half-migrated (which is much worse to recover from).
        var seasonDir = Path.Combine(_seriesRoot, "Half", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Half - S01E02.mkv"), "OCCUPIED");

        var a = MakeSource("srchalf", "001 - a.mkv", "A");
        var b = MakeSource("srchalf", "002 - b.mkv", "B");

        Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Half", null, new List<string> { a, b }));

        Assert.True(File.Exists(a), "nothing may move when the plan is invalid");
        Assert.True(File.Exists(b));
        Assert.Equal("OCCUPIED", File.ReadAllText(Path.Combine(seasonDir, "Half - S01E02.mkv")));
        Assert.False(File.Exists(Path.Combine(seasonDir, "Half - S01E01.mkv")));
    }

    [Fact]
    public void A_mixed_batch_of_numbered_and_unnumbered_files_does_not_self_collide()
    {
        // One file states its ordinal (E01), the other states nothing. The unnumbered one must take the
        // next slot that is free both on disk AND within this plan — not blindly E01, which would look
        // like a collision and fail a perfectly legitimate move.
        var numbered = MakeSource("mixed", "001 - Numbered.mkv", "NUM");
        var plain = MakeSource("mixed", "just a file.mkv", "PLAIN");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Mixed", null, new List<string> { numbered, plain });

        var season = Path.Combine(itemDir, "Season 01");
        Assert.Equal(Path.Combine(season, "S01E01 - Numbered.mkv"), moved[0]);
        Assert.Equal(Path.Combine(season, "S01E02 - just a file.mkv"), moved[1]);
        Assert.Equal("NUM", File.ReadAllText(moved[0]));
        Assert.Equal("PLAIN", File.ReadAllText(moved[1]));
    }

    [Fact]
    public void Two_movies_with_the_same_title_and_year_do_not_overwrite_each_other()
    {
        // The same hazard on the Movie side of the conversion (same folder + same stem).
        var movieRoot = Path.Combine(_work, "movies");
        Directory.CreateDirectory(movieRoot);
        var first = MakeSource("m1", "some rip.mkv", "FIRST-MOVIE");
        var second = MakeSource("m2", "another rip.mkv", "SECOND-MOVIE");

        var (moved1, _) = TypeConversionLayout.LayOutAsMovie(movieRoot, "Duplicate", 1999, new List<string> { first });
        Assert.Equal("FIRST-MOVIE", File.ReadAllText(moved1[0]));

        Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsMovie(
            movieRoot, "Duplicate", 1999, new List<string> { second }));

        Assert.Equal("FIRST-MOVIE", File.ReadAllText(moved1[0]));   // not clobbered
        Assert.True(File.Exists(second));
    }

    // ───────────────────────── Series identity is not clobbered ─────────────────────────

    [Fact]
    public void An_existing_tvshow_nfo_is_never_rewritten_by_a_later_convert()
    {
        // tvshow.nfo describes the SERIES, not whichever episode was filed into it last (I-139).
        var seriesDir = Path.Combine(_seriesRoot, "Wayside");
        Directory.CreateDirectory(seriesDir);
        var nfo = Path.Combine(seriesDir, "tvshow.nfo");
        File.WriteAllText(nfo, "<tvshow><title>Wayside</title><year>2007</year></tvshow>");

        var src = MakeSource("src", "003 - Some Episode Title.mp4", "EP3");
        TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Wayside", 1990, new List<string> { src });

        Assert.Equal("<tvshow><title>Wayside</title><year>2007</year></tvshow>", File.ReadAllText(nfo));
    }

    [Fact]
    public void A_new_series_still_gets_its_tvshow_nfo_seeded()
    {
        var src = MakeSource("src", "001 - Pilot.mp4", "EP1");
        var (_, itemDir) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Fresh Show", 2020, new List<string> { src });

        var nfo = Path.Combine(itemDir, "tvshow.nfo");
        Assert.True(File.Exists(nfo));
        Assert.Contains("<title>Fresh Show</title>", File.ReadAllText(nfo), StringComparison.Ordinal);
    }

    [Fact]
    public void Series_name_comes_from_the_grouping_folder_when_the_file_looks_episodic()
    {
        // <Movies>/Wayside/001 - Foo.mp4 + siblings ⇒ the SERIES is "Wayside", not "001 - Foo".
        var sourceRoot = Path.Combine(_work, "movies-src");
        var container = Path.Combine(sourceRoot, "Wayside");
        Directory.CreateDirectory(container);
        var a = Path.Combine(container, "001 - Foo.mp4");
        var b = Path.Combine(container, "002 - Bar.mp4");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        var name = TypeConversionLayout.ResolveSeriesName(
            itemName: "001 - Foo",
            year: null,
            itemIsSeries: false,
            sourceContainer: container,
            sourceRoot: sourceRoot,
            videoFiles: new List<string> { a });

        Assert.Equal("Wayside", name);
    }

    [Fact]
    public void A_genre_folder_does_NOT_become_a_series_name_when_nothing_looks_episodic()
    {
        // <Movies>/Action/Die Hard.mkv ⇒ "Die Hard", NOT "Action". The evidence gate must be narrow.
        var sourceRoot = Path.Combine(_work, "movies-src2");
        var container = Path.Combine(sourceRoot, "Action");
        Directory.CreateDirectory(container);
        var a = Path.Combine(container, "Die Hard.mkv");
        var b = Path.Combine(container, "Speed.mkv");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        var name = TypeConversionLayout.ResolveSeriesName(
            "Die Hard", 1988, false, container, sourceRoot, new List<string> { a });

        Assert.Equal("Die Hard", name);
    }

    [Fact]
    public void An_items_own_titled_folder_is_not_grouping_evidence()
    {
        var sourceRoot = Path.Combine(_work, "movies-src3");
        var container = Path.Combine(sourceRoot, "Some Film (2021)");
        Directory.CreateDirectory(container);
        var a = Path.Combine(container, "Some Film (2021).mkv");
        File.WriteAllText(a, "a");

        var name = TypeConversionLayout.ResolveSeriesName(
            "Some Film", 2021, false, container, sourceRoot, new List<string> { a });

        Assert.Equal("Some Film", name);
    }

    [Fact]
    public void The_library_root_is_not_grouping_evidence()
    {
        var sourceRoot = Path.Combine(_work, "movies-src4");
        Directory.CreateDirectory(sourceRoot);
        var a = Path.Combine(sourceRoot, "001 - Loose.mp4");
        var b = Path.Combine(sourceRoot, "002 - Loose.mp4");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");

        var name = TypeConversionLayout.ResolveSeriesName(
            "001 - Loose", null, false, sourceRoot, sourceRoot, new List<string> { a });

        Assert.Equal("001 - Loose", name);
    }

    [Fact]
    public void A_real_Series_keeps_its_own_name_on_a_cross_library_move()
    {
        var sourceRoot = Path.Combine(_work, "tv-a");
        var container = Path.Combine(sourceRoot, "The Show");
        Directory.CreateDirectory(container);

        var name = TypeConversionLayout.ResolveSeriesName(
            "The Show", 2001, itemIsSeries: true, container, sourceRoot, new List<string>());

        Assert.Equal("The Show", name);
    }

    [Fact]
    public void An_explicit_declared_series_name_always_wins()
    {
        var sourceRoot = Path.Combine(_work, "movies-src5");
        var container = Path.Combine(sourceRoot, "Wayside");
        Directory.CreateDirectory(container);

        var name = TypeConversionLayout.ResolveSeriesName(
            "001 - Foo", null, false, container, sourceRoot, new List<string>(), declared: "  Wayside School  ");

        Assert.Equal("Wayside School", name);
    }

    // ───────────────────────── Real numbering is preserved, not flattened ─────────────────────────

    [Fact]
    public void Moving_a_real_series_between_libraries_preserves_SxxEyy_numbering()
    {
        // Before the fix a ChangeLibrary of a Series re-numbered every episode as S01E01..S01EN — a
        // silent metadata-destroying renumber (S02E05 became S01E02). The parsed ordinal now wins.
        var e5 = MakeSource("tvsrc", "The Show - S02E05.mkv", "S2E5");
        var e6 = MakeSource("tvsrc", "The Show - S02E06.mkv", "S2E6");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "The Show", 2001, new List<string> { e5, e6 });

        Assert.Equal(Path.Combine(itemDir, "Season 02", "S02E05.mkv"), moved[0]);
        Assert.Equal(Path.Combine(itemDir, "Season 02", "S02E06.mkv"), moved[1]);
        Assert.Equal("S2E5", File.ReadAllText(moved[0]));
        Assert.Equal("S2E6", File.ReadAllText(moved[1]));
    }

    [Fact]
    public void NextFreeEpisodeNumber_continues_from_the_highest_on_disk()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Gappy", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Gappy - S01E01.mkv"), "1");
        File.WriteAllText(Path.Combine(seasonDir, "Gappy - S01E05.mkv"), "5");
        File.WriteAllText(Path.Combine(seasonDir, "poster.jpg"), "not media");

        Assert.Equal(6, TypeConversionLayout.NextFreeEpisodeNumber(seasonDir));
        Assert.Equal(1, TypeConversionLayout.NextFreeEpisodeNumber(Path.Combine(_seriesRoot, "absent", "Season 01")));
    }

    [Fact]
    public void An_explicit_declaration_overrides_the_parsed_ordinal()
    {
        var src = MakeSource("src", "001 - Mislabelled.mp4", "X");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Declared", null, new List<string> { src }, declaredSeason: 3, declaredFirstEpisode: 7);

        Assert.Equal(Path.Combine(itemDir, "Season 03", "S03E07 - Mislabelled.mp4"), moved[0]);
        Assert.True(File.Exists(moved[0]));
    }

    // ───────────────────────── The ordinal parser's narrow contract ─────────────────────────

    [Theory]
    [InlineData("Show - S01E02", 1, 2)]
    [InlineData("show.s02e11.web", 2, 11)]
    [InlineData("Show 3x04 Title", 3, 4)]
    [InlineData("Abbormastarna - S2024E02", 2024, 2)]   // SVT dates seasons by YEAR (I-098) — must survive
    public void Parses_season_and_episode_shapes(string name, int season, int episode)
    {
        Assert.True(EpisodeOrdinal.TryParse(name, out var s, out var e));
        Assert.Equal(season, s);
        Assert.Equal(episode, e);
    }

    [Theory]
    [InlineData("001 - Wayside Pilot", 1)]
    [InlineData("12 - Something", 12)]
    [InlineData("003_Title", 3)]
    public void Parses_ordinal_prefixed_names_without_a_season(string name, int episode)
    {
        Assert.True(EpisodeOrdinal.TryParse(name, out var s, out var e));
        Assert.Null(s);
        Assert.Equal(episode, e);
    }

    [Theory]
    [InlineData("2012")]                      // a year, not an episode
    [InlineData("2 Fast 2 Furious")]          // leading digit with no separator
    [InlineData("Blade Runner 2049")]
    [InlineData("the movie")]
    [InlineData("")]
    [InlineData(null)]
    public void Refuses_to_invent_an_ordinal_where_the_name_states_none(string? name)
    {
        Assert.False(EpisodeOrdinal.TryParse(name, out _, out _));
    }

    // ───────────────────────── The shared mover itself ─────────────────────────

    [Fact]
    public void SafeFileMove_Fail_policy_refuses_and_preserves_both_files()
    {
        var src = MakeSource("mv", "in.mkv", "INCOMING");
        var target = Path.Combine(_work, "dest", "out.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "EXISTING");

        Assert.Throws<FileCollisionException>(() => SafeFileMove.Move(src, target, FileCollisionPolicy.Fail));

        Assert.Equal("EXISTING", File.ReadAllText(target));
        Assert.Equal("INCOMING", File.ReadAllText(src));
    }

    [Fact]
    public void SafeFileMove_UniqueSuffix_keeps_finding_free_slots()
    {
        var target = Path.Combine(_work, "dest2", "out.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        for (var i = 0; i < 3; i++)
        {
            var src = MakeSource("mv2", $"in{i}.mkv", $"C{i}");
            var placed = SafeFileMove.Move(src, target, FileCollisionPolicy.UniqueSuffix);
            Assert.NotNull(placed);
            Assert.Equal($"C{i}", File.ReadAllText(placed!));
        }

        Assert.True(File.Exists(target));
        Assert.True(File.Exists(Path.Combine(_work, "dest2", "out (1).mkv")));
        Assert.True(File.Exists(Path.Combine(_work, "dest2", "out (2).mkv")));
    }

    [Fact]
    public void SafeFileMove_SkipIfExists_leaves_the_existing_sidecar_alone()
    {
        var target = Path.Combine(_work, "dest3", "tvshow.nfo");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "ORIGINAL");
        var src = MakeSource("mv3", "tvshow.nfo", "REPLACEMENT");

        var placed = SafeFileMove.Move(src, target, FileCollisionPolicy.SkipIfExists);

        Assert.Null(placed);
        Assert.Equal("ORIGINAL", File.ReadAllText(target));
        Assert.False(File.Exists(src));
    }
}
