using System;
using System.Globalization;
using System.Text;

namespace Jellyfetch.Plugin.Media;

/// <summary>
/// The single place that renders a Jellyfin <c>&lt;episodedetails&gt;</c> NFO body.
///
/// <para><b>Why this exists in a neutral namespace.</b> Two independent code paths need to write an
/// episode sidecar: the DOWNLOAD path (<c>Download/WebMedia/MediaOrganizer</c>, owned by
/// media-downloader) and the LIBRARY RE-INGEST path (<c>Api/TypeConversionLayout</c>, owned by
/// jellyfin-plugin). Two bugs in this repo already came from exactly that duplication — the
/// <c>tvshow.nfo</c> write-if-absent semantics (I-139) and the placement-collision policy (W-058)
/// were each fixed in ONE of the two parallel paths and not the other. A third copy of the NFO body
/// would be the third instance of the same mistake, so the XML shape lives here and both callers
/// render through it.</para>
///
/// <para>What deliberately does NOT live here is the POLICY of what to put in the fields: the
/// download path defaults an unknown season to 1 and an unknown episode to 0 because svtplay-dl's
/// probe always states a kind, whereas the re-ingest path omits both because the FILENAME is the
/// proven authority for numbering there (see <see cref="Api.TypeConversionLayout"/>). Each caller
/// keeps its own semantics and passes resolved values in; this type only decides how they are
/// spelled as XML.</para>
/// </summary>
internal static class EpisodeNfoBody
{
    /// <summary>
    /// Renders an <c>&lt;episodedetails&gt;</c> document. Elements are emitted in Kodi/Jellyfin's
    /// conventional order (title, showtitle, season, episode, plot, aired); every optional field is
    /// omitted entirely when null/blank rather than written empty, because an empty element is a
    /// positive assertion of "no value" to Jellyfin's NFO reader while an absent one leaves the field
    /// open for a provider to fill.
    /// </summary>
    /// <param name="title">The episode's own title (required — this is the whole point of the sidecar).</param>
    /// <param name="showTitle">The series name, or null/blank to omit <c>&lt;showtitle&gt;</c>.</param>
    /// <param name="season">The season number, or null to omit <c>&lt;season&gt;</c>.</param>
    /// <param name="episode">The episode number, or null to omit <c>&lt;episode&gt;</c>.</param>
    /// <param name="plot">Plot/description, carried verbatim from a source NFO (never fabricated, I-118), or null.</param>
    /// <param name="aired">Aired date, carried verbatim from a source NFO, or null.</param>
    /// <returns>The NFO XML body.</returns>
    public static string Build(
        string title,
        string? showTitle = null,
        int? season = null,
        int? episode = null,
        string? plot = null,
        string? aired = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<episodedetails>");
        sb.AppendLine("  <title>" + Escape(title) + "</title>");
        if (!string.IsNullOrWhiteSpace(showTitle))
        {
            sb.AppendLine("  <showtitle>" + Escape(showTitle!) + "</showtitle>");
        }

        if (season is { } s)
        {
            sb.AppendLine("  <season>" + s.ToString(CultureInfo.InvariantCulture) + "</season>");
        }

        if (episode is { } e)
        {
            sb.AppendLine("  <episode>" + e.ToString(CultureInfo.InvariantCulture) + "</episode>");
        }

        if (!string.IsNullOrWhiteSpace(plot))
        {
            sb.AppendLine("  <plot>" + Escape(plot!.Trim()) + "</plot>");
        }

        if (!string.IsNullOrWhiteSpace(aired))
        {
            sb.AppendLine("  <aired>" + Escape(aired!.Trim()) + "</aired>");
        }

        sb.AppendLine("</episodedetails>");
        return sb.ToString();
    }

    /// <summary>Escapes XML text content (the <c>&amp; &lt; &gt; "</c> set).</summary>
    /// <param name="value">The raw text.</param>
    /// <returns>The escaped text.</returns>
    public static string Escape(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
}
