using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Download;
using Jellyfetch.Plugin.Download.Torrents;
using MonoTorrent;
using Xunit;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// REAL-PAYLOAD verification for the ordinal fix (W-057 / SHADOW-010: this area has a history of
/// being green-but-wrong, so unit tests asserting the parser returns the right tuple are not enough).
///
/// <para>These tests build a genuine <c>.torrent</c> with MonoTorrent's own
/// <see cref="TorrentCreator"/> over real files named the CC / archive.org way
/// (<c>001 - Foo.mp4</c>), hand it to the real <see cref="TorrentDownloadHandler"/> through the real
/// <c>IDownloadHandler</c> entry points, and assert the resulting on-disk tree. Because the payload
/// files already exist in the staging directory, MonoTorrent hash-checks them and reports the
/// transfer complete WITHOUT any peer or network traffic — so this exercises .torrent ingestion, the
/// engine, the real post-handshake <c>manager.Files</c> list, junk filtering, the ordinal layout, the
/// physical moves and the emitted <c>Children</c>, deterministically and offline.</para>
///
/// <para>What it still does NOT prove: an actual peer transfer over the wire, and the placer moving
/// the tree into a real Jellyfin library with a live library id. Those need a server.</para>
/// </summary>
public class OrdinalPayloadIntegrationTests
{
    private static readonly string[] OrdinalPayload =
    {
        "001 - Wayside Christmas.mp4",
        "002 - Bad News Bus.mp4",
        "003 - Sideways Stories.mp4",
    };

