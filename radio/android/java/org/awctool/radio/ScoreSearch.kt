package org.awctool.radio

import java.util.Collections

/** Search index across score subgroups (missions/places) and individual score pieces. */
internal class ScoreSearch(scores: List<Library.Station>) {

    class Sub(
        @JvmField val group: Library.Station,
        @JvmField val name: String,
        @JvmField val from: Int,
        @JvmField val to: Int
    ) {
        internal val words: String = " ${Music.plain(name)} "
    }

    class Piece(
        @JvmField val group: Library.Station,
        @JvmField val index: Int
    ) {
        internal val title: String
        internal val words: String

        init {
            val t = group.songs[index]
            title = " ${Music.plain(t.title)} "
            words = "$title${Music.plain(t.artist)} "
        }

        fun track(): Schedule.Track = group.songs[index]
    }

    class Found(subs: List<Sub>, pieces: List<Piece>) {
        @JvmField val subs: List<Sub> = Collections.unmodifiableList(subs)
        @JvmField val pieces: List<Piece> = Collections.unmodifiableList(pieces)
    }

    private val subs = ArrayList<Sub>()
    private val pieces = ArrayList<Piece>()

    init {
        for (g in scores) {
            var from = 0
            for (i in g.songs.indices) {
                pieces.add(Piece(g, i))
                if (i + 1 == g.songs.size || g.songs[i + 1].artist != g.songs[i].artist) {
                    subs.add(Sub(g, g.songs[i].artist, from, i + 1))
                    from = i + 1
                }
            }
        }
    }

    private fun matches(words: String, wanted: Array<String>): Boolean =
        wanted.all { words.contains(it) }

    fun find(query: String): Found {
        val q = Music.plain(query)
        val subStart = ArrayList<Sub>()
        val subOther = ArrayList<Sub>()
        val start = ArrayList<Piece>()
        val other = ArrayList<Piece>()
        if (q.isNotEmpty()) {
            val words = q.split(" ").toTypedArray()
            for (s in subs) {
                if (matches(s.words, words)) {
                    if (s.words.startsWith(" $q")) subStart.add(s) else subOther.add(s)
                }
            }
            for (p in pieces) {
                if (matches(p.words, words)) {
                    if (p.title.startsWith(" $q")) start.add(p) else other.add(p)
                }
            }
        }
        subStart.addAll(subOther)
        start.addAll(other)
        return Found(subStart, start)
    }
}
