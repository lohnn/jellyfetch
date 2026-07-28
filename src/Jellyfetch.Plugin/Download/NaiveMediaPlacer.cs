using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfetch.Plugin.Media;

namespace Jellyfetch.Plugin.Download;

/// <summary>
/// The production placer. Despite the "Naive" name it is not a stopgap: by design the download
/// backends own their own layout logic and hand this placer a subtree they already laid out in
/// staging (<see cref="DownloadResult.PreLaidOut"/> = true), which it moves verbatim under the
/// correct library root — after a write-permission pre-flight (W-049 / SNG-032). Its own
/// Series/Movie/Other scheme below is a correct fallback used only for non-pre-laid-out inputs
/// (e.g. a backend that returns bare files with metadata but no tree). See AGENTS.md
/// "Naming &amp; placement" for why layout stays in the backends rather than being consolidated here.
///
/// <para>The library ROOT is resolved from the Jellyfin libraries the user already defined (via
/// <see cref="ILibraryRootResolver"/>), NOT from configured paths: an explicit <c>libraryId</c> on the
/// submission targets that library's primary folder; otherwise the category picks the first
/// matching-type library (Series→tvshows, Movie→movies). This changed only how the root is RESOLVED —
/// layout ownership still lives in the backends and this placer still moves their pre-laid-out subtree
/// verbatim (I-129). Fallback layout (non-pre-laid-out inputs), relative to the resolved root:</para>
///   Series → {root}/{SeriesName}/Season {NN}/{SeriesName} - SxxEyy - {Title}{ext}
///   Movie  → {root}/{Title (Year)}/{Title (Year)}{ext}
///   Other  → {root}/{Title}/{original file name}
/// </summary>
public class NaiveMediaPlacer : IMediaPlacer
{
    private readonly ILibraryRootResolver _rootResolver;

    /// <summary>Initializes a new instance of the <see cref="NaiveMediaPlacer"/> class.</summary>
    /// <param name="rootResolver">Resolves the placement root from the user's Jellyfin libraries.</param>
    public NaiveMediaPlacer(ILibraryRootResolver rootResolver)
    {
        _rootResolver = rootResolver;
    }

