using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Api;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Media;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// The path-keyed → slot-keyed re-key of the download placer, proven the way I-235 demands: the
/// FAILURE is reproduced in the same file, with the same inputs, as the fix.
///
/// <para>THE BUG. <see cref="NaiveMediaPlacer"/> judged "is this target taken?" by testing whether one
/// exact PATH existed. Two files can encode the same <c>(season, episode)</c> identity under different
/// names — <c>Wayside - S01E01.mkv</c> (older build), <c>S01E01 - Foo.mkv</c> (newer build), or a
/// second encode of the same episode — so a path-keyed guard files the second one happily beside the
/// first. Jellyfin then ingests TWO Episode items for one episode (measured on 10.11.11 with providers
/// disabled: it does not merge them into one item with two versions).</para>
///
/// <para>The other two rename paths (<c>TypeConversionLayout</c>, <c>SeasonPackChildBuilder</c>) were
/// re-keyed onto the slot during WI-048; this placer was the last one carrying the path-keyed
/// version.</para>
/// </summary>
public sealed class SlotOccupancyRegressionTests : IDisposable
{
    private readonly string _root;
    private readonly string _seriesRoot;
    private readonly FakeLibraryRootResolver _resolver = new();

    public SlotOccupancyRegressionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jf-slot-" + Guid.NewGuid().ToString("N"));
        _seriesRoot = Path.Combine(_root, "Shows");
        Directory.CreateDirectory(_seriesRoot);
        _resolver.RootByCategory[MediaCategory.Series] = _seriesRoot;
        _resolver.RootByCategory[MediaCategory.Movie] = Path.Combine(_root, "Movies");
        _resolver.RootByCategory[MediaCategory.Other] = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(Path.Combine(_root, "Movies"));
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

    // ── The pure slot primitive ──

    [Theory]
    // The exact pair from the PR #7 report: an older build's name and a newer build's name, same slot.
    [InlineData("Wayside - S01E01.mkv", "S01E01 - Pull My Pigtail.mkv")]
    // Two encodes of one episode, the WI's premise.
    [InlineData("The Sopranos - S02E01.mkv", "The Sopranos - S02E01 - Guy Walks Into a Psychiatrist's Office.mkv")]
    // Descriptive suffix vs bare.
    [InlineData("S01E01.mkv", "Show - S01E01 - Title.mkv")]
    public void Two_differently_named_files_claiming_one_episode_are_detected_as_one_slot(string a, string b)
    {
        var seasonDir = Path.Combine(_seriesRoot, "Show", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, a), "first");

