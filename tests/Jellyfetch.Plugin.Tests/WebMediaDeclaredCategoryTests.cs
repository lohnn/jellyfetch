using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Download.WebMedia;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// The LAYOUT half of the declared-category seam (contract #3) for the web-media backend.
///
/// <para>WHAT BUG THESE PIN. A live A/B on a real Jellyfin proved the declaration reached the library
/// ROOT — a declared-Series URL went to the tvshows library — but this backend still produced a
/// MOVIE-shaped pre-laid-out tree (<c>Title (Year)/Title (Year).mp4</c> + a <c>&lt;movie&gt;</c> NFO).
/// Since the placer moves a pre-laid-out tree VERBATIM by design (I-125), the result was a movie folder
/// sitting inside the TV Shows library, which Jellyfin ingested as a series containing exactly one
/// episode. Root-only honouring is half a fix; these tests hold the other half in place.</para>
///
/// <para>The mirror case is pinned too (declared Movie over a probed Series), because it is the same
/// defect with the categories swapped: it would move a <c>{Series}/Season NN/</c> tree into Movies.</para>
/// </summary>
public class WebMediaDeclaredCategoryTests
{
    private static readonly MediaOrganizer Organizer = new();

    // ── Auto: the common path, which must not move a byte ──

    [Fact]
    public void Auto_is_the_identity_function()
    {
        // Not merely "equivalent" — the SAME instance, so no declared-category code can ever perturb an
        // undeclared download. This is the overwhelmingly common case (the app defaults to Auto).
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "Me at the zoo", Year = 2005 };

