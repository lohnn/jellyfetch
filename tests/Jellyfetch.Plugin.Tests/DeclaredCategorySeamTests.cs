using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Jobs;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// Proof for the DECLARED-CATEGORY SEAM — the contract that makes
/// <c>POST /Jellyfetch/Downloads {"Category":"Series"}</c> actually do something.
///
/// <para>The bug: <see cref="DownloadItem.Category"/> was WRITE-ONLY. Both backends assigned it from
/// <see cref="DownloadRequest.CategoryHint"/> and nothing ever read it; placement consulted only
/// <c>DownloadResult.Metadata.Category</c>, which each backend recomputed from scratch during
/// ExecuteAsync; <see cref="IMediaPlacer.PlaceAsync"/> had no category parameter at all; and the
/// manager then OVERWROTE the job's category with the recomputed guess. Net effect: the user's only
/// pre-download classification lever was inert.</para>
///
/// <para>The seam has three links, each asserted here: (1) the CORE stamps the declaration onto every
/// resolved item, so a handler cannot silently drop it and reads it in ExecuteAsync; (2) the
/// declaration is passed to placement, where it outranks the recomputed metadata for library-root
/// selection and fallback layout; (3) the job reports the EFFECTIVE category (declaration else
/// detection) while preserving the original declaration separately.</para>
/// </summary>
[Collection("PluginState")]
public sealed class DeclaredCategorySeamTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jf-declared-" + Guid.NewGuid().ToString("N"));
    private readonly PluginConfigScope _scope;
    private readonly JobStore _store;

    public DeclaredCategorySeamTests()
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

    // ───────────────── Link 1: the handler actually RECEIVES the declaration ─────────────────

    [Fact]
    public async Task A_declared_category_reaches_the_handler_on_the_item_it_executes()
    {
        MediaCategory? seenByHandler = null;
        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (item, _, _, _) =>
            {
                seenByHandler = item.Category;   // this is the read that used to never happen
                return Task.FromResult(new DownloadResult
                {
                    Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Other },
                });
            },
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/x", CategoryHint = MediaCategory.Series });

        await Eventually(() => manager.GetJobs().All(j => j.State == JobState.Completed));
        await manager.StopAsync(CancellationToken.None);

        Assert.Equal(MediaCategory.Series, seenByHandler);
    }

    [Fact]
    public async Task A_declaration_overrides_the_handlers_own_resolve_time_classification()
    {
        // The user outranks the guess: a handler that classified the item as a Movie during resolve must
        // still see the declared Series at execute time.
        MediaCategory? seenByHandler = null;
        var handler = new FakeDownloadHandler
        {
            ResolveFunc = (req, _) => Task.FromResult(new ResolveResult
            {
                Items = new List<DownloadItem>
                {
                    new() { Title = "guessed movie", SourceUrl = req.SourceUrl, Category = MediaCategory.Movie },
                },
            }),
            ExecuteFunc = (item, _, _, _) =>
            {
                seenByHandler = item.Category;
                return Task.FromResult(new DownloadResult { Metadata = new MediaMetadata { Title = item.Title } });
            },
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/y", CategoryHint = MediaCategory.Series });

        await Eventually(() => manager.GetJobs().All(j => j.State == JobState.Completed));
        await manager.StopAsync(CancellationToken.None);

        Assert.Equal(MediaCategory.Series, seenByHandler);
    }

    [Fact]
    public async Task With_NO_declaration_the_handlers_own_classification_survives_untouched()
    {
        // Auto ⇒ "no declaration". The core must not stamp anything, or it would defeat detection.
        MediaCategory? seenByHandler = null;
        var handler = new FakeDownloadHandler
        {
            ResolveFunc = (req, _) => Task.FromResult(new ResolveResult
            {
                Items = new List<DownloadItem>
                {
                    new() { Title = "detected series", SourceUrl = req.SourceUrl, Category = MediaCategory.Series },
                },
            }),
            ExecuteFunc = (item, _, _, _) =>
            {
                seenByHandler = item.Category;
                return Task.FromResult(new DownloadResult { Metadata = new MediaMetadata { Title = item.Title } });
            },
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/z" }); // CategoryHint = Auto

        await Eventually(() => manager.GetJobs().All(j => j.State == JobState.Completed));
        await manager.StopAsync(CancellationToken.None);

        Assert.Equal(MediaCategory.Series, seenByHandler);
    }

    [Fact]
    public async Task Fan_out_children_each_carry_the_declaration_on_their_item()
    {
        var seen = new List<MediaCategory>();
        var handler = new FakeDownloadHandler
        {
            ResolveFunc = (req, _) => Task.FromResult(new ResolveResult
            {
                GroupTitle = "A Series",
                Items = new List<DownloadItem>
                {
                    new() { Title = "ep1", SourceUrl = req.SourceUrl + "/1" },
                    new() { Title = "ep2", SourceUrl = req.SourceUrl + "/2" },
                },
            }),
            ExecuteFunc = (item, _, _, _) =>
            {
                lock (seen)
                {
                    seen.Add(item.Category);
                }

                return Task.FromResult(new DownloadResult { Metadata = new MediaMetadata { Title = item.Title } });
            },
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/p", CategoryHint = MediaCategory.Series });

        await Eventually(() => manager.GetJobs().Count(j => j.State == JobState.Completed) >= 2);
        await manager.StopAsync(CancellationToken.None);

        Assert.Equal(2, seen.Count);
        Assert.All(seen, c => Assert.Equal(MediaCategory.Series, c));

        // …and every child job records the declaration for the API to render.
        var children = manager.GetJobs().Where(j => j.ParentId is not null).ToList();
        Assert.Equal(2, children.Count);
        Assert.All(children, c => Assert.Equal(MediaCategory.Series, c.DeclaredCategory));
    }

    // ───────────────── Link 2: the declaration reaches PLACEMENT ─────────────────

    [Fact]
    public async Task The_declaration_is_passed_to_the_placer()
    {
        var placer = new FakeMediaPlacer();
        var manager = ManagerFactory.New(_store, new[] { new FakeDownloadHandler() }, placer);
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/q", CategoryHint = MediaCategory.Movie });

        await Eventually(() => manager.GetJobs().All(j => j.State == JobState.Completed));
        await manager.StopAsync(CancellationToken.None);

        Assert.Equal(MediaCategory.Movie, placer.LastDeclaredCategory);
    }

    [Fact]
    public async Task No_declaration_passes_null_to_the_placer_not_Auto()
    {
        var placer = new FakeMediaPlacer();
        var manager = ManagerFactory.New(_store, new[] { new FakeDownloadHandler() }, placer);
        await manager.StartAsync(CancellationToken.None);
        manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/r" });

        await Eventually(() => manager.GetJobs().All(j => j.State == JobState.Completed));
        await manager.StopAsync(CancellationToken.None);

        Assert.Null(placer.LastDeclaredCategory);
    }

    // ───────────────── Link 3: the job reports the EFFECTIVE category ─────────────────

    [Fact]
    public async Task A_declared_category_is_NOT_clobbered_by_the_recomputed_guess()
    {
        // The old behaviour: job.Category = NormalizeCategory(meta.Category) — the backend's guess won,
        // so a declared Series was reported (and placed) as whatever the backend recomputed.
        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (item, _, _, _) => Task.FromResult(new DownloadResult
            {
                Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Other },
            }),
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        var job = manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/s", CategoryHint = MediaCategory.Series });

        await Eventually(() => manager.GetJob(job.Id)!.State == JobState.Completed);
        await manager.StopAsync(CancellationToken.None);

        var done = manager.GetJob(job.Id)!;
        Assert.Equal(MediaCategory.Series, done.Category);          // effective = the declaration
        Assert.Equal(MediaCategory.Series, done.DeclaredCategory);  // …and it is visibly a declaration
    }

    [Fact]
    public async Task Without_a_declaration_the_detected_category_is_reported_and_DeclaredCategory_stays_null()
    {
        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (item, _, _, _) => Task.FromResult(new DownloadResult
            {
                Metadata = new MediaMetadata { Title = item.Title, Category = MediaCategory.Movie },
            }),
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        var job = manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/t" });

        await Eventually(() => manager.GetJob(job.Id)!.State == JobState.Completed);
        await manager.StopAsync(CancellationToken.None);

        var done = manager.GetJob(job.Id)!;
        Assert.Equal(MediaCategory.Movie, done.Category);
        Assert.Null(done.DeclaredCategory);
    }

    [Fact]
    public async Task The_declaration_survives_a_restart_and_a_retry()
    {
        // The declaration must not be a runtime-only value: it lives on the persisted job (and on the
        // persisted item), so a retried/resumed job still honours what the user said.
        var handler = new FakeDownloadHandler
        {
            ExecuteFunc = (_, _, _, _) => throw new InvalidOperationException("boom"),
        };

        var manager = ManagerFactory.New(_store, new[] { handler });
        await manager.StartAsync(CancellationToken.None);
        var job = manager.Submit(new DownloadRequest { SourceUrl = "https://example.test/u", CategoryHint = MediaCategory.Series });
        await Eventually(() => manager.GetJob(job.Id)!.State == JobState.Failed);
        await manager.StopAsync(CancellationToken.None);

        // Reload from the same store, as a server restart would.
        var reloaded = ManagerFactory.New(ManagerFactory.NewStore(_root), new[] { new FakeDownloadHandler() });
        await reloaded.StartAsync(CancellationToken.None);
        var after = reloaded.GetJob(job.Id);
        Assert.NotNull(after);
        Assert.Equal(MediaCategory.Series, after!.DeclaredCategory);
        Assert.Equal(MediaCategory.Series, after.Item!.Category);
        await reloaded.StopAsync(CancellationToken.None);
    }
}
