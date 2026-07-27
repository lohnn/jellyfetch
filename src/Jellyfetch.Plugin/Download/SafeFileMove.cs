using System;
using System.Globalization;
using System.IO;

namespace Jellyfetch.Plugin.Download;

/// <summary>
/// What to do when a move target already exists. There is deliberately NO "Overwrite" member: every
/// path in JellyFetch that moves a media file into a library must choose between failing loudly,
/// picking a free name, or skipping — never destroying an existing file (W-058 / the ConvertType
/// data-loss bug: a silent <c>File.Copy(overwrite: true)</c> fallback ate an already-placed episode).
/// </summary>
public enum FileCollisionPolicy
{
    /// <summary>
    /// Refuse the move and throw <see cref="FileCollisionException"/>. For payload files whose name
    /// encodes identity (an episode's <c>SxxEyy</c>, a movie's title): a collision there means two
    /// different files claim the same identity, which only a human can resolve.
    /// </summary>
    Fail,

    /// <summary>
    /// Move to the first free <c>" (1)"</c>, <c>" (2)"</c>, … slot. For bulk placement of files whose
    /// exact name is not an identity claim (the download placer's general case).
    /// </summary>
    UniqueSuffix,

    /// <summary>
    /// Leave the existing file alone, drop the redundant source, and report "not placed" (null). For
    /// shared, content-identical sidecars such as a series-level <c>tvshow.nfo</c> (I-139).
    /// </summary>
    SkipIfExists,
}

/// <summary>
/// Thrown when a media file cannot be placed because a DIFFERENT file already occupies the target
/// path and the collision policy forbids overwriting. An <see cref="IOException"/> subclass so the
/// existing library/placement error paths (which already catch <see cref="IOException"/> and surface
/// its message to the user) report it without new plumbing.
/// </summary>
public sealed class FileCollisionException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="FileCollisionException"/> class.</summary>
    /// <param name="message">The actionable, user-facing message.</param>
    /// <param name="targetPath">The occupied target path.</param>
    /// <param name="inner">The underlying I/O exception, when the collision was detected from one.</param>
    public FileCollisionException(string message, string targetPath, Exception? inner = null)
        : base(message, inner)
    {
        TargetPath = targetPath;
    }

    /// <summary>Gets the target path that was already occupied.</summary>
    public string TargetPath { get; }
}

/// <summary>
/// The single collision-safe file move used by every JellyFetch path that puts a file into a library:
/// the download placer (<see cref="NaiveMediaPlacer"/>) and the library re-ingest / type-conversion
/// layout (<c>TypeConversionLayout</c>). Extracted so the *fixed* collision handling exists once
/// instead of being re-derived (and re-broken) per call site.
///
/// <para><b>The bug this class exists to prevent.</b> <see cref="File.Move(string, string, bool)"/>
/// with <c>overwrite: false</c> can throw <see cref="IOException"/> for TWO unrelated reasons: a
/// cross-device rename, and "the target already exists". Code that treats that single catch as "must
/// be cross-device" and falls back to <c>File.Copy(…, overwrite: true)</c> silently DESTROYS the
/// existing file. The two cases are told apart here by probing <see cref="File.Exists"/> on the
/// target inside the catch — target present ⇒ collision (throw), target absent ⇒ genuine cross-device
/// move (copy with <c>overwrite: false</c>, which can still only ever create, never clobber).</para>
///
/// <para><b>WHICH GUARD IS ACTUALLY LOAD-BEARING — read this before "simplifying" anything here.</b>
/// The <c>catch</c> arm above is NOT what protects this deployment, and believing otherwise is the
/// likeliest way to reintroduce the bug. Measured on .NET 9 / Linux (aarch64, WI-050 check 4):
/// <c>File.Move</c> handles <c>EXDEV</c> <i>internally</i> and does <b>not</b> throw across a device
/// boundary — a move from an overlayfs staging dir to an ext4 library root succeeded outright, and the
/// runtime performed the copy itself. So on this platform the <c>File.Copy</c> "genuine cross-device"
/// arm is unreachable, i.e. dead code, and 20 cross-device placements exercised none of it.</para>
///
/// <para>What actually makes "never overwrite" true here is (1) the <see cref="File.Exists"/>
/// <b>pre-check</b> before the move, and (2) .NET's own <c>overwrite: false</c> semantics — verified
/// adversarially: with a file already at the target, <c>File.Move(…, overwrite: false)</c> throws and
/// the incumbent survives byte-identical, on the same device AND across devices. Do not remove or
/// weaken the pre-check on the theory that the fallback below would catch it.</para>
///
/// <para><b>Keep the fallback anyway.</b> It is dead on .NET 9 / Linux, not dead everywhere: older
/// runtimes and other platforms do surface <c>EXDEV</c> from <c>File.Move</c>, so it remains a correct
/// portability fallback. Deleting it because coverage shows it never runs would remove a valid defence
/// on the strength of one platform's behaviour.</para>
///
/// <para>What DOES reach the catch on this platform is the <b>collision</b> case — <c>File.Move</c>
/// throws when the target exists. Given the pre-check runs first, that is only reachable when the
/// target appears in the window between the pre-check and the move (a TOCTOU race); the
/// <see cref="File.Exists"/> discriminator classifies it correctly and throws rather than copying.
/// Note the historical bug was therefore even worse than its description suggests: on a modern runtime
/// the ONLY way into that catch is the exact situation where a file is already there.</para>
/// </summary>
public static class SafeFileMove
{
    /// <summary>
    /// Moves <paramref name="source"/> to <paramref name="target"/>, creating the target directory and
    /// resolving a collision according to <paramref name="policy"/>. Cross-device moves fall back to
    /// copy+delete. Never overwrites an existing file.
    /// </summary>
    /// <param name="source">The absolute source file path.</param>
    /// <param name="target">The desired absolute target file path.</param>
    /// <param name="policy">How to handle an occupied target.</param>
    /// <returns>
    /// The final path actually written, or <c>null</c> when the move was intentionally skipped
    /// (<see cref="FileCollisionPolicy.SkipIfExists"/> and the target already existed). A skipped file
    /// must not be reported as a placed path and must not fail the operation.
    /// </returns>
    /// <exception cref="FileCollisionException">The target is occupied and the policy is <see cref="FileCollisionPolicy.Fail"/>.</exception>
    /// <exception cref="PlacementPermissionException">The Jellyfin service user cannot write the target directory.</exception>
    public static string? Move(string source, string target, FileCollisionPolicy policy)
    {
        var targetDir = Path.GetDirectoryName(target)!;
        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw PlacementPermissions.Denied(targetDir, ex);
        }

