package com.mindful.android.services.accessibility

import com.mindful.android.AppConstants.FACEBOOK_PACKAGE
import com.mindful.android.AppConstants.INSTAGRAM_PACKAGE
import com.mindful.android.AppConstants.REDDIT_PACKAGE
import com.mindful.android.AppConstants.SNAPCHAT_PACKAGE
import com.mindful.android.AppConstants.YOUTUBE_PACKAGE
import com.mindful.android.enums.PlatformFeatures
import java.net.URI
import java.net.URISyntaxException
import java.util.Collections

/**
 * Central, read-only registry of the wiring metadata for every existing
 * short-form content feature.
 *
 * It is keyed by [PlatformFeatures] and must cover every enum entry, so a newly
 * added feature cannot silently ship without an official package name, a session
 * gap duration or its existing URL markers.
 *
 * URL matching is now a real host + path check (see [matchesExistingUrl]):
 * `urlMarkers` still describe the per-feature `<host>/<path>/` prefixes, but
 * a URL only matches when its parsed host belongs to the feature's allow-list
 * and its path starts with a marker path at a segment boundary. Crafted URLs
 * that merely contain a marker inside the query, fragment or a foreign host
 * no longer match.
 */
internal object ShortsPlatformRegistry {

    /**
     * Wiring metadata for a single short-form content feature.
     *
     * @param packageName official application package handled by
     *   [ShortsPlatformManager] (YouTube unofficial clients resolve to the
     *   official package before lookup).
     * @param maxSessionGapMs maximum gap between two block events that is still
     *   counted as the same short-content session (matches the previous
     *   `maxAllowedDuration` table).
     * @param urlMarkers existing browser URL `contains` markers; empty for
     *   features with no browser support (currently Reddit).
     */
    internal data class PlatformMetadata(
        val packageName: String,
        val maxSessionGapMs: Long,
        val urlMarkers: List<String>,
    )

