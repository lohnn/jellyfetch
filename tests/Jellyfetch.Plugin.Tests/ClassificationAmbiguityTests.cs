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

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Proof for the CLASSIFICATION-AMBIGUITY CONTRACT — how "we guessed, and we're not confident"
/// crosses the job model and the wire, and how it is resolved.
///
/// <para>Context: the classification machinery was correct but DORMANT, because reaching it required a
/// user declaration nobody could make. The fix is to let <see cref="MediaCategory.Auto"/> guess on thin
/// evidence — which is only defensible because correcting a mis-file is no longer destructive. The
/// price of guessing is honesty: a guess must be MARKED as a guess, carry its evidence, and be
/// correctable in one call. These tests pin that price.</para>
///
/// <para>The load-bearing invariant is the DECLARATION one: a user who declared a category is never
/// told we were unsure about it. It is enforced in the core (not trusted to each backend), which is
/// what lets a backend emit ambiguity unconditionally whenever its evidence is thin.</para>
/// </summary>
[Collection("PluginState")]
public sealed class ClassificationAmbiguityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jf-ambig-" + Guid.NewGuid().ToString("N"));
    private readonly PluginConfigScope _scope;
    private readonly JobStore _store;

    public ClassificationAmbiguityTests()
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

    private static async Task<bool> Eventually(Func<bool> predicate, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        return predicate();
    }

    private static ClassificationAmbiguity SampleAmbiguity() => new()
    {
        Reason = AmbiguityReason.OrdinalNumbering,
        Summary = "3 similarly-named video files numbered 001-003 - episodes of a series, or a numbered box set?",
        Evidence = new[] { "001 - Wayside.mp4", "002 - Wayside.mp4", "003 - Wayside.mp4" },
        Alternatives = new[] { MediaCategory.Movie },
        Confidence = 0.35,
    };

    private static FakeDownloadHandler HandlerEmitting(
        ClassificationAmbiguity? ambiguity,
        MediaCategory detected = MediaCategory.Series,
        IReadOnlyList<DownloadChild>? children = null) => new()
        {
            ExecuteFunc = (item, _, _, _) => Task.FromResult(new DownloadResult
            {
                Metadata = new MediaMetadata { Title = item.Title, Category = detected },
                Ambiguity = ambiguity,
                Children = children,
            }),
        };

    private async Task<DownloadJobManager> RunToCompletion(FakeDownloadHandler handler, DownloadRequest request)
    {
        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(request);
        await Eventually(() => manager.GetJobs().Any() && manager.GetJobs().All(j => j.IsTerminal));
        await manager.StopAsync(CancellationToken.None);
        return manager;
    }

    // ───────────────── Capture at the completion boundary ─────────────────

    [Fact]
    public async Task An_undeclared_low_confidence_guess_is_recorded_on_the_completed_job()
    {
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/a" });

        var job = manager.GetJobs().Single();
        Assert.Equal(JobState.Completed, job.State);

        // The guess itself still stands — the item IS placed, not held.
        Assert.Equal(MediaCategory.Series, job.Category);

        var ambiguity = Assert.IsType<ClassificationAmbiguity>(job.CategoryAmbiguity);
        Assert.Equal(AmbiguityReason.OrdinalNumbering, ambiguity.Reason);
        Assert.Contains("series", ambiguity.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, ambiguity.Evidence.Count);
        Assert.Equal(new[] { MediaCategory.Movie }, ambiguity.Alternatives);
        Assert.Equal(0.35, ambiguity.Confidence);
    }

    [Fact]
    public async Task A_confident_classification_leaves_no_marker()
    {
        // The default: most classifications are confident, and must not be marked. A marker that is
        // always on is one nobody reads — which is exactly why this cannot be DERIVED from
        // "DeclaredCategory is null && Category is not null" (true of every auto classification).
        var manager = await RunToCompletion(
            HandlerEmitting(null),
            new DownloadRequest { SourceUrl = "https://example.test/b" });

        var job = manager.GetJobs().Single();
        Assert.Equal(MediaCategory.Series, job.Category);
        Assert.Null(job.DeclaredCategory);
        Assert.Null(job.CategoryAmbiguity);
    }

    [Fact]
    public async Task Ambiguity_is_never_present_mid_download_only_on_a_finished_job()
    {
        var gate = new SemaphoreSlim(0, 1);
        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = async (item, _, _, _) =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                return new DownloadResult
                {
                    Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Series },
                    Ambiguity = SampleAmbiguity(),
                };
            },
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/slow" });

        await Eventually(() => manager.GetJobs().Any(j => j.State == JobState.Downloading));
        Assert.Null(manager.GetJobs().Single().CategoryAmbiguity);

        gate.Release();
        await Eventually(() => manager.GetJobs().All(j => j.IsTerminal));
        await manager.StopAsync(CancellationToken.None);

        Assert.NotNull(manager.GetJobs().Single().CategoryAmbiguity);
    }

    // ───────────────── The declaration invariant ─────────────────

    [Fact]
    public async Task A_DECLARED_category_suppresses_the_marker_entirely()
    {
        // THE load-bearing invariant. The user said "Series"; we must never answer "…but we're not sure".
        // Enforced centrally so a backend may emit ambiguity unconditionally on thin evidence.
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/c", CategoryHint = MediaCategory.Series });

        var job = manager.GetJobs().Single();
        Assert.Equal(MediaCategory.Series, job.DeclaredCategory);
        Assert.Null(job.CategoryAmbiguity);
    }

    [Fact]
    public async Task The_invariant_holds_even_when_the_declaration_CONTRADICTS_the_guess()
    {
        // The user declared Movie; the backend guessed Series and flagged it. The declaration wins for
        // the category AND silences the marker — otherwise the app would render "you said Movie, but…".
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity(), detected: MediaCategory.Series),
            new DownloadRequest { SourceUrl = "https://example.test/d", CategoryHint = MediaCategory.Movie });

        var job = manager.GetJobs().Single();
        Assert.Equal(MediaCategory.Movie, job.Category);
        Assert.Equal(MediaCategory.Movie, job.DeclaredCategory);
        Assert.Null(job.CategoryAmbiguity);
    }

    // ───────────────── Normalization at the persistence boundary ─────────────────

    [Fact]
    public async Task An_ambiguity_with_no_human_summary_is_dropped()
    {
        // The Summary IS the contract: it is what the user reads. A marker we cannot explain is worse
        // than no marker — it says "something is wrong" and offers nothing to act on.
        var manager = await RunToCompletion(
            HandlerEmitting(new ClassificationAmbiguity
            {
                Reason = AmbiguityReason.OrdinalNumbering,
                Summary = "   ",
                Alternatives = new[] { MediaCategory.Movie },
            }),
            new DownloadRequest { SourceUrl = "https://example.test/e" });

        Assert.Null(manager.GetJobs().Single().CategoryAmbiguity);
    }

    [Fact]
    public async Task Evidence_is_capped_and_blank_entries_dropped_so_one_payload_cannot_bloat_the_store()
    {
        var manager = await RunToCompletion(
            HandlerEmitting(new ClassificationAmbiguity
            {
                Reason = AmbiguityReason.MultipleSimilarFiles,
                Summary = "40 similarly-named files arrived - series or box set?",
                Evidence = Enumerable.Range(1, 40).Select(i => $"{i:D3} - file.mp4")
                    .Concat(new[] { "  " }).ToList(),
            }),
            new DownloadRequest { SourceUrl = "https://example.test/f" });

        var ambiguity = manager.GetJobs().Single().CategoryAmbiguity!;
        Assert.Equal(ClassificationAmbiguity.MaxEvidence, ambiguity.Evidence.Count);
        Assert.All(ambiguity.Evidence, e => Assert.False(string.IsNullOrWhiteSpace(e)));
    }

    [Fact]
    public async Task The_internal_Auto_placeholder_is_never_offered_as_an_alternative()
    {
        // Auto means "no declaration". Offering it as a one-tap fix would be offering the user the
        // ability to un-declare, which is not a thing a correction can mean.
        var manager = await RunToCompletion(
            HandlerEmitting(new ClassificationAmbiguity
            {
                Summary = "Unclear.",
                Alternatives = new[] { MediaCategory.Auto, MediaCategory.Movie, MediaCategory.Movie },
            }),
            new DownloadRequest { SourceUrl = "https://example.test/g" });

        var ambiguity = manager.GetJobs().Single().CategoryAmbiguity!;
        Assert.Equal(new[] { MediaCategory.Movie }, ambiguity.Alternatives);
    }

    // ───────────────── Fan-out: one marker per DECISION ─────────────────

    [Fact]
    public async Task In_a_season_pack_fan_out_only_the_GROUP_PARENT_carries_the_marker()
    {
        // One physical download, one placement decision, one guess ⇒ ONE marker. N children each nagging
        // about the same guess would be alert fatigue, and it would imply N separate corrections — the
        // very composition the job-scoped re-file exists to avoid.
        var children = new List<DownloadChild>
        {
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E01.mp4", Metadata = new MediaMetadata { Title = "Ep1", Category = MediaCategory.Series } },
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E02.mp4", Metadata = new MediaMetadata { Title = "Ep2", Category = MediaCategory.Series } },
        };

        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity(), children: children),
            new DownloadRequest { SourceUrl = "https://example.test/pack" });

        var parent = manager.GetJobs().Single(j => j.ParentId is null);
        var kids = manager.GetChildren(parent.Id);

        Assert.True(parent.IsGroup);
        Assert.Equal(2, kids.Count);
        Assert.NotNull(parent.CategoryAmbiguity);
        Assert.All(kids, c => Assert.Null(c.CategoryAmbiguity));
    }

    // ───────────────── Persistence ─────────────────

    [Fact]
    public async Task The_marker_survives_a_job_store_round_trip()
    {
        // It must outlive a server restart: an unanswered question that silently disappears is worse
        // than one that was never asked, because the mis-filed media stays mis-filed and unremarked.
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/persist" });

        var id = manager.GetJobs().Single().Id;

        var reloaded = ManagerFactory.NewStore(_root).Load().Single(j => j.Id == id);
        var ambiguity = Assert.IsType<ClassificationAmbiguity>(reloaded.CategoryAmbiguity);
        Assert.Equal(AmbiguityReason.OrdinalNumbering, ambiguity.Reason);
        Assert.Equal(3, ambiguity.Evidence.Count);
        Assert.Equal(new[] { MediaCategory.Movie }, ambiguity.Alternatives);
    }

    // ───────────────── The wire projection ─────────────────

    [Fact]
    public void The_DTO_flattens_enums_to_stable_strings_and_stays_absent_when_there_is_no_marker()
    {
        Assert.Null(CategoryAmbiguityDto.From(null));

        var dto = CategoryAmbiguityDto.From(SampleAmbiguity())!;
        Assert.Equal("OrdinalNumbering", dto.Reason);
        Assert.Equal(new[] { "Movie" }, dto.Alternatives);
        Assert.Equal(0.35, dto.Confidence);
        Assert.Equal(3, dto.Evidence.Count);
    }

    [Fact]
    public void JobDto_carries_the_marker_and_the_no_marker_case_serializes_as_null()
    {
        var flagged = JobDto.FromJob(new DownloadJob
        {
            State = JobState.Completed,
            Category = MediaCategory.Series,
            CategoryAmbiguity = SampleAmbiguity(),
        });
        Assert.NotNull(flagged.CategoryAmbiguity);
        Assert.Equal("OrdinalNumbering", flagged.CategoryAmbiguity!.Reason);

        var clean = JobDto.FromJob(new DownloadJob { State = JobState.Completed, Category = MediaCategory.Movie });
        Assert.Null(clean.CategoryAmbiguity);
    }

    // ───────────────── Resolution ─────────────────

    [Fact]
    public async Task ConfirmCategory_clears_the_marker_and_promotes_the_guess_to_a_declaration()
    {
        // "The guess was right, stop asking." Confirming IS declaring — which also means a later Retry
        // re-downloads with the right declaration instead of repeating the same coin-flip.
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/confirm" });

        var id = manager.GetJobs().Single().Id;
        var confirmed = manager.ConfirmCategory(id)!;

        Assert.Null(confirmed.CategoryAmbiguity);
        Assert.Equal(MediaCategory.Series, confirmed.Category);
        Assert.Equal(MediaCategory.Series, confirmed.DeclaredCategory);
        Assert.Equal(MediaCategory.Series, confirmed.Request!.CategoryHint);
    }

    [Fact]
    public async Task ConfirmCategory_moves_no_files()
    {
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/confirm2" });

        var job = manager.GetJobs().Single();
        var before = job.FinalPaths.ToList();
        manager.ConfirmCategory(job.Id);

        Assert.Equal(before, manager.GetJob(job.Id)!.FinalPaths);
    }

    [Fact]
    public void ConfirmCategory_on_an_unknown_job_is_a_miss_not_a_throw()
        => Assert.Null(ManagerFactory.New(_store, Array.Empty<IDownloadHandler>()).ConfirmCategory(Guid.NewGuid()));

    [Fact]
    public async Task ApplyReclassification_records_the_correction_as_a_DECLARATION_and_clears_the_marker()
    {
        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity()),
            new DownloadRequest { SourceUrl = "https://example.test/fix" });

        var id = manager.GetJobs().Single().Id;
        var newPaths = new[] { "/srv/media/movies/Wayside/Wayside.mp4" };
        var fixedJob = manager.ApplyReclassification(id, MediaCategory.Movie, newPaths)!;

        Assert.Equal(MediaCategory.Movie, fixedJob.Category);
        // The user corrected it, so they have now declared it — this is what stops the same wrong guess
        // recurring on Retry, and what keeps the marker from coming back.
        Assert.Equal(MediaCategory.Movie, fixedJob.DeclaredCategory);
        Assert.Equal(MediaCategory.Movie, fixedJob.Request!.CategoryHint);
        Assert.Null(fixedJob.CategoryAmbiguity);
        Assert.Equal(newPaths, fixedJob.FinalPaths);
    }

    [Fact]
    public async Task Reclassifying_a_group_parent_corrects_its_children_too()
    {
        var children = new List<DownloadChild>
        {
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E01.mp4", Metadata = new MediaMetadata { Title = "Ep1", Category = MediaCategory.Series } },
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E02.mp4", Metadata = new MediaMetadata { Title = "Ep2", Category = MediaCategory.Series } },
        };

        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity(), children: children),
            new DownloadRequest { SourceUrl = "https://example.test/packfix" });

        var parent = manager.GetJobs().Single(j => j.ParentId is null);
        manager.ApplyReclassification(parent.Id, MediaCategory.Movie, new[] { "/srv/media/movies/Wayside/Wayside.mp4" });

        Assert.All(manager.GetChildren(parent.Id), c =>
        {
            Assert.Equal(MediaCategory.Movie, c.Category);
            Assert.Null(c.CategoryAmbiguity);
            // Their old per-episode paths are gone: after a whole-set re-file the parent holds the
            // authoritative list, and a child path that no longer exists is worse than none.
            Assert.Empty(c.FinalPaths);
        });
    }

    [Fact]
    public async Task CollectProducedFiles_unions_the_parent_and_its_children_without_duplicates()
    {
        // This union is what makes the correction ONE plan: a season-pack parent records the pack while
        // each child records its own episode, and re-filing must see every file exactly once.
        var children = new List<DownloadChild>
        {
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E01.mp4", Metadata = new MediaMetadata { Title = "Ep1" } },
            new() { RelativePath = "Wayside/Season 01/Wayside - S01E02.mp4", Metadata = new MediaMetadata { Title = "Ep2" } },
        };

        var manager = await RunToCompletion(
            HandlerEmitting(SampleAmbiguity(), children: children),
            new DownloadRequest { SourceUrl = "https://example.test/collect" });

        var parent = manager.GetJobs().Single(j => j.ParentId is null);
        var files = manager.CollectProducedFiles(parent.Id);

        Assert.Equal(files.Count, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var child in manager.GetChildren(parent.Id))
        {
            Assert.All(child.FinalPaths, p => Assert.Contains(p, files));
        }
    }

    [Fact]
    public void CollectProducedFiles_on_an_unknown_job_is_empty_not_a_throw()
        => Assert.Empty(ManagerFactory.New(_store, Array.Empty<IDownloadHandler>()).CollectProducedFiles(Guid.NewGuid()));
}