        var result = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Auto, "Some Playlist", 7);

        Assert.Same(probed, result);
    }

    [Fact]
    public void A_declaration_that_agrees_with_the_probe_changes_nothing()
    {
        // The probe already knows more than the declaration does (episode title, real S/E), so agreeing
        // must not trigger the reconstruction path and downgrade that.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series,
            Title = "Igenkännandet",
            SeriesName = "Pojken i grannhuset",
            SeasonNumber = 2,
            EpisodeNumber = 4,
        };

        var result = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "Ignored Playlist", 99);

        Assert.Same(probed, result);
    }

    [Fact]
    public void Auto_probed_as_Auto_still_lays_out_as_Other()
    {
        // Guard the double-Auto corner: no declaration and a probe that never set a category must not be
        // mistaken for "agrees", and must keep the historical Auto ⇒ Other titled layout.
        var probed = new MediaMetadata { Category = MediaCategory.Auto, Title = "Clip" };

        var plan = Organizer.Plan(MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Auto, null, null));

        Assert.Equal(MediaCategory.Other, plan.Category);
        Assert.Equal("Clip", plan.FileStem);
    }

    // ── Declared Series over a probe that said Movie / Other ──

    [Fact]
    public void Declared_Series_turns_a_probed_Other_web_video_into_an_episode()
    {
        // The exact live-observed failure: yt-dlp classifies a plain video Other, the user declared
        // Series. Before the fix this produced "declared-probe (2026)/declared-probe (2026).mp4".
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "declared-probe", Year = 2026 };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, null);
        var plan = Organizer.Plan(meta);

        Assert.Equal(MediaCategory.Series, meta.Category);
        // All we know about a lone video is its own title, so it becomes a one-episode series named
        // after itself — an honest shape, not a fabricated series name.
        Assert.Equal("declared-probe", meta.SeriesName);
        Assert.Equal(1, meta.SeasonNumber);
        Assert.Equal(1, meta.EpisodeNumber);
        Assert.Equal("declared-probe/Season 01/declared-probe S01E01.mp4", plan.VideoRelativePath(".mp4"));
        Assert.Equal("declared-probe/tvshow.nfo", plan.TvShowNfoRelativePath);
    }

    [Fact]
    public void Declared_Series_over_a_probed_Movie_keeps_the_probes_own_series_name()
    {
        // svtplay-dl called it a standalone film; the user says it is an episode. The film's own name is
        // the best series name available — and the year the probe found must not leak into a series stem.
        var probed = new MediaMetadata { Category = MediaCategory.Movie, Title = "Son", Year = 2025 };

        var plan = Organizer.Plan(MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, null, null));

        Assert.Equal("Son/Season 01/Son S01E01.mp4", plan.VideoRelativePath(".mp4"));
    }

    [Fact]
    public void Declared_Series_never_overrides_a_real_probe_episode_number()
    {
        // Authority order: the declaration selects the KIND, the probe supplies the NUMBER. A real
        // <episode> from svtplay-dl outranks both the positional ordinal and the S01E01 floor.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Movie, // probe got the kind wrong but the numbers right
            Title = "Avsnitt 6",
            SeasonNumber = 2,
            EpisodeNumber = 6,
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "Some Show", resolveOrdinal: 3);

        Assert.Equal(2, meta.SeasonNumber);
        Assert.Equal(6, meta.EpisodeNumber);
    }

    [Fact]
    public void Declared_Series_preserves_the_SVT_year_as_season_verbatim()
    {
        // SVT quirk (I-118): <season> is sometimes the production YEAR. It is preserved verbatim
        // everywhere else in this plugin, so the declaration path must not "helpfully" normalize it to 1.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Movie, Title = "Avsnitt 2", SeasonNumber = 2024, EpisodeNumber = 2,
        };

        var plan = Organizer.Plan(MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "Show", null));

        Assert.Equal("Show/Season 2024/Show S2024E02.mp4", plan.VideoRelativePath(".mp4"));
    }

    // ── The group fan-out: N children of ONE series ──

    [Fact]
    public void A_declared_Series_playlist_makes_every_child_an_episode_of_one_series()
    {
        // The whole point of the group title riding on each child's payload. Each child probes as its own
        // Other-classified video with its own title; without the container name they would become N
        // one-episode series instead of one N-episode series.
        var children = new[]
        {
            (Probed: new MediaMetadata { Category = MediaCategory.Other, Title = "Pilot" }, Ordinal: (int?)1),
            (Probed: new MediaMetadata { Category = MediaCategory.Other, Title = "Second" }, Ordinal: (int?)2),
            (Probed: new MediaMetadata { Category = MediaCategory.Other, Title = "Third" }, Ordinal: (int?)3),
        };

        var paths = children
            .Select(c => Organizer
                .Plan(MediaOrganizer.ApplyDeclaration(c.Probed, MediaCategory.Series, "Min Serie", c.Ordinal))
                .VideoRelativePath(".mp4"))
            .ToList();

        Assert.Equal(
            new[]
            {
                "Min Serie/Season 01/Min Serie S01E01.mp4",
                "Min Serie/Season 01/Min Serie S01E02.mp4",
                "Min Serie/Season 01/Min Serie S01E03.mp4",
            },
            paths);

        // DISTINCTNESS is the property that actually matters. Two children rendering to one path do not
        // lose bytes (the placer uses UniqueSuffix for media), but they land as "S01E01.mp4" +
        // "S01E01 (1).mp4" with both NFOs claiming episode 1 — Jellyfin then shows one episode with a
        // duplicate version instead of two episodes, and the ordering is unrecoverable from disk.
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_childs_own_title_is_the_episode_name_not_the_series_name()
    {
        // The container title wins for the SERIES, the child's title stays the EPISODE title — so the
        // name the user recognizes survives into the NFO even when the number is only positional.
        var probed = new MediaMetadata { Category = MediaCategory.Other, Title = "Andra avsnittet" };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "Programmet", 2);

        Assert.Equal("Programmet", meta.SeriesName);
        Assert.Equal("Andra avsnittet", meta.Title);
    }

    [Fact]
    public void The_probes_series_name_outranks_the_container_title()
    {
        // svtplay-dl's <showtitle> keeps Swedish diacritics; the resolve-time container label can be an
        // ASCII-folded URL slug. When both exist the probe's is the better fact.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Movie, Title = "Avsnitt 1", SeriesName = "En oväntad förmögenhet",
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Series, "En ovantad formogenhet", 1);

        Assert.Equal("En oväntad förmögenhet", meta.SeriesName);
    }

    // ── The mirror: declared Movie/Other over a probed Series ──

    [Fact]
    public void Declared_Movie_over_a_probed_Series_produces_a_titled_folder_not_a_season_tree()
    {
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series,
            Title = "Avsnitt 2",
            SeriesName = "Dokumentären",
            SeasonNumber = 1,
            EpisodeNumber = 2,
            Year = 2024,
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Movie, null, null);
        var plan = Organizer.Plan(meta);

        Assert.Equal(MediaCategory.Movie, plan.Category);
        Assert.Null(plan.TvShowNfoRelativePath);
        Assert.DoesNotContain("Season", plan.RelativeDirectory, StringComparison.Ordinal);

        // Series identity is dropped so the app cannot show "S01E02" for something filed as a movie.
        Assert.Null(meta.SeriesName);
        Assert.Null(meta.SeasonNumber);
        Assert.Null(meta.EpisodeNumber);

        // "Avsnitt 2 (2024)" alone would be an unidentifiable movie folder, so the two facts we hold are
        // COMPOSED. No third fact is invented.
        Assert.Equal("Dokumentären - Avsnitt 2 (2024)/Dokumentären - Avsnitt 2 (2024).mp4",
            plan.VideoRelativePath(".mp4"));
    }

    [Fact]
    public void Composition_does_not_duplicate_a_title_that_already_equals_the_series_name()
    {
        // svtplay-dl falls back to <showtitle> for <title> when it omits the episode name, so the two can
        // be identical — "Show - Show" would be a silly folder.
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series, Title = "Kaarina Kaikkonen", SeriesName = "Kaarina Kaikkonen",
        };

        var meta = MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Movie, null, null);

        Assert.Equal("Kaarina Kaikkonen", meta.Title);
    }

    [Fact]
    public void Declared_Other_over_a_probed_Series_also_drops_the_season_tree()
    {
        var probed = new MediaMetadata
        {
            Category = MediaCategory.Series, Title = "Klipp", SeriesName = "Kanalen", SeasonNumber = 1, EpisodeNumber = 9,
        };

        var plan = Organizer.Plan(MediaOrganizer.ApplyDeclaration(probed, MediaCategory.Other, null, null));

        Assert.Equal(MediaCategory.Other, plan.Category);
        Assert.Null(plan.TvShowNfoRelativePath);
        Assert.Equal("Kanalen - Klipp/Kanalen - Klipp.mp4", plan.VideoRelativePath(".mp4"));
    }

    // ── The NFO must agree with the filename ──

    [Fact]
    public void A_declaration_driven_episode_nfo_is_episodedetails_and_matches_the_filename()
    {
        // Jellyfin's NFO reader outranks the filename, so an <episode> that disagrees with the SxxEyy we
        // just wrote would make Jellyfin contradict the file we named.
        var meta = MediaOrganizer.ApplyDeclaration(
            new MediaMetadata { Category = MediaCategory.Movie, Title = "Son", Year = 2025 },
            MediaCategory.Series,
            "Sonserien",
            resolveOrdinal: 3);

        var xml = XDocument.Parse(Organizer.BuildEpisodeNfo(meta, plot: "En plot.", aired: "2025-01-02"));
        var root = xml.Root!;

        Assert.Equal("episodedetails", root.Name.LocalName);
        Assert.Equal("Son", root.Element("title")!.Value);
        Assert.Equal("Sonserien", root.Element("showtitle")!.Value);
        Assert.Equal("1", root.Element("season")!.Value);
        Assert.Equal("3", root.Element("episode")!.Value);

        // Free-text metadata svtplay-dl already provided is carried over, never fabricated or dropped.
        Assert.Equal("En plot.", root.Element("plot")!.Value);
        Assert.Equal("2025-01-02", root.Element("aired")!.Value);
    }

    [Fact]
    public void Episode_nfo_omits_carried_fields_that_were_absent()
    {
        var meta = new MediaMetadata
        {
            Category = MediaCategory.Series, Title = "x", SeriesName = "y", SeasonNumber = 1, EpisodeNumber = 2,
        };

        var root = XDocument.Parse(Organizer.BuildEpisodeNfo(meta, plot: null, aired: "   ")).Root!;

        Assert.Null(root.Element("plot"));
        Assert.Null(root.Element("aired"));
    }

    // ── End-to-end through the REAL placer: staging tree → on-disk library ──

    [Fact]
    public async Task Declared_Series_lands_as_a_series_tree_inside_the_tvshows_root()
    {
        // The full live-observed scenario, minus the network: probe says Other, user declared Series, the
        // real NaiveMediaPlacer moves the pre-laid-out tree verbatim. Before the fix this produced
        // "<tvshows>/declared-probe (2026)/declared-probe (2026).mp4" — a movie folder in a TV library.
        using var fx = new PlacerFixture();

        var meta = MediaOrganizer.ApplyDeclaration(
            new MediaMetadata { Category = MediaCategory.Other, Title = "declared-probe", Year = 2026 },
            MediaCategory.Series,
            groupTitle: null,
            resolveOrdinal: null);

        var finalPaths = await fx.LayOutAndPlaceAsync(meta, declaredCategory: MediaCategory.Series);
        var video = finalPaths.Single(p => p.EndsWith(".mp4", StringComparison.Ordinal));

        Assert.Equal(
            Path.Combine(fx.SeriesRoot, "declared-probe", "Season 01", "declared-probe S01E01.mp4"),
            video);
        Assert.DoesNotContain(fx.MoviesRoot, video);

        // A series-level tvshow.nfo is what makes Jellyfin treat the folder as a show rather than
        // guessing from one file.
        Assert.Contains(Path.Combine(fx.SeriesRoot, "declared-probe", "tvshow.nfo"), finalPaths);
    }

    [Fact]
    public async Task Declared_Movie_lands_as_a_titled_folder_inside_the_movies_root()
    {
        using var fx = new PlacerFixture();

        var meta = MediaOrganizer.ApplyDeclaration(
            new MediaMetadata
            {
                Category = MediaCategory.Series,
                Title = "Avsnitt 1",
                SeriesName = "Filmen",
                SeasonNumber = 1,
                EpisodeNumber = 1,
                Year = 2024,
            },
            MediaCategory.Movie,
            groupTitle: null,
            resolveOrdinal: null);

        var finalPaths = await fx.LayOutAndPlaceAsync(meta, declaredCategory: MediaCategory.Movie);
        var video = finalPaths.Single(p => p.EndsWith(".mp4", StringComparison.Ordinal));

        Assert.Equal(
            Path.Combine(fx.MoviesRoot, "Filmen - Avsnitt 1 (2024)", "Filmen - Avsnitt 1 (2024).mp4"),
            video);
        Assert.DoesNotContain("Season 01", video, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Three_declared_Series_children_land_as_three_episodes_of_one_show()
    {
        // Independent jobs, independent staging dirs, independent placements — exactly how the core runs
        // a resolve-time fan-out. The proof that matters: all three files survive in ONE season folder.
        using var fx = new PlacerFixture();

        var titles = new[] { "Pilot", "Second", "Third" };
        var placed = new List<string>();
        for (var i = 0; i < titles.Length; i++)
        {
            var meta = MediaOrganizer.ApplyDeclaration(
                new MediaMetadata { Category = MediaCategory.Other, Title = titles[i] },
                MediaCategory.Series,
                groupTitle: "Min Serie",
                resolveOrdinal: i + 1);

            var paths = await fx.LayOutAndPlaceAsync(meta, MediaCategory.Series);
            placed.AddRange(paths.Where(p => p.EndsWith(".mp4", StringComparison.Ordinal)));
        }

        var seasonDir = Path.Combine(fx.SeriesRoot, "Min Serie", "Season 01");
        Assert.Equal(3, Directory.GetFiles(seasonDir, "*.mp4").Length);
        Assert.Equal(3, placed.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(Path.Combine(seasonDir, "Min Serie S01E02.mp4"), placed);
    }

    /// <summary>
    /// Temp movies/tvshows roots plus the REAL <see cref="NaiveMediaPlacer"/>, laying out through the
    /// real <see cref="MediaOrganizer"/> the same way <c>WebMediaDownloadHandler.LayOut</c> does.
    /// </summary>
    private sealed class PlacerFixture : IDisposable
    {
        private readonly string _root;
        private readonly FakeLibraryRootResolver _resolver = new();
        private readonly NaiveMediaPlacer _placer;
        private readonly MediaOrganizer _organizer = new();

        public PlacerFixture()
        {
            _root = Path.Combine(Path.GetTempPath(), "jf-decl-" + Guid.NewGuid().ToString("N"));
            MoviesRoot = Path.Combine(_root, "Movies");
            SeriesRoot = Path.Combine(_root, "Shows");
            Directory.CreateDirectory(MoviesRoot);
            Directory.CreateDirectory(SeriesRoot);
            _resolver.RootByCategory[MediaCategory.Series] = SeriesRoot;
            _resolver.RootByCategory[MediaCategory.Movie] = MoviesRoot;
            _resolver.RootByCategory[MediaCategory.Other] = MoviesRoot;
            _placer = new NaiveMediaPlacer(_resolver);
        }

        public string MoviesRoot { get; }

        public string SeriesRoot { get; }

        public async Task<IReadOnlyList<string>> LayOutAndPlaceAsync(MediaMetadata meta, MediaCategory? declaredCategory)
        {
            var staging = Path.Combine(_root, "staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            var plan = _organizer.Plan(meta);
            var files = new List<string>();

            var video = Path.Combine(staging, plan.VideoRelativePath(".mp4").Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(video)!);
            await File.WriteAllTextAsync(video, "fake video bytes");
            files.Add(video);

            var nfo = Path.Combine(staging, plan.NfoRelativePath().Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllTextAsync(nfo, _organizer.BuildNfo(meta));
            files.Add(nfo);

            if (plan.TvShowNfoRelativePath is { } tvshowRel && meta.SeriesName is { Length: > 0 } series)
            {
                var tvshow = Path.Combine(staging, tvshowRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(tvshow)!);
                await File.WriteAllTextAsync(tvshow, _organizer.BuildTvShowNfo(series));
                files.Add(tvshow);
            }

            var result = new DownloadResult { Files = files, Metadata = meta, PreLaidOut = true };
            var placement = await _placer.PlaceAsync(result, staging, null, declaredCategory, CancellationToken.None);
            return placement.FinalPaths;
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
    }
}