        if (File.Exists(target))
        {
            switch (policy)
            {
                case FileCollisionPolicy.SkipIfExists:
                    TryDeleteSource(source);
                    return null;

                case FileCollisionPolicy.UniqueSuffix:
                    target = ResolveUniqueTarget(target);
                    break;

                default:
                    throw Collision(target);
            }
        }

        try
        {
            File.Move(source, target, overwrite: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw PlacementPermissions.Denied(targetDir, ex);
        }
        catch (IOException ex)
        {
            // Tell the two IOException causes apart instead of assuming "cross-device" (THE bug).
            // On .NET 9/Linux this is the LIVE arm: File.Move throws here because the target exists,
            // not because of EXDEV (the runtime handles that itself). Reached only via a TOCTOU race,
            // since the pre-check above already handled the target-exists case.
            if (File.Exists(target))
            {
                throw Collision(target, ex);
            }

            // Genuine cross-device move: copy + delete. UNREACHABLE on .NET 9/Linux (File.Move does not
            // raise EXDEV there) — kept as a portability fallback for runtimes/platforms that do. See
            // the class remarks: this is not the guard protecting this deployment.
            // overwrite:false is load-bearing — the target provably does not exist right now, and if it
            // appears in this instant we want the throw.
            try
            {
                File.Copy(source, target, overwrite: false);
            }
            catch (UnauthorizedAccessException uex)
            {
                throw PlacementPermissions.Denied(targetDir, uex);
            }
            catch (IOException cex) when (File.Exists(target))
            {
                throw Collision(target, cex);
            }

            // The copy succeeded, so the file IS placed; a lingering source is untidy, not a failure
            // (download staging is deleted wholesale; a library source dir is reported by ghost cleanup).
            TryDeleteSource(source);
        }

        return target;
    }

    /// <summary>
    /// Finds the first genuinely free <c>"stem (N).ext"</c> slot next to <paramref name="target"/>,
    /// re-checking <see cref="File.Exists"/> each iteration (W-058: the original code appended
    /// <c>" (1)"</c> exactly once and never re-checked, so a third colliding file threw).
    /// </summary>
    /// <param name="target">The desired target path.</param>
    /// <returns>The original path when free, else the first free suffixed variant.</returns>
    public static string ResolveUniqueTarget(string target)
    {
        if (!File.Exists(target))
        {
            return target;
        }

        var targetDir = Path.GetDirectoryName(target)!;
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(
                targetDir,
                string.Format(CultureInfo.InvariantCulture, "{0} ({1}){2}", stem, i, ext));
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Builds the collision exception for an occupied target. The message names the exact file so the
    /// user can resolve it, and states plainly that nothing was overwritten.
    /// </summary>
    /// <param name="target">The occupied target path.</param>
    /// <param name="inner">The underlying I/O exception, when there was one.</param>
    /// <returns>The exception to throw.</returns>
    public static FileCollisionException Collision(string target, Exception? inner = null)
        => new(
            $"A file already exists at '{target}' and JellyFetch will not overwrite it. "
            + "Nothing was changed on disk for this file. Rename or remove the existing file (or give "
            + "this one an explicit distinct name, e.g. a different episode number) and retry.",
            target,
            inner);

    private static void TryDeleteSource(string source)
    {
        try
        {
            if (File.Exists(source))
            {
                File.Delete(source);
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
