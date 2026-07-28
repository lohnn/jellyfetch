using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Jellyfetch.Plugin.Media;

/// <summary>
/// Decides what a placement does when the <c>(season, episode)</c> slot it wants is already held by a
/// different file — the "two encodes of one show" case, and every other cause of an occupied slot.
///
/// <para><b>This is OCCUPIED-SLOT ROUTING, not alternate-version detection, and the distinction is
/// deliberate.</b> A slot can be occupied for at least four reasons: a genuine alternate encode; a
/// re-download of the same thing; two different shows whose names collapse to one (The Office UK/US);
/// or a mis-numbered file. At the slot level these are OBSERVATIONALLY IDENTICAL, and the one
/// discriminator — the quality tag — is destroyed upstream by design: <c>ReleaseNameParser</c> strips
/// the tag block to derive a clean series name, so by placement time the incumbent's own name no
/// longer says whether it was 1080p or 2160p. Any "is this an alternate?" predicate written here
/// would therefore fire on 100% of collisions, which per I-233 is not a derivation but a constant
/// wearing a name that claims a discrimination it does not perform.</para>
///
/// <para><b>Why that does not matter.</b> The correct ACTION is the same for all four causes: put the
/// newcomer somewhere distinct. Alternate encode ⇒ exactly right. Re-download ⇒ a redundant copy the
/// user can delete. Two different shows ⇒ separated, which is what they needed anyway. Mis-numbered
/// file ⇒ separated instead of producing duplicate rows. In every branch the outcome is at least as
/// good as the previous behaviour (a <c>" (1)"</c> suffix in the SAME folder), which is what produced
/// the reported bug: two files claiming one episode make Jellyfin show two Episode items with
/// unrecoverable ordering — measured on 10.11.11 with providers disabled, it does NOT merge them into
/// one item with two versions. So the policy keys on the thing that is exactly computable (slot
/// occupancy) and never claims to know why.</para>
///
/// <para><b>The unit of decision is the DOWNLOAD, not the file.</b> Routing per file would split one
/// physical payload across two destinations whenever the user already holds part of a season — e.g.
/// they have episodes 1-10, download a 13-episode alternate pack, and episodes 11-13 land in the
/// original folder while 1-10 go elsewhere. Half a season in each place is worse than either whole
/// outcome. So a single occupied slot anywhere in a download routes ALL of that download's files.
/// (A resolve-time fan-out — SVT/playlist — is genuinely N independent downloads, each with its own
/// placement call, so there "per download" correctly means "per episode": a new episode still joins
/// the existing series and only a true duplicate is separated.)</para>
///
/// <para><b>TWO DISPOSITIONS, ONE POLICY — and the asymmetry is DECIDED, not unfinished.</b> Both
/// paths that can land an episode consult this type, and both share the same detection primitive
/// (<see cref="EpisodeSlots"/>) and the same never-overwrite guarantee. They deliberately take
/// DIFFERENT actions, because they are different acts:</para>
/// <list type="table">
///   <item>
///     <term>Download placement (<c>Download/NaiveMediaPlacer</c>) ⇒ <b>REROUTE</b>
///     (<see cref="PlanRerouting"/>)</term>
///     <description>Unattended, and nobody named a destination: the series folder came from a
///     backend's parser, i.e. a guess. There is no user present to answer a question, and refusing
///     means discarding a payload that already cost bandwidth and time. Silently moving a guess aside
///     is cheap and honest.</description>
///   </item>
///   <item>
///     <term>Library re-file / convert (<c>Api/TypeConversionLayout</c>) ⇒ <b>REFUSE</b>
///     (<see cref="DescribeRefusal"/>)</term>
///     <description>Synchronous, user-initiated, and the destination is NAMED — by the caller's own
///     <c>SeriesName</c>/<c>Season</c>/<c>Episode</c>, or derived for them and reported back. Three
///     reasons refusal wins here. (1) Rerouting would return success while producing an item under a
///     name the caller did not choose; they would look for what they asked for, find it unchanged,
///     and conclude nothing happened — while a second series quietly exists. (2) The caller CAN act:
///     <c>Reclassify</c>/<c>ConvertType</c> accept an explicit <c>Season</c>/<c>Episode</c> (the
///     common cause here is a MIS-NUMBERED source, which no reroute fixes), an explicit
///     <c>SeriesName</c> (the manual equivalent of the reroute), and an explicit <c>LibraryId</c>
///     (keep both encodes, in separate libraries). A download submission has none of those knobs.
///     (3) Decisively: <b>this path is the manual override for the other one.</b> If the download path
///     files something into <c>"Show (2)"</c> and the user disagrees, re-filing is how they correct
///     it. If re-filing ALSO auto-rerouted, there would be no way to ever place a file into an
///     occupied slot deliberately — a system whose every path auto-routes has no authority left that
///     can say "no, I mean THERE". The escape hatch must be able to fail loudly.</description>
///   </item>
/// </list>
/// <para>Refusal is also the pre-existing, DOCUMENTED contract of that endpoint (<c>docs/api.md</c>,
/// ConvertType <c>400</c>), so this is the disposition that needs no tombstone. What it did need — and
/// now has — is a refusal message that names the holder AND the alternatives, produced HERE rather
/// than hand-rolled at the throw site, so the two dispositions cannot drift into two policies.</para>
/// </summary>
public static class OccupiedSlotRouting
{
    /// <summary>The season-folder name prefix that marks a path segment as carrying an episode slot.</summary>
    private const string SeasonFolderPrefix = "Season ";

