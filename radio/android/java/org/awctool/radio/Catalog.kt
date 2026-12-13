package org.awctool.radio

import java.util.Collections
import java.util.Locale

/**
 * Unified catalog of all packs in the pack folder (.radiopak, .podpak, .scorepak, .newspak, .playlistpak).
 */
internal class Catalog private constructor(
    @JvmField val stations: List<Library.Station>,
    @JvmField val podcasts: List<Library.Station>,
    @JvmField val scores: List<Library.Station>,
    @JvmField val playlists: List<Library.Station>,
    private val packs: Map<String, Pack>,
    problems: List<String>
) {
    @JvmField val problems: List<String> = Collections.unmodifiableList(problems)
    private var music: Music? = null
    private var newsPack: Pack? = null

    class Source(
        @JvmField val id: String,
        @JvmField val name: String,
        @JvmField val size: Long,
        @JvmField val modified: Long
    ) {
        fun key(): String = "$id|$size|$modified"
    }

    fun interface Opener {
        @Throws(Exception::class)
        fun open(source: Source): Pack
    }

    companion object {
        const val EXTENSION = ".radiopak"
        const val PODCAST_EXTENSION = ".podpak"
        const val SCORE_EXTENSION = ".scorepak"
        const val NEWS_EXTENSION = ".newspak"
        const val PLAYLIST_EXTENSION = ".playlistpak"
        const val CLUB_STATION = "Clubmixes"
        private val SCORE_ORDER = arrayOf("openworld", "mission", "compound", "activity", "places", "menu")

        /**
         * The names of the venue and club packs the exporter writes as playlist packs (shops, lobbies, the mud club).
         * They are playlists for the on-demand music, not stations of the dial — Python: awc_radio.add_venues.
         * A pack shows its kind in the manifest: a station pack has "stations", a playlist pack "playlists".
         */
        private val VENUE_PLAYLISTS = setOf("thrillbilly mud club")

        /** True for a pack that is a venue or club: its manifest lists the station and the playlist entry. */
        private fun isVenue(st: Library.Station): Boolean =
            st.name.lowercase(Locale.ROOT) in VENUE_PLAYLISTS ||
                (st.fromPlaylistPack && st.name.lowercase(Locale.ROOT) != CLUB_STATION.lowercase(Locale.ROOT))

        @JvmStatic
        fun empty(): Catalog = Catalog(
            emptyList(), emptyList(), emptyList(), emptyList(), LinkedHashMap(), ArrayList()
        )

        @JvmStatic
        fun isPack(fileName: String?): Boolean {
            if (fileName == null) return false
            val n = fileName.lowercase(Locale.ROOT)
            return n.endsWith(EXTENSION) || n.endsWith(PODCAST_EXTENSION) || n.endsWith(SCORE_EXTENSION) ||
                n.endsWith(NEWS_EXTENSION) || n.endsWith(PLAYLIST_EXTENSION)
        }

        @JvmStatic
        fun load(files: List<Source>, old: Catalog?, opener: Opener): Catalog {
            val sorted = files.sortedBy { it.name }
            val packs = LinkedHashMap<String, Pack>()
            val problems = ArrayList<String>()
            val byName = HashMap<String, Library.Station>()
            val podByName = HashMap<String, Library.Station>()
            val scoreByName = HashMap<String, Library.Station>()
            val listByName = HashMap<String, Library.Station>()
            var news: Pack? = null

            for (s in sorted) {
                if (!isPack(s.name)) continue
                var key: String? = s.key()
                var p: Pack? = old?.packs?.get(key)
                if (p == null) {
                    try {
                        p = opener.open(s)
                    } catch (e: Exception) {
                        problems.add("${s.name}: ${e.message}")
                        key = old?.keyOfFile(s.id)
                        if (key == null) continue
                        p = old?.packs?.get(key)
                    }
                }
                if (p == null || key == null) continue
                packs[key] = p
                val stations = p.stations()
                take(stations, p, byName)
                take(p.podcasts(), p, podByName)
                take(p.scores(), p, scoreByName)
                take(p.playlists(), p, listByName)
                if (p.news().isNotEmpty() && (news == null || p.created >= news.created)) news = p
            }

            // A venue or club pack is a playlist for the on-demand music, not a station of the dial.
            val venues = byName.values.filter { isVenue(it) }
            for (v in venues) {
                byName.remove(v.name)
                listByName[v.name] = v
            }

            for (st in byName.values) {
                st.setNews(news?.news() ?: emptyList(), news)
            }
            val out = Catalog(
                inOrder(byName, old?.stations),
                inOrder(podByName, old?.podcasts),
                inOrder(scoreByName, old?.scores),
                inOrder(listByName, old?.playlists),
                packs,
                problems
            )
            out.newsPack = news
            if (old != null && old.stations == out.stations && old.playlists == out.playlists) {
                out.music = old.music
            }
            return out
        }

        private fun take(from: List<Library.Station>, p: Pack, byName: MutableMap<String, Library.Station>) {
            for (st in from) {
                val other = byName[st.name]
                if (other == null || p.created >= (other.pack?.created ?: "")) {
                    byName[st.name] = st
                }
            }
        }

        private fun inOrder(
            byName: Map<String, Library.Station>,
            old: List<Library.Station>?
        ): List<Library.Station> {
            val list = ArrayList(byName.values)
            list.sortWith { a, b ->
                if (a.score != null && b.score != null && scoreRank(a.score) != scoreRank(b.score)) {
                    scoreRank(a.score) - scoreRank(b.score)
                } else {
                    val c = sortKey(a.name).compareTo(sortKey(b.name))
                    if (c != 0) c else a.name.compareTo(b.name)
                }
            }
            return if (old != null && old == list) old else Collections.unmodifiableList(list)
        }

        private fun scoreRank(group: String): Int {
            val idx = SCORE_ORDER.indexOf(group)
            return if (idx >= 0) idx else SCORE_ORDER.size
        }

        @JvmStatic
        fun sortKey(name: String): String {
            if (name == CLUB_STATION) return "\uFFFD"
            val n = name.lowercase(Locale.ROOT)
            return if (n.startsWith("the ")) n.substring(4) else n
        }

        @JvmStatic
        fun indexOf(stations: List<Library.Station>?, name: String?): Int {
            if (stations == null || name == null) return -1
            for (i in stations.indices) {
                if (stations[i].name == name) return i
            }
            return -1
        }
    }

    @Synchronized
    fun music(): Music {
        return music ?: Music(stations, playlists).also { music = it }
    }

    fun onDemand(name: String?): Library.Station? {
        if (name != null && name.startsWith(Music.PREFIX)) return music().queue(name)
        val pi = indexOf(podcasts, name)
        if (pi >= 0) return podcasts[pi]
        val si = indexOf(scores, name)
        return if (si < 0) null else scores[si]
    }

    fun sameAs(other: Catalog?): Boolean =
        other != null &&
            stations == other.stations &&
            podcasts == other.podcasts &&
            scores == other.scores &&
            playlists == other.playlists &&
            problems == other.problems &&
            newsPack === other.newsPack

    private fun keyOfFile(id: String): String? =
        packs.keys.firstOrNull { it.startsWith("$id|") }

    fun packCount(): Int = packs.size

    fun closeUnused(newer: Catalog?) {
        for ((k, v) in packs) {
            if (newer == null || newer.packs[k] !== v) v.close()
        }
    }
}
