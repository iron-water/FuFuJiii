package com.mindful.android.services.accessibility

import com.mindful.android.enums.PlatformFeatures
import org.junit.Assert.*
import org.junit.Test

/**
 * Pure metadata checks for [ShortsPlatformRegistry]: the point of the refactor
 * is that a newly added [PlatformFeatures] cannot silently ship without its
 * package name, session gap, and URL markers being wired.
 */
class ShortsPlatformRegistryTest {

    @Test
    fun everyFeatureIsRegisteredWithPackageAndPositiveGap() {
        for (feature in PlatformFeatures.entries) {
            val packageName = ShortsPlatformRegistry.packageFor(feature)
            assertNotNull("missing package mapping for $feature", packageName)
            assertTrue("blank package for $feature", packageName!!.isNotBlank())

            val gap = ShortsPlatformRegistry.maxSessionGapForPackage(packageName)
            assertNotNull("missing session gap for $feature", gap)
            assertTrue("non-positive session gap for $feature", gap!! > 0)
        }
    }

    @Test
    fun sessionGapsMatchOriginalConstants() {
        val expected = mapOf(
            "com.instagram.android" to 90_000L,
            "com.snapchat.android" to 60_000L,
            "com.facebook.katana" to 90_000L,
            "com.reddit.frontpage" to 60_000L,
            "com.google.android.youtube" to 180_000L,
        )
        expected.forEach { (pkg, gap) ->
            assertEquals(gap, ShortsPlatformRegistry.maxSessionGapForPackage(pkg))
        }
    }

    @Test
    fun unknownPackageHasNoSessionGap() {
        assertNull(ShortsPlatformRegistry.maxSessionGapForPackage("com.example.unknown"))
        assertNull(ShortsPlatformRegistry.maxSessionGapForPackage(""))
        // Unofficial YouTube clients are normalized by the manager/service, so
        // the registry must not answer for the raw client package.
        assertNull(
            ShortsPlatformRegistry.maxSessionGapForPackage("app.revanced.android.youtube")
        )
    }