    /// <summary>
    /// Examines the staging-relative paths of one download against the destination root and decides
    /// whether the download must be routed aside, returning the series-folder rename to apply.
    /// </summary>
    /// <param name="root">The resolved library root the download would be placed under.</param>
    /// <param name="stagingRelativePaths">Every file's path relative to the staging directory.</param>
    /// <returns>
    /// A map of original first-segment (series folder) name → replacement name. EMPTY when nothing is
    /// occupied, which is the overwhelmingly common case and must stay a no-op: a first-and-only
    /// download of a series nobody has is not touched by this code at all.
    /// </returns>
    public static IReadOnlyDictionary<string, string> PlanRerouting(
        string root,
        IEnumerable<string> stagingRelativePaths)
    {
        if (string.IsNullOrWhiteSpace(root) || stagingRelativePaths is null)
        {
            return EmptyMap;
        }

        // Group by the series folder (first path segment). Each series folder is decided independently:
        // one download normally contains exactly one, but a payload carrying two shows should not have
        // an untouched one dragged aside by the other's collision.
        var bySeriesFolder = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var relative in stagingRelativePaths)
        {
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            var segments = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

            // Only a {Series}/Season NN/{file} shape can carry an episode slot. A movie
            // ({Title (Year)}/{Title (Year)}.mkv) or a bare file has no slot to collide on and keeps
            // its existing behaviour untouched.
            if (segments.Length < 3)
            {
                continue;
            }

            if (!bySeriesFolder.TryGetValue(segments[0], out var list))
            {
                list = new List<string>();
                bySeriesFolder[segments[0]] = list;
            }

            list.Add(relative);
        }

        Dictionary<string, string>? rewrites = null;
        foreach (var (seriesFolder, relatives) in bySeriesFolder)
        {
            if (!AnySlotOccupied(root, seriesFolder, relatives))
            {
                continue;
            }

            rewrites ??= new Dictionary<string, string>(StringComparer.Ordinal);
            rewrites[seriesFolder] = FindFreeSiblingFolder(root, seriesFolder);
        }