    private val metadata: Map<PlatformFeatures, PlatformMetadata> = mapOf(
        PlatformFeatures.INSTAGRAM_REELS to PlatformMetadata(
            packageName = INSTAGRAM_PACKAGE,
            maxSessionGapMs = 90 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf("instagram.com/reels/", "m.instagram.com/reels/")
            ),
        ),
        PlatformFeatures.INSTAGRAM_EXPLORE to PlatformMetadata(
            packageName = INSTAGRAM_PACKAGE,
            maxSessionGapMs = 90 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf("instagram.com/explore/", "m.instagram.com/explore/")
            ),
        ),
        PlatformFeatures.SNAPCHAT_SPOTLIGHT to PlatformMetadata(
            packageName = SNAPCHAT_PACKAGE,
            maxSessionGapMs = 60 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf(
                    "snapchat.com/spotlight/",
                    "m.snapchat.com/spotlight/",
                    "web.snapchat.com/spotlight/",
                )
            ),
        ),
        PlatformFeatures.SNAPCHAT_DISCOVER to PlatformMetadata(
            packageName = SNAPCHAT_PACKAGE,
            maxSessionGapMs = 60 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf(
                    "snapchat.com/discover/",
                    "m.snapchat.com/discover/",
                    "web.snapchat.com/discover/",
                )
            ),
        ),
        PlatformFeatures.FACEBOOK_REELS to PlatformMetadata(
            packageName = FACEBOOK_PACKAGE,
            maxSessionGapMs = 90 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf("facebook.com/reel/", "m.facebook.com/reel/")
            ),
        ),
        PlatformFeatures.REDDIT_SHORTS to PlatformMetadata(
            packageName = REDDIT_PACKAGE,
            maxSessionGapMs = 60 * 1000L,
            // Reddit has no browser URL support; keep the marker list empty.
            urlMarkers = Collections.unmodifiableList(emptyList()),
        ),
        PlatformFeatures.YOUTUBE_SHORTS to PlatformMetadata(
            packageName = YOUTUBE_PACKAGE,
            maxSessionGapMs = 3 * 60 * 1000L,
            urlMarkers = Collections.unmodifiableList(
                listOf("youtube.com/shorts/", "m.youtube.com/shorts/")
            ),
        ),
    )

    /**
     * Parsed form of [PlatformMetadata.urlMarkers]:
     * [allowedHosts] is the explicit set of hosts this feature answers for —
     * the marker hosts themselves plus the official bare domain and its `www`
     * / `m` variants (Snapchat's `web` host already appears in its markers).
     * No other subdomains or suffixes are allowed.
     * [pathPrefixes] keeps each marker's `/path/` prefix verbatim.
     */
    private class UrlRule(
        val allowedHosts: Set<String>,
        val pathPrefixes: List<String>,
    )

    private val urlRules: Map<PlatformFeatures, UrlRule> =
        metadata.mapValues { (_, meta) ->
            val hosts = linkedSetOf<String>()
            for (marker in meta.urlMarkers) {
                hosts.add(marker.substringBefore('/'))
            }
            if (hosts.isNotEmpty()) {
                val base = hosts.minByOrNull { it.length }!!
                hosts.add(base)
                hosts.add("www.$base")
                hosts.add("m.$base")
            }
            UrlRule(
                allowedHosts = Collections.unmodifiableSet(hosts),
                pathPrefixes = Collections.unmodifiableList(
                    meta.urlMarkers.map { "/" + it.substringAfter('/') }
                ),
            )
        }

    /**
     * `mapOf` still returns a LinkedHashMap at runtime on the JVM; wrap it so a
     * leaked `allMetadata` view cannot be cast to `MutableMap` and written
     * through into registry state.
     */
    private val immutableMetadata: Map<PlatformFeatures, PlatformMetadata> =
        Collections.unmodifiableMap(metadata)

    init {
        // A feature missing from this table must fail loudly instead of being
        // silently unwired at runtime.
        require(metadata.keys == PlatformFeatures.entries.toSet()) {
            "ShortsPlatformRegistry must cover every PlatformFeatures entry"
        }
        require(metadata.values.all { it.maxSessionGapMs > 0 }) {
            "ShortsPlatformRegistry session gaps must be positive"
        }
    }

    /**
     * Truly read-only view of every feature's wiring metadata. The Kotlin
     * `Map` type is only a compile-time projection, so this returns
     * [Collections.unmodifiableMap] instead of the live backing table.
     */
    internal val allMetadata: Map<PlatformFeatures, PlatformMetadata>
        get() = immutableMetadata

    /**
     * @return the official package wired to [feature], or null when the feature
     *   is not registered (cannot happen while the coverage invariant holds).
     */
    internal fun packageFor(feature: PlatformFeatures): String? =
        metadata[feature]?.packageName

    /**
     * @return the session gap wired to [packageName], or null for packages that
     *   are not an official shorts platform package.
     */
    internal fun maxSessionGapForPackage(packageName: String): Long? =
        metadata.values.firstOrNull { it.packageName == packageName }?.maxSessionGapMs

    internal fun matchesExistingUrl(feature: PlatformFeatures, url: String): Boolean {
        val rule = urlRules[feature] ?: return false
        if (rule.allowedHosts.isEmpty()) return false
        val trimmed = url.trim()
        if (trimmed.isEmpty()) return false

        val candidate =
            if (SCHEME_PATTERN.matcher(trimmed).find()) trimmed
            else "https://$trimmed"

        val uri = try {
            URI(candidate)
        } catch (e: URISyntaxException) {
            return false
        }

        val scheme = uri.scheme?.lowercase() ?: return false
        if (scheme != "http" && scheme != "https") return false
        // Never trust URLs that smuggle credentials or fail to carry a host.
        if (uri.userInfo != null) return false
        val host = uri.host?.lowercase() ?: return false
        if (host.isEmpty() || host !in rule.allowedHosts) return false

        // rawPath is never decoded: encoded slashes / segments therefore
        // cannot fake a marker prefix, and the query / fragment are ignored.
        val path = uri.rawPath ?: return false
        // Reject any path whose segments contain a literal or single-encoded
        // dot segment ("." / ".." / %2e variants). Those carry normalization
        // semantics ("/shorts/../watch" resolves to "/watch") so a prefix
        // match on the raw text is unsound. Deliberately narrow: only exact
        // '.'/'..' segments after decoding each segment's %2e bytes once —
        // other percent escapes are left untouched and never recurse.
        for (segment in path.split('/')) {
            if (isDotSegment(segment)) return false
        }
        for (prefix in rule.pathPrefixes) {
            if (path.startsWith(prefix)) return true
            // Allow the segment root without its trailing slash
            // ("/shorts" for prefix "/shorts/").
            if (path == prefix.dropLast(1)) return true
        }
        return false
    }

    /**
     * True when [segment] is exactly `.`/`..` or the same bytes written with
     * any mix of `%2e` escapes (case-insensitive), e.g. `.`, `..`, `%2e`,
     * `%2E.`, `.%2e`, `%2e%2E`. A single decode of only the `%2e` escape is
     * performed; other escapes are not unfolded, so `%252e` (which decodes to
     * a literal "%2e" string, not a dot) does not match.
     */
    private fun isDotSegment(segment: String): Boolean {
        if (segment.isEmpty() || segment.length > 6) return false
        val decoded = DOT_ESCAPE.replace(segment.lowercase()) { "." }
        return decoded == "." || decoded == ".."
    }

    private val DOT_ESCAPE = Regex("%2e")

    private val SCHEME_PATTERN =
        java.util.regex.Pattern.compile("^[a-zA-Z][a-zA-Z0-9+.-]*:")
}
