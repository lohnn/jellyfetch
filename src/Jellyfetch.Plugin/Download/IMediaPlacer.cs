using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfetch.Plugin.Download;

/// <summary>
/// Places completed downloads into the Jellyfin library roots with names metadata providers can match.
/// The core registers <c>NaiveMediaPlacer</c>, which is the production placer in practice: by design
/// each download backend lays out its own naming/subtree in staging and returns
/// <see cref="DownloadResult.PreLaidOut"/> = true, and the placer moves that tree verbatim under the
/// correct library root (with a write-permission pre-flight). Its own Series/Movie/Other scheme is a
/// correct fallback applied only to non-pre-laid-out inputs. This is the settled architecture — see
/// AGENTS.md "Naming &amp; placement" — not a placeholder awaiting replacement.
/// </summary>
public interface IMediaPlacer
{
    /// <summary>
    /// Moves the files in <paramref name="result"/> from staging into the appropriate library root.
    /// The root is resolved from the Jellyfin libraries the user defined (not configured paths): an
    /// explicit <paramref name="libraryId"/> targets that library; otherwise the result's category picks
    /// the first matching-type library. Only how the root is resolved changed — this still returns the
    /// same <see cref="PlacementResult"/> shape and preserves each backend's pre-laid-out subtree.
    /// </summary>
    /// <param name="result">The completed download result (files still in staging).</param>
    /// <param name="stagingDirectory">The staging directory the files live under.</param>
    /// <param name="libraryId">The explicit placement-library id (from the submission), or null for category-driven Auto placement.</param>
    /// <param name="declaredCategory">
    /// The USER'S DECLARED category from the submission (<see cref="DownloadRequest.CategoryHint"/>,
    /// normalized so <see cref="MediaCategory.Auto"/> ⇒ null = "no declaration"). When present it
    /// OUTRANKS <c>result.Metadata.Category</c> — the backend's recomputed guess — for both library-root
    /// selection and the fallback layout. This parameter is the fix for a real bug: the declaration used
    /// to be write-only (assigned onto the job and never read), so
    /// <c>POST /Jellyfetch/Downloads {"Category":"Series"}</c> was inert. Rationale: an ordinal-only file
    /// name ("001 - Foo.mp4") is irreducibly ambiguous between "episode N of a series" and "item N of a
    /// box set", and no filename evidence resolves it — so the user's declaration selects the KIND while
    /// the backend's parser supplies the NUMBER. Null ⇒ behave exactly as before (metadata-driven).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The final absolute paths of the placed files.</returns>
    Task<PlacementResult> PlaceAsync(
        DownloadResult result,
        string stagingDirectory,
        string? libraryId,
        MediaCategory? declaredCategory,
        CancellationToken cancellationToken);
}

/// <summary>Result of a placement operation.</summary>
public class PlacementResult
{
    /// <summary>Gets or sets the final absolute paths of all placed files.</summary>
    public IReadOnlyList<string> FinalPaths { get; set; } = new List<string>();

    /// <summary>Gets or sets the library root the files were placed under (for scoped library scan).</summary>
    public string? LibraryRootUsed { get; set; }
}
