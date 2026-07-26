package se.lohnn.jellyfetch.share

import androidx.compose.runtime.Composable
import androidx.compose.ui.tooling.preview.Preview
import com.android.tools.screenshot.PreviewTest
import se.lohnn.jellyfetch.api.LibraryInfo
import se.lohnn.jellyfetch.api.SubmitCategory
import se.lohnn.jellyfetch.ui.theme.JellyFetchTheme

/**
 * Screenshot-test previews for the share/confirm UI. Renders the stateless
 * [ShareConfirmScreen] (the intent-resolution logic is NOT here — I-099, see
 * ShareActivity) for a URL, a magnet, and a torrent file, light + dark, plus the
 * v2 library picker (Auto default, and an explicitly-selected library).
 */
private val sampleLibraries = listOf(
    LibraryInfo(id = "lib-movies", name = "Movies", collectionType = "movies", isPlaceable = true),
    LibraryInfo(id = "lib-tv", name = "TV Shows", collectionType = "tvshows", isPlaceable = true),
    LibraryInfo(id = null, name = "Photos", collectionType = null, isPlaceable = false),
)

@Composable
private fun PreviewShare(
    typeLabel: String,
    content: String,
    dark: Boolean,
    picker: LibraryPickerUi = LibraryPickerUi(libraries = sampleLibraries),
    categoryPicker: CategoryPickerUi = CategoryPickerUi(),
) {
    JellyFetchTheme(darkTheme = dark) {
        ShareConfirmScreen(
            typeLabel = typeLabel,
            content = content,
            picker = picker,
            categoryPicker = categoryPicker,
            onCancel = {},
            onSend = {},
        )
    }
}

@PreviewTest
@Preview(name = "Share · URL · light", widthDp = 360, heightDp = 420)
@Composable
fun ShareUrlLight() = PreviewShare(
    typeLabel = "Link",
    content = "https://www.svtplay.se/video/abc123/some-program/episode-4",
    dark = false,
)

@PreviewTest
@Preview(name = "Share · magnet · dark", widthDp = 360, heightDp = 420)
@Composable
fun ShareMagnetDark() = PreviewShare(
    typeLabel = "Link",
    content = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a&dn=Example",
    dark = true,
)

@PreviewTest
@Preview(name = "Share · torrent · light", widthDp = 360, heightDp = 420)
@Composable
fun ShareTorrentLight() = PreviewShare(
    typeLabel = "Torrent file",
    content = "ubuntu-24.04-desktop-amd64.iso.torrent",
    dark = false,
)

@PreviewTest
@Preview(name = "Share · library picked · light", widthDp = 360, heightDp = 440)
@Composable
fun ShareLibraryPickedLight() = PreviewShare(
    typeLabel = "Link",
    content = "https://www.svtplay.se/video/abc123/some-program/episode-4",
    dark = false,
    picker = LibraryPickerUi(selectionLabel = "TV Shows", libraries = sampleLibraries),
)

/**
 * The kind declaration — the whole point of the Part 1 change. Four segments on a
 * 360dp-wide screen is the tightest realistic case, so it gets its own preview:
 * if "Series" ever ellipsises, this is where it shows up.
 */
@PreviewTest
@Preview(name = "Share \u00b7 kind Auto (default) \u00b7 light", widthDp = 360, heightDp = 420)
@Composable
fun ShareCategoryAutoLight() = PreviewShare(
    typeLabel = "Link",
    content = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a&dn=Wayside",
    dark = false,
    categoryPicker = CategoryPickerUi(selected = SubmitCategory.AUTO),
)

@PreviewTest
@Preview(name = "Share \u00b7 kind Series declared \u00b7 light", widthDp = 360, heightDp = 420)
@Composable
fun ShareCategorySeriesLight() = PreviewShare(
    typeLabel = "Link",
    content = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a&dn=Wayside",
    dark = false,
    categoryPicker = CategoryPickerUi(selected = SubmitCategory.SERIES),
)

@PreviewTest
@Preview(name = "Share \u00b7 kind Series declared \u00b7 dark", widthDp = 360, heightDp = 420)
@Composable
fun ShareCategorySeriesDark() = PreviewShare(
    typeLabel = "Torrent file",
    content = "Wayside.S01.COMPLETE.torrent",
    dark = true,
    categoryPicker = CategoryPickerUi(selected = SubmitCategory.SERIES),
)

/** Narrowest realistic phone — the four-segment width trade-off under stress. */
@PreviewTest
@Preview(name = "Share \u00b7 kind selector \u00b7 narrow", widthDp = 320, heightDp = 420)
@Composable
fun ShareCategoryNarrow() = PreviewShare(
    typeLabel = "Link",
    content = "https://www.svtplay.se/video/abc123/some-program/episode-4",
    dark = false,
    categoryPicker = CategoryPickerUi(selected = SubmitCategory.MOVIE),
)
