package org.awctool.radio

import java.text.Normalizer
import java.util.Collections
import java.util.Locale
import java.util.Random
import java.util.regex.Pattern

/**
 * On-demand music catalog built from all station and playlist packs: playlists, deduplicated songs,
 * artists (including featured credits), full-text search, and reproducible shuffled queues.
 */
internal class Music(stations: List<Library.Station>, extra: List<Library.Station>) {

    companion object {
        const val PREFIX = "music:"
        const val ALL = "${PREFIX}all"
        const val LIST = "${PREFIX}pl:"
        const val ARTIST = "${PREFIX}artist:"
        const val SEARCH = "${PREFIX}search:"
        const val SHUFFLED = "\u0001s"
        const val LONGEST_SONG = 1200.0

        private val MARKS = Pattern.compile("\\p{M}+")
        private val OTHERS = Pattern.compile("[^\\p{L}\\p{Nd}]+")
        private val FEATURING = Pattern.compile("(?i)\\s+(?:ft\\.?|feat\\.?|featuring)\\s+")

        private val BY_TITLE = Comparator<Song> { a, b ->
            val c = a.sortTitle.compareTo(b.sortTitle)
            if (c != 0) c else a.sortArtist.compareTo(b.sortArtist)
        }
        private val BY_ARTIST = Comparator<Song> { a, b ->
            val c = a.sortArtist.compareTo(b.sortArtist)
            if (c != 0) c else a.sortTitle.compareTo(b.sortTitle)
        }

        @JvmStatic
        fun isSong(t: Schedule.Track): Boolean =
            t.partStart == null && t.sec <= LONGEST_SONG &&
                t.title.isNotEmpty() && t.artist.isNotEmpty() && t.title != "Unknown track"

        private fun songsOf(st: Library.Station): MutableList<Song> {
            val out = ArrayList<Song>()
            val seen = HashSet<String>()
            for (t in st.songs) {
                if (!isSong(t)) continue
                val s = Song(t, st)
                if (seen.add(s.name())) out.add(s)
            }
            return out
        }

        @JvmStatic
        fun credits(artist: String): List<String> =
            FEATURING.split(artist).map { it.trim() }.filter { it.isNotEmpty() }

        @JvmStatic
        fun plain(s: String): String {
            var t = Normalizer.normalize(s.replace('$', 's'), Normalizer.Form.NFD)
            t = MARKS.matcher(t).replaceAll("").replace("'", "").replace("\u2019", "").lowercase(Locale.ROOT)
            val words = OTHERS.matcher(t).replaceAll(" ").trim()
            return words.ifEmpty { t.trim() }
        }

        private fun sortKey(plainName: String): String =
            if (plainName.startsWith("the ")) plainName.substring(4) else plainName

        private fun matches(words: String, wanted: Array<String>): Boolean =
            wanted.all { words.contains(it) }

        @JvmStatic
        fun listOf(queue: String): String {
            val at = queue.indexOf(SHUFFLED)
            return if (at < 0) queue else queue.substring(0, at)
        }

        @JvmStatic
        fun isShuffled(queue: String): Boolean = queue.indexOf(SHUFFLED) >= 0

        @JvmStatic
        fun shuffled(queue: String, seed: Long, first: String?): String =
            "${listOf(queue)}$SHUFFLED$seed${if (first == null) "" else ":$first"}"
    }

    class Song(
        @JvmField val track: Schedule.Track,
        @JvmField val from: Library.Station
    ) {
        internal val words: String
        private val nameKey: String
        @JvmField val sortTitle: String
        @JvmField val sortArtist: String

        init {
            val pt = plain(track.title)
            val pa = plain(track.artist)
            words = " $pt $pa "
            nameKey = "$pt|$pa"
            sortTitle = sortKey(pt)
            sortArtist = sortKey(pa)
        }

        fun name(): String = nameKey
    }

    class Playlist(
        @JvmField val name: String,
        @JvmField val cover: Library.Station,
        @JvmField val ordered: Boolean,
        songs: List<Song>
    ) {
        @JvmField val songs: List<Song> = Collections.unmodifiableList(songs)
    }

    class Artist(
        @JvmField val name: String,
        songs: List<Song>
    ) {
        @JvmField val songs: List<Song> = Collections.unmodifiableList(songs)
        @JvmField val words: String
        @JvmField val sortKey: String

        init {
            val pn = plain(name)
            words = " $pn "
            sortKey = sortKey(pn)
        }
    }

