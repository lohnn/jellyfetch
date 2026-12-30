using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Media;

namespace Jellyfetch.Plugin.Api;

/// <summary>
/// Actual on-disk facts about a completed download's PRIMARY media file: its size in bytes (from
/// <see cref="FileInfo"/>) and its total play time in seconds (from <c>ffprobe</c>, when available).
///
/// <para>These are measured from the placed file in the library — never from Jellyfin metadata or the
/// source page's estimates — so what the user sees is what is on disk. The pair is computed ONCE at the
/// Processing→Completed transition and persisted on the job; the detail endpoint never re-probes, so
/// opening the screen repeatedly costs no subprocesses.</para>
///
/// <para>Truthfulness rules: every value is nullable and absence means "unknown", never zero. An
/// in-progress job has no final paths yet ⇒ both null; a missing/unreadable file ⇒ both null; a
/// failed/absent ffprobe (not installed, timeout, unparseable output) ⇒ duration null while size
/// still stands (stat needs no tool). A zero-byte file is a real, reportable 0 size — the probe
/// distinguishes "measured zero" from "not measured" by nullability, not by a sentinel.</para>
///
/// <para>Multiple outputs: the primary file is the LARGEST media payload (by extension, using the
/// shared <see cref="EpisodeSlots.IsMediaFile"/> list) among the job's final paths; if none of the
/// paths carries a media extension the first one is used. The facts are about that one file, never a
/// sum across files — summing would invent a number no single file has.</para>
/// </summary>
public static class MediaFileFacts
{
    /// <summary>How long ffprobe may run before the duration is treated as unavailable.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Picks the primary media file among a job's final paths.
    /// </summary>
    /// <param name="finalPaths">The absolute library paths of the job's outputs.</param>
    /// <returns>The primary path, or null when there are no paths at all.</returns>
    public static string? PickPrimary(IReadOnlyList<string>? finalPaths)
    {
        if (finalPaths is null || finalPaths.Count == 0)
        {
            return null;
        }

        var media = finalPaths.Where(EpisodeSlots.IsMediaFile).ToList();
        var candidates = media.Count > 0 ? media : finalPaths.ToList();

        // Largest file wins; a non-existent or unreadable candidate has size 0, so a real file beats it.
        // Ties (equal size, e.g. several missing paths) fall back to input order — deterministic.
        string best = candidates[0];
        long bestSize = SafeLength(best);
        foreach (var path in candidates.Skip(1))
        {
            var size = SafeLength(path);
            if (size > bestSize)
            {
                best = path;
                bestSize = size;
            }
        }

        return best;
    }

    /// <summary>
    /// Measures size (always, when the file is readable) and duration (only when ffprobe answers) for
    /// the primary media file of <paramref name="finalPaths"/>.
    /// </summary>
    /// <param name="finalPaths">The job's final library paths.</param>
    /// <param name="ffprobePath">The ffprobe executable (default <c>ffprobe</c> on PATH).</param>
    /// <param name="cancellationToken">Cancellation for the (bounded) probe.</param>
    /// <returns>The measured facts; both fields null when nothing could be measured.</returns>
    public static async Task<MediaFileFactsResult> MeasureAsync(
        IReadOnlyList<string>? finalPaths,
        string? ffprobePath = null,
        CancellationToken cancellationToken = default)
    {
        var primary = PickPrimary(finalPaths);
        if (primary is null)
        {
            return MediaFileFactsResult.Empty;
        }

        long? size = null;
        try
        {
            if (File.Exists(primary))
            {
                size = new FileInfo(primary).Length;
            }
        }
        catch (Exception)
        {
            // Unreadable file (permissions, a path we cannot stat) ⇒ unknown size, not 0.
            size = null;
        }

        if (size is null)
        {
            // No readable file ⇒ nothing to probe either; report both as unknown.
            return new MediaFileFactsResult(null, null);
        }

        var duration = await TryProbeDurationAsync(primary, ffprobePath, cancellationToken).ConfigureAwait(false);
        return new MediaFileFactsResult(size, duration);
    }

    /// <summary>
    /// Runs ffprobe for the container duration. Returns null on any failure — a missing ffprobe, a
    /// non-zero exit, a timeout, or output we cannot parse — so the caller never shows a fake value.
    /// </summary>
    /// <param name="path">The media file to probe.</param>
    /// <param name="ffprobePath">The ffprobe executable, or null for <c>ffprobe</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Duration in whole seconds, or null.</returns>
    private static async Task<long?> TryProbeDurationAsync(string path, string? ffprobePath, CancellationToken cancellationToken)
    {
        var exe = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath!;
        Process? process = null;
        try
        {
            process = new Process();
            process.StartInfo.FileName = exe;
            process.StartInfo.ArgumentList.Add("-v");
            process.StartInfo.ArgumentList.Add("error");
            process.StartInfo.ArgumentList.Add("-show_entries");
            process.StartInfo.ArgumentList.Add("format=duration");
            process.StartInfo.ArgumentList.Add("-of");
            process.StartInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
            process.StartInfo.ArgumentList.Add(path);
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;

            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ProbeTimeout);

            // Drain stderr so a chatty ffprobe can never fill the pipe and block WaitForExitAsync.
            _ = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                return null;
            }

            return ParseFfprobeDurationSeconds(stdout);
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancel: do not leave a hung ffprobe behind.
            TryKill(process);
            return null;
        }
        catch (Exception)
        {
            // ffprobe absent or not executable — duration unknown, size still reportable.
            TryKill(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Best-effort kill of a probe process that may still be running; never throws.</summary>
    /// <param name="process">The process to kill, or null.</param>
    private static void TryKill(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Already gone, or we may not signal it — nothing useful to do.
        }
    }

    /// <summary>
    /// Parses ffprobe's <c>format=duration</c> single-value output ("1234.567000") into whole seconds,
    /// rounding to nearest so 41m59.6s reports as 42m rather than 41m. Rejects negatives and NaN.
    /// </summary>
    /// <param name="stdout">ffprobe's raw stdout.</param>
    /// <returns>Duration in seconds, or null when absent/unparseable.</returns>
    public static long? ParseFfprobeDurationSeconds(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null)
        {
            return null;
        }

        if (!double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }

        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
        {
            return null;
        }

        return (long)Math.Round(seconds, MidpointRounding.AwayFromZero);
    }

    private static long SafeLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}

/// <summary>Measured facts for a job's primary media file. Null means unknown — never render 0.</summary>
/// <param name="SizeBytes">Size on disk in bytes, or null when the file is missing/unreadable.</param>
/// <param name="DurationSeconds">Total play time in seconds, or null when unmeasured.</param>
public sealed record MediaFileFactsResult(long? SizeBytes, long? DurationSeconds)
{
    /// <summary>Gets the empty result — nothing measured.</summary>
    public static MediaFileFactsResult Empty { get; } = new(null, null);
}