    /// <inheritdoc />
    public Task<PlacementResult> PlaceAsync(
        DownloadResult result,
        string stagingDirectory,
        string? libraryId,
        MediaCategory? declaredCategory,
        CancellationToken cancellationToken)
    {
        var metadata = result.Metadata;

        // DECLARATION BEATS GUESS. declaredCategory is the user's submitted Category (Auto already
        // normalized to null upstream); metadata.Category is what the backend recomputed during
        // ExecuteAsync. When the user said something explicit, that is the category — for the library
        // ROOT and for the fallback layout below. Previously only metadata.Category existed here, which
        // is why a declared "Series" could still be filed into the movies root.
        var category = NormalizeDeclared(declaredCategory)
            ?? (metadata.Category == MediaCategory.Auto ? MediaCategory.Other : metadata.Category);

        // Resolve the library root live from the user's Jellyfin libraries (W-065): an explicit
        // libraryId wins, else the category picks the first matching-type library. A null root carries a
        // specific, per-library message that reaches the job's ErrorMessage via the manager's generic
        // catch (I-119) — do not invent a new error field here.
        var (root, error) = _rootResolver.Resolve(libraryId, category);
        if (root is null)
        {
            throw new InvalidOperationException(error
                ?? $"No Jellyfin library could be resolved for category '{category}'.");
        }

        // Pre-flight: fail fast with an actionable message if the library root isn't writable by the
        // Jellyfin service user, rather than only after files are already downloaded (W-049, SNG-032).
        PlacementPermissions.EnsureWritable(root);

        var finalPaths = new List<string>();

        if (result.PreLaidOut)
        {
            var relatives = result.Files.ToDictionary(f => f, f => Path.GetRelativePath(stagingDirectory, f), StringComparer.Ordinal);

            // OCCUPIED-SLOT ROUTING. Decided ONCE for the whole download, before anything moves, so a
            // payload can never be split across two destinations (see OccupiedSlotRouting for why the
            // unit is the download and why this deliberately does not try to identify "alternates").
            // An empty map — the common case — makes every line below behave exactly as it always did.
            var rewrites = OccupiedSlotRouting.PlanRerouting(root, relatives.Values);

            // W-106's other half, applied: a change to a generated name must be re-checked against
            // EVERY invariant keyed on that name. DownloadResult.Children carry LIBRARY-ROOT-RELATIVE
            // paths that the job manager resolves with Path.Combine(LibraryRootUsed, RelativePath)
            // AFTER this move. Renaming the series folder without rewriting them would leave every
            // child of a season pack pointing into the INCUMBENT's folder — i.e. child jobs claiming
            // another download's files. They are rewritten here, in the same function that renames the
            // folder, precisely so the two cannot drift apart: a separate map returned for someone else
            // to apply is a contract that can be silently not-read (I-236), and this repo has already
            // produced four bugs of the "fixed in one path, not the other" shape.
            if (rewrites.Count > 0 && result.Children is { Count: > 0 } children)
            {
                foreach (var child in children)
                {
                    child.RelativePath = OccupiedSlotRouting.ApplyRewrite(child.RelativePath, rewrites);
                }
            }

            foreach (var file in result.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(root, OccupiedSlotRouting.ApplyRewrite(relatives[file], rewrites));
                var placed = MoveFile(file, target);
                if (placed is not null)
                {
                    finalPaths.Add(placed);
                }
            }
        }
        else
        {
            var targetDir = category switch
            {
                MediaCategory.Series => Path.Combine(
                    root,
                    Sanitize(metadata.SeriesName ?? metadata.Title),
                    string.Format(CultureInfo.InvariantCulture, "Season {0:D2}", metadata.SeasonNumber ?? 1)),
                MediaCategory.Movie => Path.Combine(root, Sanitize(MovieFolderName(metadata))),
                _ => Path.Combine(root, Sanitize(metadata.Title)),
            };

            foreach (var file in result.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileName = category == MediaCategory.Series && metadata.SeasonNumber.HasValue && metadata.EpisodeNumber.HasValue
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} - S{1:D2}E{2:D2} - {3}{4}",
                        Sanitize(metadata.SeriesName ?? metadata.Title),
                        metadata.SeasonNumber.Value,
                        metadata.EpisodeNumber.Value,
                        Sanitize(metadata.Title),
                        Path.GetExtension(file))
                    : Path.GetFileName(file);

                var target = Path.Combine(targetDir, fileName);
                var placed = MoveFile(file, target);
                if (placed is not null)
                {
                    finalPaths.Add(placed);
                }
            }
        }

        return Task.FromResult(new PlacementResult { FinalPaths = finalPaths, LibraryRootUsed = root });
    }

    /// <summary>
    /// Treats the internal <see cref="MediaCategory.Auto"/> placeholder as "no declaration" so a caller
    /// that forwards a raw <c>CategoryHint</c> cannot accidentally declare "Auto" and defeat detection.
    /// </summary>
    /// <param name="declared">The declared category, possibly Auto or null.</param>
    /// <returns>The declaration, or null when there isn't one.</returns>
    private static MediaCategory? NormalizeDeclared(MediaCategory? declared)
        => declared is null || declared == MediaCategory.Auto ? null : declared;

    private static string MovieFolderName(MediaMetadata metadata)
        => metadata.Year.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", metadata.Title, metadata.Year.Value)
            : metadata.Title;

    // The series-level tvshow.nfo is a "write-if-absent" artifact: a series fans out into N
    // independent child jobs, each of which lays out an identical (title-only, byte-for-byte
    // equal) tvshow.nfo into the SAME series folder. Only the first placement should win; the
    // rest must be skipped, not renamed to "tvshow (1).nfo" (which pollutes the library and — via
    // the old single-append collision handler — actually FAILED the episode). See the bug report
    // and dream I-132: svtplay-dl emits this series-level nfo on every per-episode probe.
    private const string WriteIfAbsentFileName = "tvshow.nfo";

    /// <summary>
    /// Moves <paramref name="source"/> to <paramref name="target"/>, resolving collisions.
    /// Returns the final on-disk path that was written, or <c>null</c> when the file was
    /// intentionally skipped (a write-if-absent file, e.g. <c>tvshow.nfo</c>, whose target already
    /// exists with identical content). A skipped file must NOT be reported as a placed path and must
    /// NOT fail the job.
    /// </summary>
    private static string? MoveFile(string source, string target)
    {
        // The whole move (directory creation, collision policy, cross-device fallback) lives in
        // SafeFileMove so exactly one implementation of "never clobber" exists in the plugin. Policy:
        //   • tvshow.nfo → SkipIfExists (write-once shared sidecar; identical body, I-139)
        //   • everything else → UniqueSuffix (bulk placement; a same-named different file gets " (1)")
        // Neither policy can overwrite — see SafeFileMove's class remarks for why that matters.
        var policy = Path.GetFileName(target).Equals(WriteIfAbsentFileName, StringComparison.OrdinalIgnoreCase)
            ? FileCollisionPolicy.SkipIfExists
            : FileCollisionPolicy.UniqueSuffix;

        return SafeFileMove.Move(source, target, policy);
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Unknown" : cleaned;
    }
}