        // Path-keyed thinking says "free" (the exact path b does not exist). Slot-keyed says "taken".
        Assert.False(File.Exists(Path.Combine(seasonDir, b)));
        Assert.NotNull(EpisodeSlots.FindHolder(seasonDir, EpisodeNumberOf(b)));
    }

    [Fact]
    public void An_unoccupied_slot_reads_as_free()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Show", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E01.mkv"), "first");

        Assert.Null(EpisodeSlots.FindHolder(seasonDir, 2));
    }

    [Fact]
    public void A_missing_season_directory_reads_as_free()
        => Assert.Null(EpisodeSlots.FindHolder(Path.Combine(_seriesRoot, "Nope", "Season 01"), 1));

    [Fact]
    public void Non_media_files_never_occupy_a_slot()
    {
        // A sidecar naming the episode must not make the episode look present.
        var seasonDir = Path.Combine(_seriesRoot, "Show", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E01.nfo"), "<episodedetails/>");
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E01.srt"), "subs");

        Assert.Null(EpisodeSlots.FindHolder(seasonDir, 1));
    }

    // ── The regression, end to end through the real placer ──

    /// <summary>
    /// REPRODUCES THE DEFECT ITSELF (I-235: show the failure happening, in the same file, with the
    /// same inputs as the fix — "safe after" alone proves little).
    ///
    /// <para>This runs the OLD path-keyed decision procedure verbatim — <c>File.Exists(target)</c>
    /// followed by <c>SafeFileMove.ResolveUniqueTarget</c>, which is exactly what the placer used to
    /// do — and demonstrates that it reports a TAKEN slot as free and leaves two media files claiming
    /// episode 1. It deliberately does not call the placer, so it keeps documenting the defect after
    /// the placer stopped having it; what it pins is that path-keying is the wrong discriminator, which
    /// is the claim the fix rests on.</para>
    /// </summary>
    [Fact]
    public void PATH_keyed_thinking_reports_an_occupied_slot_as_free_and_produces_two_claimants()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var incumbent = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(incumbent, "the original episode one");
        var incumbentHash = Sha256(incumbent);

        // A newer build renders the SAME episode under a different name.
        var newcomer = Path.Combine(seasonDir, "S01E01 - Pull My Pigtail.mkv");

        // THE DEFECT: the path-keyed guard sees nothing at that exact path and calls the slot free…
        Assert.False(File.Exists(newcomer));
        Assert.Equal(newcomer, SafeFileMove.ResolveUniqueTarget(newcomer));

        // …while the slot-keyed guard, reading the files actually present, correctly says it is taken.
        Assert.Equal(incumbent, EpisodeSlots.FindHolder(seasonDir, 1));

        // Acting on the path-keyed verdict is what produced the reported bug: two media files claiming
        // one episode, which Jellyfin ingests as two Episode rows.
        File.WriteAllText(newcomer, "a second encode of episode one");
        Assert.Equal(2, MediaFilesClaiming(seasonDir, episode: 1).Count);

        // Non-negotiable even here: nothing was overwritten. Asserted by CONTENT HASH, because a
        // same-named file with the wrong bytes passes File.Exists.
        Assert.Equal(incumbentHash, Sha256(incumbent));
    }

    /// <summary>
    /// THE FIX. With slot-keyed occupancy the second claimant is routed to a distinct destination
    /// instead of landing beside the incumbent, so the season folder keeps exactly one file per
    /// episode and Jellyfin sees one Episode row.
    /// </summary>
    [Fact]
    public async Task SLOT_keyed_placement_keeps_one_media_file_per_episode_in_the_season_folder()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var incumbent = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(incumbent, "the original episode one");
        var incumbentHash = Sha256(incumbent);

        var placed = await PlacePreLaidOutAsync(Path.Combine("Wayside", "Season 01", "S01E01 - Pull My Pigtail.mkv"));

        Assert.Single(MediaFilesClaiming(seasonDir, episode: 1));
        Assert.Equal(incumbentHash, Sha256(incumbent));

        // The newcomer still exists somewhere — routed, never dropped and never merged.
        var newcomer = placed.Single(p => p.EndsWith(".mkv", StringComparison.Ordinal));
        Assert.True(File.Exists(newcomer));
        Assert.NotEqual(Path.GetDirectoryName(incumbent), Path.GetDirectoryName(newcomer));
    }

    [Fact]
    public async Task A_first_and_only_download_is_completely_unaffected()
    {
        // The non-negotiable: a series nobody has must behave exactly as before — same folder, same
        // name, no routing, no suffix.
        var relative = Path.Combine("Brand New Show", "Season 01", "Brand New Show - S01E01.mkv");

        var placed = await PlacePreLaidOutAsync(relative);

        Assert.Equal(Path.Combine(_seriesRoot, relative), placed.Single(p => p.EndsWith(".mkv", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_second_DIFFERENT_episode_still_lands_beside_its_sibling()
    {
        // Occupancy is per-slot, not per-series: episode 2 must not be routed away just because
        // episode 1 exists. This is the test that stops "route on collision" becoming "route always".
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Wayside - S01E01.mkv"), "one");

        var placed = await PlacePreLaidOutAsync(Path.Combine("Wayside", "Season 01", "Wayside - S01E02.mkv"));

        Assert.Equal(
            Path.Combine(seasonDir, "Wayside - S01E02.mkv"),
            placed.Single(p => p.EndsWith(".mkv", StringComparison.Ordinal)));
    }

    // ── The move/re-file path: the REFUSE disposition, and the parity that matters ──

    /// <summary>
    /// PARITY, stated as an executable claim so it cannot decay back into "was this decided or just
    /// unfinished?" — the question this work item inherited and could not answer from the artifact.
    ///
    /// <para>ONE policy, TWO dispositions. Both paths judge occupancy with the same primitive
    /// (<see cref="EpisodeSlots"/>) and both honour never-overwrite. They diverge ONLY in the action:
    /// an unattended download REROUTES (nobody named a destination and there is nobody to ask), a
    /// user-initiated re-file REFUSES (the caller named the destination and has three ways to say what
    /// they actually meant). Reasoning in full on <see cref="OccupiedSlotRouting"/>.</para>
    ///
    /// <para>The same on-disk situation is presented to both paths in one test, so a future change that
    /// quietly makes them agree — in either direction — fails here rather than being discovered by a
    /// user whose re-file silently produced a series they did not ask for.</para>
    /// </summary>
    [Fact]
    public async Task Both_paths_see_one_occupied_slot_and_diverge_only_in_DISPOSITION()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var incumbent = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(incumbent, "the original episode one");
        var incumbentHash = Sha256(incumbent);

        // Both paths agree the slot is TAKEN — same primitive, same verdict.
        Assert.Equal(incumbent, EpisodeSlots.FindHolder(seasonDir, 1));

        // DOWNLOAD ⇒ reroutes: the payload lands, in a different folder.
        var placed = await PlacePreLaidOutAsync(Path.Combine("Wayside", "Season 01", "S01E01 - Pull My Pigtail.mkv"));
        var routed = placed.Single(p => p.EndsWith(".mkv", StringComparison.Ordinal));
        Assert.True(File.Exists(routed));
        Assert.NotEqual(Path.GetDirectoryName(incumbent), Path.GetDirectoryName(routed));

        // MOVE ⇒ refuses: nothing lands anywhere, the source stays exactly where it was.
        var source = StageLooseFile("S01E01 - Pull My Pigtail.mkv");
        var sourceHash = Sha256(source);
        Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { source }));
        Assert.True(File.Exists(source));
        Assert.Equal(sourceHash, Sha256(source));

        // Never-overwrite holds on BOTH paths, asserted by CONTENT HASH — a same-named file with the
        // wrong bytes passes File.Exists and would make this test a coincidence rather than an oracle.
        Assert.Equal(incumbentHash, Sha256(incumbent));
        Assert.Single(MediaFilesClaiming(seasonDir, episode: 1));
    }

    /// <summary>
    /// The refusal must be SLOT-keyed on this path too: an incumbent written by an older build under a
    /// different file name still blocks. A path-keyed refusal would let this through and produce the
    /// duplicate-Episode-row bug via the move path instead of the download path.
    /// </summary>
    [Fact]
    public void MOVE_path_refuses_a_DIFFERENTLY_NAMED_holder_of_the_same_slot()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var incumbent = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(incumbent, "the original episode one");

        var source = StageLooseFile("S01E01 - Pull My Pigtail.mkv");

        // The target path the layout would compute does NOT exist — path-keyed thinking says "free".
        Assert.False(File.Exists(Path.Combine(seasonDir, "S01E01 - Pull My Pigtail.mkv")));

        var ex = Assert.Throws<FileCollisionException>(() => TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { source }));

        Assert.Contains(incumbent, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A refusal is only coherent if it names a way past itself. This pins that the message states the
    /// holder and that nothing moved — the parts that are pure TEXT and can only be asserted as text.
    ///
    /// <para>The escapes it names are NOT asserted here, deliberately. See
    /// <see cref="Every_knob_the_refusal_names_exists_on_every_endpoint_that_can_emit_it"/> — asserting
    /// that the message CONTAINS the word "LibraryId" is what let a real defect ship.</para>
    /// </summary>
    [Fact]
    public void The_refusal_names_the_holder_and_says_nothing_moved()
    {
        var message = OccupiedSlotRouting.DescribeRefusal("Wayside", 1, 1, "/tv/Wayside/Season 01/x.mkv");

        Assert.Contains("/tv/Wayside/Season 01/x.mkv", message, StringComparison.Ordinal);
        Assert.Contains("S01E01", message, StringComparison.Ordinal);
        Assert.Contains("moved NOTHING", message, StringComparison.Ordinal);
        Assert.Contains("Wayside (2)", message, StringComparison.Ordinal);      // what downloads do instead
    }

    /// <summary>
    /// THE REAL INVARIANT: every knob the refusal tells the user to retry with must actually EXIST on
    /// every request DTO that can receive that retry.
    ///
    /// <para><b>Why this test is shaped like this.</b> Its predecessor asserted
    /// <c>Assert.Contains("LibraryId", message)</c> — i.e. that the TEXT mentioned the word. It passed
    /// green while <see cref="ConvertTypeRequest"/> had no <c>LibraryId</c> property at all, so a test
    /// literally named "...every escape the endpoint offers" was certifying an escape the endpoint did
    /// not offer. Verified live: sending <c>LibraryId</c> to <c>ConvertType</c> returned HTTP 202 with
    /// the value silently discarded (ASP.NET drops unknown JSON properties) and the item filed into the
    /// default root — a success response that overrode a stated intent, which is precisely what the
    /// refusal exists to prevent. That is W-106 in its purest form: an invariant keyed on a generated
    /// message that asserted the WORDS instead of the CAPABILITY they describe. Asserting text against
    /// text is a tautology; the message and the assertion were derived from the same belief, so nothing
    /// could ever contradict them.</para>
    ///
    /// <para><b>Why it derives the knob list instead of hardcoding one.</b> A hardcoded list of escapes
    /// would need updating in lockstep with the message — the same coupling that failed. Instead the
    /// vocabulary IS the union of both DTOs' property names, so the test maintains itself: name a knob
    /// in the message that only one caller has, and this fails. The message may safely describe shared
    /// POLICY; it may not describe per-caller KNOBS, and this is what enforces that distinction.</para>
    /// </summary>
    [Fact]
    public void Every_knob_the_refusal_names_exists_on_every_endpoint_that_can_emit_it()
    {
        // Both callers of DescribeRefusal: the item-scoped convert and the job-scoped re-file. One
        // shared message; if it names a knob, BOTH must honour it.
        var callers = new[] { typeof(ConvertTypeRequest), typeof(ReclassifyJobRequest) };

        var message = OccupiedSlotRouting.DescribeRefusal("Wayside", 1, 1, "/tv/Wayside/Season 01/x.mkv");

        var knobVocabulary = callers
            .SelectMany(t => t.GetProperties().Select(p => p.Name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var namedByMessage = knobVocabulary
            .Where(name => message.Contains(name, StringComparison.Ordinal))
            .ToList();

        // Guard against a vacuous pass: if the message stopped naming ANY knob, the loop below would
        // succeed trivially while the refusal had quietly become "stuck" with no way past it.
        Assert.NotEmpty(namedByMessage);

        foreach (var caller in callers)
        {
            var offered = caller.GetProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

            foreach (var knob in namedByMessage)
            {
                Assert.True(
                    offered.Contains(knob),
                    $"The occupied-slot refusal tells the caller to retry with '{knob}', but "
                    + $"{caller.Name} has no such property — so that advice is unfollowable on that "
                    + "endpoint, and (because unknown JSON properties bind silently) following it "
                    + "yields a 202 with the value discarded. Either add the property or stop naming "
                    + "it in the shared message.");
            }
        }
    }

    [Fact]
    public void The_escape_the_refusal_recommends_actually_works()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        var incumbent = Path.Combine(seasonDir, "Wayside - S01E01.mkv");
        File.WriteAllText(incumbent, "the original episode one");
        var incumbentHash = Sha256(incumbent);

        var source = StageLooseFile("S01E01 - Pull My Pigtail.mkv");

        // Escape 1 — "this is a different episode": an explicit Season/Episode is honoured.
        var (moved, _) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside", null, new List<string> { source }, declaredSeason: 1, declaredFirstEpisode: 2);
        Assert.Equal(Path.Combine(seasonDir, "S01E02 - Pull My Pigtail.mkv"), moved.Single());

        // Escape 2 — "this is a different show": a different SeriesName is a different folder.
        var second = StageLooseFile("S01E01 - Pull My Pigtail.mkv");
        var (moved2, _) = TypeConversionLayout.LayOutAsSeries(
            _seriesRoot, "Wayside (US)", null, new List<string> { second });
        Assert.StartsWith(Path.Combine(_seriesRoot, "Wayside (US)"), moved2.Single(), StringComparison.Ordinal);

        Assert.Equal(incumbentHash, Sha256(incumbent));
    }

    /// <summary>
    /// The move path's own non-negotiable: an UNNUMBERED source makes no claim on any slot, so it must
    /// still join the existing series as the next free episode rather than being routed aside. This is
    /// the test that stops "refuse on collision" from being mistaken for "refuse whenever the series
    /// folder exists" — the move path's normal, overwhelmingly common case must stay untouched.
    /// </summary>
    [Fact]
    public void An_unnumbered_source_still_joins_the_existing_series_as_the_next_episode()
    {
        var seasonDir = Path.Combine(_seriesRoot, "Wayside", "Season 01");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Wayside - S01E01.mkv"), "one");

        var source = StageLooseFile("some clip.mkv");
        var (moved, _) = TypeConversionLayout.LayOutAsSeries(_seriesRoot, "Wayside", null, new List<string> { source });

        Assert.Equal(Path.Combine(seasonDir, "S01E02 - some clip.mkv"), moved.Single());
    }

    // ── helpers ──

    /// <summary>Writes a loose source file outside the library, as a re-file's input.</summary>
    private string StageLooseFile(string fileName)
    {
        var dir = Path.Combine(_root, "incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        File.WriteAllText(path, "a second encode of episode one");
        return path;
    }

    private async Task<IReadOnlyList<string>> PlacePreLaidOutAsync(string stagingRelativePath)
    {
        var staging = Path.Combine(_root, "staging-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(staging, stagingRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "incoming payload bytes");

        var placer = new NaiveMediaPlacer(_resolver);
        var result = new DownloadResult
        {
            Files = new[] { file },
            Metadata = new MediaMetadata { Category = MediaCategory.Series, Title = "x" },
            PreLaidOut = true,
        };

        var placement = await placer.PlaceAsync(result, staging, null, MediaCategory.Series, CancellationToken.None);
        return placement.FinalPaths;
    }

    private static List<string> MediaFilesClaiming(string seasonDir, int episode)
        => Directory.Exists(seasonDir)
            ? Directory.EnumerateFiles(seasonDir)
                .Where(f => f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
                .Where(f => EpisodeNumberOf(Path.GetFileName(f)) == episode)
                .ToList()
            : new List<string>();

    private static int EpisodeNumberOf(string fileName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(fileName, @"[Ss]\d{1,4}[Ee](\d{1,3})");
        return m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
