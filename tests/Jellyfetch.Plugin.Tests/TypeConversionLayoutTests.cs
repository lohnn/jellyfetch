using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfetch.Plugin.Api;
using Jellyfetch.Plugin.Download;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Proof for the type-conversion re-ingest layout (Movie ↔ Series). Jellyfin has NO in-place type
/// change — an item's type is its CLR subclass + folder shape — so converting a mis-typed item means
/// physically re-laying its video files into the OTHER library root with the correct layout + NFO,
/// then letting a rescan re-create it as the right type.
///
/// <see cref="TypeConversionLayout"/> is the pure filesystem half of that operation, extracted from
/// <see cref="LibraryMetadataService"/> precisely so it can be exercised with real temp-dir moves —
/// the strongest proof short of a live Jellyfin server (W-057). These tests assert the resulting
/// tree, filenames, NFO shapes, and that the source files are actually moved (not copied/left behind).
/// </summary>
public sealed class TypeConversionLayoutTests : IDisposable
{
    private readonly string _work;
    private readonly string _targetRoot;

    public TypeConversionLayoutTests()
    {
        _work = Path.Combine(Path.GetTempPath(), "jf-convert-" + Guid.NewGuid().ToString("N"));
        _targetRoot = Path.Combine(_work, "target");
        Directory.CreateDirectory(_targetRoot);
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

    private string MakeSourceFile(string name, string content = "video-bytes")
    {
        var dir = Path.Combine(_work, "source");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Series_to_Movie_lays_out_titled_folder_with_movie_nfo()
    {
        var src = MakeSourceFile("episode.mkv");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsMovie(_targetRoot, "Some Film", 2021, new List<string> { src });

        var expectedDir = Path.Combine(_targetRoot, "Some Film (2021)");
        Assert.Equal(expectedDir, itemDir);

        var expectedFile = Path.Combine(expectedDir, "Some Film (2021).mkv");
        Assert.Single(moved);
        Assert.Equal(expectedFile, moved[0]);
        Assert.True(File.Exists(expectedFile));

        // The source must be MOVED, not copied.
        Assert.False(File.Exists(src));

        var nfoPath = Path.Combine(expectedDir, "Some Film (2021).nfo");
        Assert.True(File.Exists(nfoPath));
        var nfo = File.ReadAllText(nfoPath);
        Assert.Contains("<movie>", nfo, StringComparison.Ordinal);
        Assert.Contains("<title>Some Film</title>", nfo, StringComparison.Ordinal);
        Assert.Contains("<year>2021</year>", nfo, StringComparison.Ordinal);
    }

    [Fact]
    public void Movie_to_Series_lays_out_season01_episode_with_tvshow_nfo()
    {
        var src = MakeSourceFile("the movie.mp4");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(_targetRoot, "My Show", 2019, new List<string> { src });

        var expectedDir = Path.Combine(_targetRoot, "My Show");
        Assert.Equal(expectedDir, itemDir);

        var expectedFile = Path.Combine(expectedDir, "Season 01", "My Show - S01E01.mp4");
        Assert.Single(moved);
        Assert.Equal(expectedFile, moved[0]);
        Assert.True(File.Exists(expectedFile));
        Assert.False(File.Exists(src));

        var nfoPath = Path.Combine(expectedDir, "tvshow.nfo");
        Assert.True(File.Exists(nfoPath));
        var nfo = File.ReadAllText(nfoPath);
        Assert.Contains("<tvshow>", nfo, StringComparison.Ordinal);
        Assert.Contains("<title>My Show</title>", nfo, StringComparison.Ordinal);
    }

    [Fact]
    public void Multi_file_series_to_movie_keeps_first_as_movie_and_parts_alongside()
    {
        var a = MakeSourceFile("a.mkv", "a");
        var b = MakeSourceFile("b.mkv", "b");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsMovie(_targetRoot, "Two Parter", null, new List<string> { a, b });

        Assert.Equal(2, moved.Count);
        Assert.Equal(Path.Combine(itemDir, "Two Parter.mkv"), moved[0]);
        Assert.Equal(Path.Combine(itemDir, "Two Parter - part2.mkv"), moved[1]);
        Assert.All(moved, p => Assert.True(File.Exists(p)));
    }

    [Fact]
    public void Multi_file_movie_to_series_maps_to_sequential_episodes()
    {
        var a = MakeSourceFile("one.mkv", "1");
        var b = MakeSourceFile("two.mkv", "2");
        var c = MakeSourceFile("three.mkv", "3");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsSeries(_targetRoot, "Trilogy", null, new List<string> { a, b, c });

        var seasonDir = Path.Combine(itemDir, "Season 01");
        Assert.Equal(Path.Combine(seasonDir, "Trilogy - S01E01.mkv"), moved[0]);
        Assert.Equal(Path.Combine(seasonDir, "Trilogy - S01E02.mkv"), moved[1]);
        Assert.Equal(Path.Combine(seasonDir, "Trilogy - S01E03.mkv"), moved[2]);
    }

    [Fact]
    public void Title_with_path_separators_is_sanitized_into_a_single_folder()
    {
        var src = MakeSourceFile("x.mkv");

        var (moved, itemDir) = TypeConversionLayout.LayOutAsMovie(_targetRoot, "A/B\\C", 2000, new List<string> { src });

        // The title must not create nested directories: the item dir is a DIRECT child of the root, and
        // its name carries no OS path separator (Sanitize replaces every invalid filename char, which
        // includes the directory separators on every platform).
        Assert.Equal(_targetRoot, Path.GetDirectoryName(itemDir));
        var folderName = Path.GetFileName(itemDir);
        Assert.DoesNotContain(Path.DirectorySeparatorChar, folderName);
        Assert.DoesNotContain(Path.AltDirectorySeparatorChar, folderName);
        Assert.True(File.Exists(moved[0]));
    }

    [Fact]
    public void Movie_nfo_without_year_omits_year_element()
    {
        var nfo = TypeConversionLayout.BuildMovieNfo("No Year Film", null);
        Assert.Contains("<title>No Year Film</title>", nfo, StringComparison.Ordinal);
        Assert.DoesNotContain("<year>", nfo, StringComparison.Ordinal);
    }

    [Fact]
    public void Nfo_escapes_xml_special_characters_in_title()
    {
        var nfo = TypeConversionLayout.BuildMovieNfo("Tom & Jerry <best>", 1999);
        Assert.Contains("Tom &amp; Jerry &lt;best&gt;", nfo, StringComparison.Ordinal);
        Assert.DoesNotContain("<best>", nfo, StringComparison.Ordinal);
    }

    [Fact]
    public void TitleWithYear_omits_year_when_absent()
    {
        Assert.Equal("Plain", TypeConversionLayout.TitleWithYear("Plain", null));
        Assert.Equal("Dated (2020)", TypeConversionLayout.TitleWithYear("Dated", 2020));
    }

    // NOTE (library-driven placement migration): the former config-path destination-root precedence
    // tests (TypeConversionLayout.ResolveTargetRoot with seriesRoot/movieRoot/fallbackRoot) were DELETED
    // — that method and the whole "configured Series/Movie/Fallback path" mechanism no longer exist.
    // Destination-root resolution now lives in LibraryRootResolver (by explicit library id, or by
    // collection type for Auto) and is covered by LibraryRootResolverTests. The SameRoot / PathIsUnder
    // helpers below survive because the re-ingest no-op + ghost-folder guards still use them.

    // ── Re-ingest no-op / ghost-cleanup guard core (SameRoot / PathIsUnder) ──

    [Fact]
    public void SameRoot_is_true_for_identical_and_trailing_slash_variants()
    {
        Assert.True(TypeConversionLayout.SameRoot("/media/movies", "/media/movies/"));
        Assert.True(TypeConversionLayout.SameRoot("/media/movies/", "/media/movies"));
    }

    [Fact]
    public void SameRoot_is_false_for_distinct_roots()
    {
        Assert.False(TypeConversionLayout.SameRoot("/media/movies", "/media/other"));
    }

    [Fact]
    public void Item_already_under_target_root_is_detected_as_a_no_op()
    {
        // The re-ingest no-op guard (ChangeLibrary/ConvertType): when the item already lives under the
        // resolved target root, PathIsUnder is true ⇒ the service rejects with a 400 rather than
        // move+rescan into the same library.
        var itemPath = "/movies/Some Film (2021)/Some Film (2021).mkv";
        Assert.True(TypeConversionLayout.PathIsUnder(itemPath, "/movies"));
    }

    [Fact]
    public void Item_under_a_distinct_root_is_not_a_no_op()
    {
        var itemPath = "/movies/Some Film (2021)/Some Film (2021).mkv";
        Assert.False(TypeConversionLayout.PathIsUnder(itemPath, "/home-videos"));
    }

    [Fact]
    public void PathIsUnder_matches_nested_paths_but_not_siblings()
    {
        Assert.True(TypeConversionLayout.PathIsUnder("/media/movies/Film/Film.mkv", "/media/movies"));
        Assert.True(TypeConversionLayout.PathIsUnder("/media/movies", "/media/movies"));
        Assert.False(TypeConversionLayout.PathIsUnder("/media/movies-extra/x.mkv", "/media/movies"));
        Assert.False(TypeConversionLayout.PathIsUnder("/media/tv/Show/x.mkv", "/media/movies"));
    }

    [Fact]
    public void Convert_to_Other_uses_the_titled_movie_layout_only_the_root_differs()
    {
        // MediaOrganizer's Other layout == Movie layout ({Title (Year)}/… + <movie> NFO); the service
        // routes Other through LayOutAsMovie into the fallback root. Prove the layout shape here.
        var src = MakeSourceFile("clip.mp4");
        var fallbackRoot = Path.Combine(_work, "home-videos");
        Directory.CreateDirectory(fallbackRoot);

        var (moved, itemDir) = TypeConversionLayout.LayOutAsMovie(fallbackRoot, "My Clip", 2024, new List<string> { src });

        Assert.Equal(Path.Combine(fallbackRoot, "My Clip (2024)"), itemDir);
        Assert.Equal(Path.Combine(itemDir, "My Clip (2024).mp4"), moved[0]);
        Assert.True(File.Exists(Path.Combine(itemDir, "My Clip (2024).nfo")));
    }

    // ── Ghost-folder cleanup after a cross-library move (W-066 trap 1) ──

    [Fact]
    public void Empty_source_folder_is_removed_after_a_move()
    {
        // After a move empties the source container, it is deleted so no ghost folder lingers.
        var sourceRoot = Path.Combine(_work, "movies-a");
        var container = Path.Combine(sourceRoot, "Old Film (2010)");
        Directory.CreateDirectory(container); // empty: its video was already moved out
        var targetRoot = Path.Combine(_work, "movies-b");
        var newItemDir = Path.Combine(targetRoot, "Old Film (2010)");
        Directory.CreateDirectory(newItemDir);

        var outcome = TypeConversionLayout.RemoveEmptyMediaGhostFolder(container, targetRoot, newItemDir, sourceRoot);

        Assert.Equal(TypeConversionLayout.GhostCleanupOutcome.Removed, outcome);
        Assert.False(Directory.Exists(container));
    }

    [Fact]
    public void Source_folder_that_still_holds_MEDIA_is_NOT_removed()
    {
        // A remaining VIDEO file means real content is still there (a sibling episode) — hard block.
        var sourceRoot = Path.Combine(_work, "movies-a");
        var container = Path.Combine(sourceRoot, "Old Show");
        Directory.CreateDirectory(container);
        File.WriteAllText(Path.Combine(container, "sibling episode.mkv"), "still real content");
        var targetRoot = Path.Combine(_work, "movies-b");
        var newItemDir = Path.Combine(targetRoot, "Old Film (2010)");

        var outcome = TypeConversionLayout.RemoveEmptyMediaGhostFolder(container, targetRoot, newItemDir, sourceRoot);

        Assert.Equal(TypeConversionLayout.GhostCleanupOutcome.KeptHasMedia, outcome);
        Assert.True(Directory.Exists(container));
        Assert.True(File.Exists(Path.Combine(container, "sibling episode.mkv")));
    }

    [Fact]
    public void Source_folder_with_only_non_media_residue_IS_removed()
    {
        // WI-004 semantics: "empty" is decided by remaining MEDIA, not by zero entries. A leftover
        // poster/nfo and an emptied "Season 01/" must not keep a ghost Series alive forever.
        var sourceRoot = Path.Combine(_work, "movies-a2");
        var container = Path.Combine(sourceRoot, "Old Film (2010)");
        Directory.CreateDirectory(Path.Combine(container, "Season 01"));
        File.WriteAllText(Path.Combine(container, "poster.jpg"), "residue");
        File.WriteAllText(Path.Combine(container, "tvshow.nfo"), "residue");
        var targetRoot = Path.Combine(_work, "movies-b");
        var newItemDir = Path.Combine(targetRoot, "Old Film (2010)");

        var outcome = TypeConversionLayout.RemoveEmptyMediaGhostFolder(container, targetRoot, newItemDir, sourceRoot);

        Assert.Equal(TypeConversionLayout.GhostCleanupOutcome.Removed, outcome);
        Assert.False(Directory.Exists(container));
        Assert.True(Directory.Exists(sourceRoot), "the source library ROOT must survive cleanup");
    }

    [Fact]
    public void Source_library_ROOT_itself_is_never_removed()
    {
        // Hard guard: if the container IS the library root (loose file directly in the root), refuse.
        var sourceRoot = Path.Combine(_work, "movies-root-guard");
        Directory.CreateDirectory(sourceRoot);
        var targetRoot = Path.Combine(_work, "movies-b");
        var newItemDir = Path.Combine(targetRoot, "Whatever");

        var outcome = TypeConversionLayout.RemoveEmptyMediaGhostFolder(sourceRoot, targetRoot, newItemDir, sourceRoot);

        Assert.Equal(TypeConversionLayout.GhostCleanupOutcome.NothingToDo, outcome);
        Assert.True(Directory.Exists(sourceRoot));
    }

    [Fact]
    public void Destination_folder_is_never_removed_even_if_empty()
    {
        // Safety guard: the container equalling the destination (or under the destination root) must be
        // refused, so the cleanup can never delete freshly-placed files.
        var targetRoot = Path.Combine(_work, "movies-b");
        var newItemDir = Path.Combine(targetRoot, "Old Film (2010)");
        Directory.CreateDirectory(newItemDir);

        // container == destination item dir
        Assert.Equal(
            TypeConversionLayout.GhostCleanupOutcome.NothingToDo,
            TypeConversionLayout.RemoveEmptyMediaGhostFolder(newItemDir, targetRoot, newItemDir, null));
        Assert.True(Directory.Exists(newItemDir));

        // container under the destination ROOT
        var underRoot = Path.Combine(targetRoot, "Something Else");
        Directory.CreateDirectory(underRoot);
        Assert.Equal(
            TypeConversionLayout.GhostCleanupOutcome.NothingToDo,
            TypeConversionLayout.RemoveEmptyMediaGhostFolder(underRoot, targetRoot, newItemDir, null));
        Assert.True(Directory.Exists(underRoot));
    }

    [Fact]
    public void Null_or_missing_container_is_a_safe_no_op()
    {
        Assert.Equal(
            TypeConversionLayout.GhostCleanupOutcome.NothingToDo,
            TypeConversionLayout.RemoveEmptyMediaGhostFolder(null, _targetRoot, _targetRoot, null));
        Assert.Equal(
            TypeConversionLayout.GhostCleanupOutcome.NothingToDo,
            TypeConversionLayout.RemoveEmptyMediaGhostFolder(
                Path.Combine(_work, "does-not-exist"), _targetRoot, _targetRoot, null));
    }
}