/// <summary>
/// Thrown when library placement fails because the Jellyfin service user lacks write access to a
/// target directory. Carries a message actionable enough to surface in the app's job-failure field
/// (it names the directory and the exact fix), so the user isn't left with a raw stack trace.
///
/// Honors W-049 / SNG-032: a correctly-produced download handed to a placement step that lacks
/// permission on the target dir is as broken as a failed download — the failure is at the
/// ownership/access boundary, not in the code, and only reproduces on a real self-hosted box.
/// </summary>
public sealed class PlacementPermissionException : UnauthorizedAccessException
{
    /// <summary>Initializes a new instance of the <see cref="PlacementPermissionException"/> class.</summary>
    /// <param name="message">The actionable, user-facing message.</param>
    /// <param name="targetDirectory">The directory that could not be written.</param>
    /// <param name="inner">The underlying <see cref="UnauthorizedAccessException"/>.</param>
    public PlacementPermissionException(string message, string targetDirectory, Exception inner)
        : base(message, inner)
    {
        TargetDirectory = targetDirectory;
    }

    /// <summary>Gets the directory the Jellyfin service user could not write into.</summary>
    public string TargetDirectory { get; }
}

/// <summary>
/// Permission detection + actionable messaging for library placement. Kept together with the placer
/// so any placement path (this naive one, a future production placer, or a backend laying out files)
/// surfaces the identical, fix-carrying message instead of a raw <see cref="UnauthorizedAccessException"/>.
/// Detection only — never chmod/chown from the plugin (never silently escalate perms).
/// </summary>
public static class PlacementPermissions
{
    /// <summary>
    /// Builds a <see cref="PlacementPermissionException"/> naming the failing directory and the exact
    /// remediation (chown/chmod for the jellyfin service user). Wrap a caught
    /// <see cref="UnauthorizedAccessException"/> from a create/move/write into the library.
    /// </summary>
    /// <param name="targetDirectory">The directory that could not be written.</param>
    /// <param name="inner">The underlying access exception.</param>
    /// <returns>An exception whose message is safe and useful to show in the app.</returns>
    public static PlacementPermissionException Denied(string targetDirectory, Exception inner)
        => new(BuildMessage(targetDirectory), targetDirectory, inner);

    /// <summary>
    /// Pre-flight check: probe whether the Jellyfin service user can actually write under
    /// <paramref name="root"/> by creating and deleting a throwaway file. On denial, throws the same
    /// actionable <see cref="PlacementPermissionException"/> — so a long download isn't wasted before
    /// the permission problem is reported. Silently succeeds when the root doesn't exist yet (the move
    /// step creates it) or when the probe hits a non-permission I/O error (don't block on transient
    /// conditions; the real move will surface anything that matters).
    /// </summary>
    /// <param name="root">The resolved library root to probe.</param>
    public static void EnsureWritable(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        // Probe the nearest existing ancestor — if the root itself doesn't exist yet, writability of
        // the parent is what determines whether we can create it.
        var probeDir = NearestExistingAncestor(root);
        if (probeDir is null)
        {
            return; // Nothing exists to probe; let the move step attempt creation and report.
        }

        var probeFile = Path.Combine(probeDir, ".jellyfetch-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probeFile))
            {
            }

            File.Delete(probeFile);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw Denied(root, ex);
        }
        catch (IOException)
        {
            // Non-permission I/O hiccup (disk full, path length, transient). Don't pre-emptively fail;
            // the actual placement will surface a real error if one exists.
            TryDeleteProbe(probeFile);
        }
    }

    private static string BuildMessage(string targetDirectory)
        => $"Access denied writing to the library directory '{targetDirectory}'. "
           + "The Jellyfin service user must own and be able to write this directory. "
           + $"On a self-hosted server, fix it with: sudo chown -R jellyfin:jellyfin \"{targetDirectory}\" "
           + $"&& sudo chmod -R u+rwX \"{targetDirectory}\" (then retry the download). "
           + "JellyFetch does not change permissions itself.";

    private static string? NearestExistingAncestor(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
            {
                return null;
            }

            current = parent;
        }

        return null;
    }

    private static void TryDeleteProbe(string probeFile)
    {
        try
        {
            if (File.Exists(probeFile))
            {
                File.Delete(probeFile);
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