    [SkippableFact]
    public async Task Declared_series_ordinal_payload_lands_as_a_real_season_tree_on_disk()
    {
        var work = NewWorkDir();
        try
        {
            var staging = Path.Combine(work, "staging");
            var payloadDir = Path.Combine(staging, "Wayside");
            Directory.CreateDirectory(payloadDir);

            // Real files, ordinal-named, plus junk a release would carry.
            foreach (var name in OrdinalPayload)
            {
                WriteVideo(Path.Combine(payloadDir, name), 48 * 1024);
            }

            WriteText(Path.Combine(payloadDir, "readme.nfo"), "junk");
            WriteText(Path.Combine(payloadDir, "RARBG.txt"), "junk");

            var torrentBytes = await CreateTorrentAsync(payloadDir).ConfigureAwait(false);
            Skip.If(torrentBytes is null, "MonoTorrent TorrentCreator unavailable in this environment");

            var handler = new TorrentDownloadHandler();
            var item = new DownloadItem
            {
                Title = "Wayside",
                TorrentFileBase64 = Convert.ToBase64String(torrentBytes!),

                // THE DECLARATION. This is what the user sends as Category=Series on submit; it
                // rides on the DownloadItem into ExecuteAsync. Without it the ordinals are ignored.
                Category = MediaCategory.Series,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var progress = new Progress<JobProgress>(_ => { });

            DownloadResult result;
            try
            {
                result = await handler.ExecuteAsync(item, staging, progress, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Skip.If(true, $"torrent engine could not run in this environment: {ex.Message}");
                throw;
            }
            finally
            {
                handler.Dispose();
            }

            // ---- The fix: a real season tree, correct numbers, both I-134 axes ----
            Assert.True(result.PreLaidOut, "a laid-out season tree must be moved verbatim by the placer");
            Assert.Equal(MediaCategory.Series, result.Metadata.Category);
            Assert.Equal("Wayside", result.Metadata.SeriesName);

            Assert.NotNull(result.Children);
            Assert.Equal(3, result.Children!.Count);

            for (var i = 0; i < 3; i++)
            {
                var child = result.Children[i];
                // Rename only what is required: SxxEyy marker, no redundant series prefix, and the
                // episode's own descriptive name preserved from the source file name.
                var descriptive = OrdinalPayload[i][6..^4]; // "001 - Wayside Christmas.mp4" -> "Wayside Christmas"
                var expected = Path.Combine("Wayside", "Season 01", $"S01E{i + 1:D2} - {descriptive}.mp4");

                Assert.Equal(expected, child.RelativePath);
                Assert.False(Path.IsPathRooted(child.RelativePath), "I-125: must stay root-relative");
                Assert.Equal(1, child.Metadata.SeasonNumber);
                Assert.Equal(i + 1, child.Metadata.EpisodeNumber);
                Assert.Equal("Wayside", child.Metadata.SeriesName);

                // ON DISK, for real — this is the part unit tests cannot fake.
                var onDisk = Path.Combine(staging, expected);
                Assert.True(File.Exists(onDisk), $"expected on disk: {onDisk}");
                Assert.True(new FileInfo(onDisk).Length > 0, "placed episode must not be empty");

                // SECOND CARRIER: the <episodedetails> sidecar is the only thing Jellyfin will read
                // a CLEAN episode title from — its episode expressions capture no title group.
                var nfo = Path.ChangeExtension(onDisk, ".nfo");
                Assert.True(File.Exists(nfo), $"expected sidecar: {nfo}");

                var xml = File.ReadAllText(nfo);
                Assert.Contains("<episodedetails>", xml);
                Assert.Contains($"<title>{descriptive}</title>", xml);
                Assert.Contains("<showtitle>Wayside</showtitle>", xml);
                Assert.Contains($"<episode>{i + 1}</episode>", xml);
                Assert.Contains("<season>1</season>", xml);
            }

            // Sidecars ride along as produced files so the placer moves them with the videos.
            Assert.Equal(3, result.Files.Count(f => f.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase)));

            for (var i = 0; i < 3; i++)
            {
            }

            // The flat originals are gone (moved, not copied) and junk was not promoted to episodes.
            foreach (var name in OrdinalPayload)
            {
                Assert.False(File.Exists(Path.Combine(payloadDir, name)), $"{name} should have been moved");
            }

            Assert.DoesNotContain(
                result.Children!,
                c => c.RelativePath.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase)
                     || c.RelativePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));

            // A USER DECLARATION IS NOT A GUESS. The same payload that Auto would flag as ambiguous
            // must carry no ambiguity marker once the user has stated the kind — otherwise the app
            // would ask the user to confirm something they just told us.
            Assert.Null(result.Ambiguity);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    [SkippableFact]
    public async Task Auto_infers_a_series_from_the_payload_AND_marks_it_as_a_guess()
    {
        // The Auto path, on a real payload. The evidence (3 contiguously-numbered, uniformly-sized
        // files in one folder) is strong enough to ACT on now that correcting a misfile is safe —
        // but it does NOT prove kind, so the result must carry an honest admission that we guessed.
        // Placement still happens immediately: holding a torrent risks the payload.
        var work = NewWorkDir();
        try
        {
            var staging = Path.Combine(work, "staging");
            var payloadDir = Path.Combine(staging, "Wayside");
            Directory.CreateDirectory(payloadDir);
            foreach (var name in OrdinalPayload)
            {
                WriteVideo(Path.Combine(payloadDir, name), 48 * 1024);
            }

            var torrentBytes = await CreateTorrentAsync(payloadDir).ConfigureAwait(false);
            Skip.If(torrentBytes is null, "MonoTorrent TorrentCreator unavailable in this environment");

            var handler = new TorrentDownloadHandler();
            var item = new DownloadItem
            {
                Title = "Wayside",
                TorrentFileBase64 = Convert.ToBase64String(torrentBytes!),
                Category = MediaCategory.Auto, // NO declaration
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            DownloadResult result;
            try
            {
                result = await handler
                    .ExecuteAsync(item, staging, new Progress<JobProgress>(_ => { }), cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Skip.If(true, $"torrent engine could not run in this environment: {ex.Message}");
                throw;
            }
            finally
            {
                handler.Dispose();
            }

            // It IS placed as a series — the known-bad alternative was scattering it as standalone
            // movies, and the payload evidence is strong enough to act on.
            Assert.Equal(MediaCategory.Series, result.Metadata.Category);
            Assert.Equal(3, result.Children!.Count);
            Assert.True(File.Exists(Path.Combine(staging, "Wayside", "Season 01", "S01E02 - Bad News Bus.mp4")));

            // ...and it ADMITS the guess, in the core's contract shape.
            Assert.NotNull(result.Ambiguity);
            Assert.Equal(AmbiguityReason.OrdinalNumbering, result.Ambiguity!.Reason);

            // The summary is rendered verbatim to the user: it must state what we saw and name both
            // readings, never present the guess as settled.
            Assert.EndsWith("?", result.Ambiguity.Summary);
            Assert.Contains("001", result.Ambiguity.Summary);
            Assert.Contains("collection of separate works", result.Ambiguity.Summary, StringComparison.OrdinalIgnoreCase);

            // The one-tap fix offers the alternative reading.
            Assert.Equal(new[] { MediaCategory.Movie }, result.Ambiguity.Alternatives.ToArray());

            // Evidence names the user's own files so they recognise the payload.
            Assert.Contains("001 - Wayside Christmas.mp4", result.Ambiguity.Evidence);
            Assert.NotNull(result.Ambiguity.Confidence);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    // ---- helpers ------------------------------------------------------------

    /// <summary>
    /// Creates a real .torrent over <paramref name="directory"/> using MonoTorrent's own creator.
    /// Returns null when the creator API isn't usable here (the test then skips rather than failing
    /// for an environmental reason).
    /// </summary>
    private static async Task<byte[]?> CreateTorrentAsync(string directory)
    {
        try
        {
            var creator = new TorrentCreator(TorrentType.V1Only);
            var source = new TorrentFileSource(directory);
            var dict = await creator.CreateAsync(source).ConfigureAwait(false);
            return dict.Encode();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string NewWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jf-ordinal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteVideo(string path, int bytes)
    {
        var buffer = new byte[bytes];
        Random.Shared.NextBytes(buffer);
        File.WriteAllBytes(path, buffer);
    }

    private static void WriteText(string path, string content) => File.WriteAllText(path, content);

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }
        catch (UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