    @JvmField val playlists: List<Playlist>
    @JvmField val songs: List<Song>
    @JvmField val artists: List<Artist>

    private val byName = HashMap<String, Playlist>()
    private val byArtist = HashMap<String, Artist>()
    private val queues = HashMap<String, Library.Station>()

    init {
        val lists = ArrayList<Playlist>()
        val once = LinkedHashMap<String, Song>()
        for (st in stations) {
            if (st.talk || st.rules?.talkRadio == true) continue
            val own = songsOf(st)
            if (own.isEmpty()) continue
            own.sortWith(BY_ARTIST)
            lists.add(Playlist(st.name, st, false, own))
            for (s in own) once.putIfAbsent(s.name(), s)
        }
        val first = ArrayList<Playlist>()
        for (st in extra) {
            val own = songsOf(st)
            if (own.isEmpty()) continue
            first.add(Playlist(st.name, st, true, own))
            for (s in own) once.putIfAbsent(s.name(), s)
        }
        lists.addAll(0, first)
        playlists = Collections.unmodifiableList(lists)
        for (p in playlists) byName.putIfAbsent(p.name, p)

        val all = ArrayList(once.values)
        all.sortWith(BY_TITLE)
        songs = Collections.unmodifiableList(all)

        val spelled = LinkedHashMap<String, String>()
        val byWord = HashMap<String, MutableList<Song>>()
        for (s in all) {
            for (credit in credits(s.track.artist)) {
                val key = plain(credit)
                if (key.isNotEmpty()) spelled.putIfAbsent(key, credit)
            }
            val seenWords = HashSet<String>()
            for (w in s.words.trim().split(" ")) {
                if (w.isNotEmpty() && seenWords.add(w)) {
                    byWord.getOrPut(w) { ArrayList() }.add(s)
                }
            }
        }
        val names = ArrayList<Artist>()
        for ((key, display) in spelled) {
            val needle = " $key "
            var cand: List<Song>? = null
            for (w in key.split(" ")) {
                if (w.isEmpty()) continue
                val b = byWord[w]
                if (b == null) {
                    cand = emptyList()
                    break
                }
                if (cand == null || b.size < cand.size) cand = b
            }
            if (cand.isNullOrEmpty()) continue
            val own = cand.filter { it.words.contains(needle) }
            if (own.isEmpty()) continue
            val a = Artist(display, own)
            names.add(a)
            byArtist[a.name] = a
        }
        names.sortBy { it.sortKey }
        artists = Collections.unmodifiableList(names)
    }

    fun search(query: String): List<Song> {
        val q = plain(query)
        val start = ArrayList<Song>()
        val other = ArrayList<Song>()
        if (q.isEmpty()) return start
        val words = q.split(" ").toTypedArray()
        for (s in songs) {
            if (!matches(s.words, words)) continue
            if (s.words.startsWith(" $q")) start.add(s) else other.add(s)
        }
        start.addAll(other)
        return start
    }

    fun searchArtists(query: String): List<Artist> {
        val q = plain(query)
        if (q.isEmpty()) return emptyList()
        val words = q.split(" ").toTypedArray()
        return artists.filter { matches(it.words, words) }
    }

    fun playlist(name: String): Playlist? = byName[name]
    fun artist(name: String): Artist? = byArtist[name]

    fun songsIn(list: String): List<Song>? = when {
        list == ALL -> songs
        list.startsWith(LIST) -> playlist(list.substring(LIST.length))?.songs
        list.startsWith(ARTIST) -> artist(list.substring(ARTIST.length))?.songs
        list.startsWith(SEARCH) -> search(list.substring(SEARCH.length))
        else -> null
    }

    @Synchronized
    fun queue(name: String): Library.Station? {
        queues[name]?.let { return it }
        val list = songsIn(listOf(name))
        if (list.isNullOrEmpty()) return null
        val order = ArrayList(list)
        if (isShuffled(name)) {
            val rest = name.substring(name.indexOf(SHUFFLED) + SHUFFLED.length)
            val colon = rest.indexOf(':')
            val seed = (if (colon < 0) rest else rest.substring(0, colon)).toLongOrNull() ?: 0L
            order.shuffle(Random(seed))
            if (colon >= 0) {
                val key = rest.substring(colon + 1)
                val idx = order.indexOfFirst { it.track.key == key }
                if (idx >= 0) order.add(0, order.removeAt(idx))
            }
        }
        val made = Library.Station.ofQueue(name, order)
        queues[name] = made
        return made
    }
}