        return rewrites ?? EmptyMap;
    }

    /// <summary>
    /// True when any episode this download would place is already claimed by a file on disk.
    /// </summary>
    /// <param name="root">The library root.</param>
    /// <param name="seriesFolder">The series folder name (first staging segment).</param>
    /// <param name="relatives">Staging-relative paths belonging to that series folder.</param>
    /// <returns>Whether at least one slot is taken.</returns>
    private static bool AnySlotOccupied(string root, string seriesFolder, IEnumerable<string> relatives)
    {
        foreach (var relative in relatives)
        {
            var segments = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var seasonFolder = segments[^2];
            if (!seasonFolder.StartsWith(SeasonFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Only a payload file claims a slot; a sidecar riding along does not.
            if (!EpisodeSlots.TryReadEpisodeNumber(Path.GetFileNameWithoutExtension(segments[^1]), out var episode))
            {
                continue;
            }

            var seasonDir = Path.Combine(root, seriesFolder, seasonFolder);
            if (EpisodeSlots.FindHolder(seasonDir, episode) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the first free <c>"{Series} (2)"</c>, <c>"{Series} (3)"</c>, … sibling directory next to
    /// the occupied series folder.
    ///
    /// <para>The number is read from the DISK each time, never from a counter local to one call: the
    /// download path and the move path are invoked independently and repeatedly, and a per-call index
    /// cannot see what a previous call already created (I-230). Numbering starts at 2 because the
    /// incumbent is conceptually "(1)" — the user sees "Show" and "Show (2)", which reads as a second
    /// copy rather than as an error.</para>
    ///
    /// <para>Deliberately NOT named after the quality tag ("Show [2160p]"): the tag has been stripped
    /// upstream and is not reliably available here, and inventing one we cannot verify would assert a
    /// fact about the payload that nothing checked. A neutral ordinal is honest about what we know.</para>
    /// </summary>
    /// <param name="root">The library root.</param>
    /// <param name="seriesFolder">The occupied series folder name.</param>
    /// <returns>A folder name that does not yet exist under <paramref name="root"/>.</returns>
    private static string FindFreeSiblingFolder(string root, string seriesFolder)
    {
        for (var i = 2; ; i++)
        {
            var candidate = string.Format(CultureInfo.InvariantCulture, "{0} ({1})", seriesFolder, i);
            var candidatePath = Path.Combine(root, candidate);
            if (!Directory.Exists(candidatePath))
            {
                return candidate;
            }

            // An existing sibling is only reusable if it does not itself already hold these episodes;
            // but proving that per-episode here would re-open the same question one level down, so we
            // simply take the next free NAME. Untidy at worst, never lossy.
        }
    }

    /// <summary>
    /// Applies a rewrite map to one staging-relative path, replacing only the first segment.
    /// </summary>
    /// <param name="relative">The staging-relative path.</param>
    /// <param name="rewrites">The map from <see cref="PlanRerouting"/>.</param>
    /// <returns>The rewritten relative path, or the original when nothing applies.</returns>
    public static string ApplyRewrite(string relative, IReadOnlyDictionary<string, string> rewrites)
    {
        if (rewrites is null || rewrites.Count == 0 || string.IsNullOrWhiteSpace(relative))
        {
            return relative;
        }

        var segments = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !rewrites.TryGetValue(segments[0], out var replacement))
        {
            return relative;
        }

        segments[0] = replacement;
        return string.Join(Path.DirectorySeparatorChar, segments);
    }

    /// <summary>
    /// The REFUSE disposition's message: the text a user-initiated re-file returns when the slot it was
    /// told to fill is already held.
    ///
    /// <para>It lives here, beside <see cref="PlanRerouting"/>, for a structural reason rather than a
    /// tidiness one. A refusal and a reroute are the two halves of ONE policy, and this repo has
    /// repeatedly produced bugs of the "fixed in one of several parallel paths" shape (I-139, W-058,
    /// and the four instances W-106 records). Keeping the refusal text at its throw site would let the
    /// two halves drift silently until nobody could tell whether the difference was a decision or an
    /// omission — which is exactly the state this work item inherited.</para>
    ///
    /// <para>A refusal is only coherent if it names BOTH the obstacle and a way past it, so this states
    /// the holder's exact path, that nothing moved, and all three escapes the endpoint actually offers:
    /// re-number (the source was mis-numbered), rename (it is a genuinely different show), or re-target
    /// (it is a second encode you want to keep — put it in another library). Dropping any one of them
    /// turns "refused" into "stuck".</para>
    /// </summary>
    /// <param name="seriesName">The series the caller asked to file under.</param>
    /// <param name="season">The season number of the contested slot.</param>
    /// <param name="episode">The episode number of the contested slot.</param>
    /// <param name="holder">The absolute path of the file already claiming that slot.</param>
    /// <returns>The user-facing refusal message.</returns>
    public static string DescribeRefusal(string seriesName, int season, int episode, string holder)
        => string.Format(
            CultureInfo.InvariantCulture,
            "Episode S{0:D2}E{1:D2} of '{2}' already exists at '{3}'. JellyFetch refused to overwrite it "
            + "and moved NOTHING. Choose one: retry with an explicit Season/Episode if this file is a "
            + "different episode; retry with a different SeriesName if it is a different show; or retry "
            + "with an explicit LibraryId to keep this second version in another library. (Unattended "
            + "DOWNLOADS resolve this automatically by filing into a '{2} (2)' folder — a re-file does "
            + "not, because you named the destination and only you can say which of these you meant.)",
            season,
            episode,
            seriesName,
            holder);

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