    @Test
    fun officialPackagesMatchFeatures() {
        assertEquals(
            "com.instagram.android",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.INSTAGRAM_REELS)
        )
        assertEquals(
            "com.instagram.android",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.INSTAGRAM_EXPLORE)
        )
        assertEquals(
            "com.snapchat.android",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.SNAPCHAT_SPOTLIGHT)
        )
        assertEquals(
            "com.snapchat.android",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.SNAPCHAT_DISCOVER)
        )
        assertEquals(
            "com.facebook.katana",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.FACEBOOK_REELS)
        )
        assertEquals(
            "com.reddit.frontpage",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.REDDIT_SHORTS)
        )
        assertEquals(
            "com.google.android.youtube",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.YOUTUBE_SHORTS)
        )
    }

    @Test
    fun existingUrlMarkersMatchPositives() {
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://m.youtube.com/shorts/abc123"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.INSTAGRAM_REELS,
                "https://www.instagram.com/reels/xyz"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.SNAPCHAT_SPOTLIGHT,
                "https://web.snapchat.com/spotlight/x"
            )
        )
    }

    @Test
    fun nonMatchingUrlsStayNegative() {
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/watch?v=abc123"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.INSTAGRAM_REELS,
                "https://www.instagram.com/explore/"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.FACEBOOK_REELS,
                "https://m.facebook.com/watch/"
            )
        )
    }

    @Test
    fun redditHasNoBrowserUrlMarkers() {
        assertFalse(
            "Reddit must not gain browser matching during migration",
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.REDDIT_SHORTS,
                "https://www.reddit.com/r/shorts"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.REDDIT_SHORTS, ""
            )
        )
    }

    @Test
    fun craftedUrlWithTargetInQueryNoLongerMatches() {
        // Red evidence for the old contains() semantics: this exact URL was
        // asserted `true` by the removed test
        // `containsSemanticsArePreservedEvenOnCraftedUrls`. It must now be
        // `false` — the target URL inside a foreign host's query is not a
        // real shorts page.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil.example/?u=youtube.com/shorts/x"
            )
        )
    }

    @Test
    fun foreignHostsAndUserinfoAreRejected() {
        // Host suffix/prefix lookalikes must not match.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil-youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com.evil.example/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://notyoutube.com/shorts/x"
            )
        )
        // Arbitrary subdomains are not allowed (only the explicit list).
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil.youtube.com.evil.example/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.INSTAGRAM_REELS,
                "https://api.instagram.com/reels/x"
            )
        )
        // userinfo smuggling: the real host is evil.example.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com@evil.example/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://user:pass@youtube.com.evil.example/shorts/x"
            )
        )
    }

    @Test
    fun embeddedTargetInQueryOrFragmentIsRejected() {
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil.example/?next=youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil.example/#youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://google.com/redirect?u=https://youtube.com/shorts/x"
            )
        )
        // Even on a real host, a marker-looking query string is not a path.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/watch?v=/shorts/x"
            )
        )
    }

    @Test
    fun nonHttpSchemesAndMalformedUrlsAreRejected() {
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "javascript://youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "data:text/html,youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "intent://youtube.com/shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "ftp://youtube.com/shorts/x"
            )
        )
        // No host at all.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https:///shorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                ""
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "   "
            )
        )
    }

    @Test
    fun similarPathPrefixesAndEncodedSegmentsAreRejected() {
        // Path prefix must align to a segment boundary.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/shortsfoo/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/shortz/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.INSTAGRAM_REELS,
                "https://www.instagram.com/reelsxyz/"
            )
        )
        // Encoded slashes / dot segments are never decoded into a match.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://evil.example/youtube.com%2Fshorts%2Fx"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/watch%2f..%2fshorts/x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/%73horts/x"
            )
        )
    }

    @Test
    fun dotSegmentsLiteralOrEncodedAreRejected() {
        // V6 counterexample: these raw paths carry real normalization
        // semantics ("/shorts/../watch" resolves outside /shorts/), so a
        // literal prefix match is unsound — every variant must be false.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/../watch?v=x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/%2e%2e/watch?v=x"
            )
        )
        // Mixed-case / mixed literal+encoded dot segments.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/%2E./watch?v=x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/.%2e/watch?v=x"
            )
        )
        // Dot segments nested deeper inside a matched prefix: conservative
        // reject even though it would normalize back into /shorts/.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/x/../watch?v=x"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/./x"
            )
        )
        // Double-encoded "%252e" decodes once to the literal string "%2e",
        // not to a dot, so it is NOT treated as a dot segment. Under a
        // non-matching host/path it stays negative like any other URL.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/watch?v=%252e%252e"
            )
        )
        // And when it sits inside a real /shorts/ path it is an ordinary
        // segment, not an escape hatch — the URL still matches (the dot-segment
        // guard must not over-reach into arbitrary percent escapes).
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://youtube.com/shorts/%252e/watch"
            )
        )
    }

    @Test
    fun realTargetUrlsStillMatch() {
        // https / http / no scheme; www / m / bare host variants.
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/shorts/abc123"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "http://youtube.com/shorts/abc123"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "m.youtube.com/shorts/abc123"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "www.youtube.com/shorts/abc123"
            )
        )
        // Segment root without trailing slash is still a shorts page.
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/shorts"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.SNAPCHAT_SPOTLIGHT,
                "https://web.snapchat.com/spotlight/x"
            )
        )
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.FACEBOOK_REELS,
                "m.facebook.com/reel/123"
            )
        )
        // Host matching is case-insensitive.
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://WWW.YouTube.COM/shorts/abc123"
            )
        )
        // A legit shorts URL keeps matching even with a real query/fragment.
        assertTrue(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/shorts/abc123?feature=share#frag"
            )
        )
    }

    @Test
    fun ordinaryNonTargetPagesStayNegative() {
        // Normal watch / search / home pages must not be treated as shorts.
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/watch?v=abc123"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/results?search_query=shorts"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com/"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.YOUTUBE_SHORTS,
                "https://www.youtube.com"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.INSTAGRAM_EXPLORE,
                "https://www.instagram.com/"
            )
        )
        assertFalse(
            ShortsPlatformRegistry.matchesExistingUrl(
                PlatformFeatures.FACEBOOK_REELS,
                "https://www.facebook.com/watch/"
            )
        )
    }

    @Test
    fun metadataIsCompleteAndReadOnly() {
        val all = ShortsPlatformRegistry.allMetadata
        assertEquals(PlatformFeatures.entries.toSet(), all.keys)
        assertEquals(PlatformFeatures.entries.size, all.size)
        for ((feature, meta) in all) {
            assertEquals(
                "packageFor disagrees with metadata for $feature",
                meta.packageName, ShortsPlatformRegistry.packageFor(feature)
            )
        }
        // The map must reject mutation (put / remove / clear) with
        // UnsupportedOperationException, not merely cast-fail.
        val original = all[PlatformFeatures.REDDIT_SHORTS]
        assertThrows(UnsupportedOperationException::class.java) {
            @Suppress("UNCHECKED_CAST")
            (all as MutableMap<PlatformFeatures, Any>)[PlatformFeatures.REDDIT_SHORTS] =
                "tampered"
        }
        assertThrows(UnsupportedOperationException::class.java) {
            @Suppress("UNCHECKED_CAST")
            (all as MutableMap<PlatformFeatures, Any>).clear()
        }
        // Internal state must not have been written through.
        assertEquals(original, all[PlatformFeatures.REDDIT_SHORTS])
        assertEquals(
            "com.reddit.frontpage",
            ShortsPlatformRegistry.packageFor(PlatformFeatures.REDDIT_SHORTS)
        )
    }

    @Test
    fun urlMarkersAreDeeplyUnmodifiable() {
        for (feature in PlatformFeatures.entries) {
            val meta = ShortsPlatformRegistry.allMetadata[feature]!!
            // add / set(index) / remove / clear must all throw; a plain
            // Kotlin listOf() is only read-only at compile time and MutableList
            // set() on an unmodifiableList must fail too.
            assertThrows(UnsupportedOperationException::class.java) {
                @Suppress("UNCHECKED_CAST")
                (meta.urlMarkers as MutableList<String>).add("evil.example/")
            }
            assertThrows(UnsupportedOperationException::class.java) {
                @Suppress("UNCHECKED_CAST")
                (meta.urlMarkers as MutableList<String>).clear()
            }
            if (meta.urlMarkers.isNotEmpty()) {
                assertThrows(UnsupportedOperationException::class.java) {
                    @Suppress("UNCHECKED_CAST")
                    (meta.urlMarkers as MutableList<String>)[0] = "evil.example/"
                }
                assertThrows(UnsupportedOperationException::class.java) {
                    @Suppress("UNCHECKED_CAST")
                    (meta.urlMarkers as MutableList<String>).removeAt(0)
                }
            }
            // Values must still be the original markers for this feature.
            assertEquals(
                "urlMarkers drifted for $feature",
                ShortsPlatformRegistry.allMetadata[feature]!!.urlMarkers,
                meta.urlMarkers
            )
        }
    }
}
