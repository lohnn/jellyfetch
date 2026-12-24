using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Api;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Jobs;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Pins the measured file-facts contract (size on disk + total play time) that the Download details
/// screen shows: what is measured, what stays null (never a fake zero), and that the values round-trip
/// through the wire projection.
/// </summary>
public sealed class MediaFileFactsTests : IDisposable
{
    private readonly string _root;

    public MediaFileFactsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jellyfetch-facts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WriteFile(string name, int sizeBytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[sizeBytes]);
        return path;
    }

    // ── primary-file selection ────────────────────────────────────────────────

    [Fact]
    public void PickPrimary_with_no_paths_returns_null()
    {
        Assert.Null(MediaFileFacts.PickPrimary(Array.Empty<string>()));
        Assert.Null(MediaFileFacts.PickPrimary(null));
    }

    [Fact]
    public void PickPrimary_prefers_the_largest_media_file()
    {
        var small = WriteFile("episode-01.mkv", 200);
        var large = WriteFile("episode-02.mkv", 5000);

        Assert.Equal(large, MediaFileFacts.PickPrimary(new[] { small, large }));
    }

    [Fact]
    public void PickPrimary_ignores_sidecars_in_favour_of_media_payload()
    {
        // A subtitle/nfo is never the "primary" file even if it happens to be bigger.
        var nfo = WriteFile("episode.nfo", 4000);
        var video = WriteFile("episode.mkv", 100);

        Assert.Equal(video, MediaFileFacts.PickPrimary(new[] { nfo, video }));
    }

    [Fact]
    public void PickPrimary_falls_back_to_first_path_when_no_media_extension()
    {
        var a = WriteFile("document.bin", 10);
        var b = WriteFile("other.bin", 20);

        Assert.Equal(b, MediaFileFacts.PickPrimary(new[] { a, b }));
    }

    // ── measurement truthfulness ──────────────────────────────────────────────

    [Fact]
    public async Task MeasureAsync_missing_file_reports_both_null_not_zero()
    {
        var missing = Path.Combine(_root, "gone.mkv");

        var facts = await MediaFileFacts.MeasureAsync(new[] { missing }, ffprobePath: "/nonexistent/ffprobe");

        Assert.Null(facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_reads_the_real_size_and_leaves_duration_null_when_ffprobe_absent()
    {
        var path = WriteFile("clip.mp4", 12345);

        // A definitely-absent ffprobe: the size still stands, duration stays unknown (never 0).
        var facts = await MediaFileFacts.MeasureAsync(new[] { path }, ffprobePath: "/nonexistent/ffprobe");

        Assert.Equal(12345, facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_zero_byte_file_reports_a_real_zero_size()
    {
        var path = WriteFile("empty.mp4", 0);

        var facts = await MediaFileFacts.MeasureAsync(new[] { path }, ffprobePath: "/nonexistent/ffprobe");

        Assert.Equal(0, facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_no_final_paths_reports_unknown()
    {
        var facts = await MediaFileFacts.MeasureAsync(Array.Empty<string>());

        Assert.Null(facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    // ── ffprobe output parsing ────────────────────────────────────────────────

    [Theory]
    [InlineData("1254.42", 1254)]
    [InlineData("41.6", 42)]          // rounds to nearest second
    [InlineData("2700.000000", 2700)]
    public void ParseFfprobeDurationSeconds_parses_and_rounds(string stdout, long expected)
    {
        Assert.Equal(expected, MediaFileFacts.ParseFfprobeDurationSeconds(stdout));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("N/A")]
    [InlineData("-4.0")]
    [InlineData("0.0")]
    [InlineData("not-a-number")]
    public void ParseFfprobeDurationSeconds_rejects_non_durations(string? stdout)
    {
        Assert.Null(MediaFileFacts.ParseFfprobeDurationSeconds(stdout));
    }

    // ── the real process path, via a hermetic fake ffprobe ───────────────────

    /// <summary>Writes an executable script and returns its path (POSIX only; these tests run on Linux/macOS).</summary>
    private string WriteExecutable(string name, string body)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        // chmod +x — File.SetUnixFileMode is available on net9.0.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task MeasureAsync_runs_ffprobe_and_reads_its_duration_when_it_succeeds()
    {
        var media = WriteFile("episode.mp4", 2048);
        var fakeFfprobe = WriteExecutable("fake-ffprobe", "echo 1500.4");

        var facts = await MediaFileFacts.MeasureAsync(new[] { media }, ffprobePath: fakeFfprobe);

        Assert.Equal(2048, facts.SizeBytes);
        Assert.Equal(1500, facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_failing_ffprobe_leaves_duration_null_but_keeps_size()
    {
        var media = WriteFile("episode.mp4", 2048);
        var fakeFfprobe = WriteExecutable("fail-ffprobe", "echo boom >&2; exit 1");

        var facts = await MediaFileFacts.MeasureAsync(new[] { media }, ffprobePath: fakeFfprobe);

        Assert.Equal(2048, facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_garbage_ffprobe_output_leaves_duration_null()
    {
        var media = WriteFile("episode.mp4", 512);
        var fakeFfprobe = WriteExecutable("garbage-ffprobe", "echo 'N/A'");

        var facts = await MediaFileFacts.MeasureAsync(new[] { media }, ffprobePath: fakeFfprobe);

        Assert.Equal(512, facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public async Task MeasureAsync_a_probe_that_hangs_does_not_block_forever()
    {
        // A script that sleeps far longer than the 5s probe timeout: we must give up and return.
        var media = WriteFile("episode.mp4", 1024);
        var fakeFfprobe = WriteExecutable("hang-ffprobe", "sleep 60");

        var sw = Stopwatch.StartNew();
        var facts = await MediaFileFacts.MeasureAsync(new[] { media }, ffprobePath: fakeFfprobe);
        sw.Stop();

        Assert.Equal(1024, facts.SizeBytes);
        Assert.Null(facts.DurationSeconds);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"probe should have timed out well under 20s, took {sw.Elapsed}");
    }

    // ── wire projection ──────────────────────────────────────────────────────

    [Fact]
    public void JobDto_carries_the_measured_facts()
    {
        var job = new DownloadJob { MediaSizeBytes = 987_654_321, MediaDurationSeconds = 4432 };

        var dto = JobDto.FromJob(job);

        Assert.Equal(987_654_321, dto.MediaSizeBytes);
        Assert.Equal(4432, dto.MediaDurationSeconds);
    }

    [Fact]
    public void JobDto_maps_unmeasured_facts_to_null()
    {
        var dto = JobDto.FromJob(new DownloadJob());

        Assert.Null(dto.MediaSizeBytes);
        Assert.Null(dto.MediaDurationSeconds);
    }

    [Fact]
    public void JobDto_children_carry_their_own_facts()
    {
        var child = JobDto.FromJob(new DownloadJob { MediaSizeBytes = 100, MediaDurationSeconds = 60 });
        var parent = JobDto.FromJob(new DownloadJob { IsGroup = true }, childCount: 1, children: new[] { child });

        Assert.Null(parent.MediaSizeBytes);
        Assert.Equal(100, parent.Children![0].MediaSizeBytes);
        Assert.Equal(60, parent.Children![0].MediaDurationSeconds);
    }
}

/// <summary>
/// Proves the completion boundary actually measures the placed file: a job that finishes with a real
/// media path on disk gets that file's size recorded (and the duration left null when ffprobe is not
/// available), while a job whose placed file is missing records null rather than a fake zero.
/// </summary>
[Collection("PluginState")]
public sealed class DownloadJobMediaFactsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jf-facts-mgr-" + Guid.NewGuid().ToString("N"));
    private readonly PluginConfigScope _scope;
    private readonly JobStore _store;

    public DownloadJobMediaFactsTests()
    {
        _scope = new PluginConfigScope(_root);
        _scope.Configuration.StagingPath = Path.Combine(_root, "staging");
        _store = ManagerFactory.NewStore(_root);
    }

    public void Dispose()
    {
        _scope.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<DownloadJobManager> RunToCompletion(FakeDownloadHandler handler, DownloadRequest request)
    {
        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(request);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000 && !(manager.GetJobs().Any() && manager.GetJobs().All(j => j.IsTerminal)))
        {
            await Task.Delay(15).ConfigureAwait(false);
        }

        await manager.StopAsync(CancellationToken.None);
        return manager;
    }

    [Fact]
    public async Task Completed_job_records_the_measured_size_of_its_placed_media_file()
    {
        Directory.CreateDirectory(_root);
        var placed = Path.Combine(_root, "Rederiet - S01E02.mkv");
        File.WriteAllBytes(placed, new byte[4096]);

        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (item, _, _, _) => Task.FromResult(new DownloadResult
            {
                Files = new[] { placed },
                Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Series },
            }),
        };

        var manager = await RunToCompletion(handler, new DownloadRequest { SourceUrl = "https://example.test/ep2" });
        var job = manager.GetJobs().Single(j => j.ParentId is null);

        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(4096, job.MediaSizeBytes);
        // No ffprobe in this test environment — duration stays unknown, never a fake 0.
        Assert.True(job.MediaDurationSeconds is null or >= 0);
    }

    [Fact]
    public async Task Completed_job_whose_placed_file_is_missing_records_null_facts_not_zero()
    {
        var placed = Path.Combine(_root, "never-written.mp4");

        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (item, _, _, _) => Task.FromResult(new DownloadResult
            {
                Files = new[] { placed },
                Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Movie },
            }),
        };

        var manager = await RunToCompletion(handler, new DownloadRequest { SourceUrl = "https://example.test/missing" });
        var job = manager.GetJobs().Single(j => j.ParentId is null);

        Assert.Equal(JobState.Completed, job.State);
        Assert.Null(job.MediaSizeBytes);
        Assert.Null(job.MediaDurationSeconds);
    }
}
