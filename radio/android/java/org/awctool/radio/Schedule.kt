package org.awctool.radio

import java.nio.charset.StandardCharsets
import java.util.Calendar
import java.util.TimeZone
import java.util.zip.CRC32
import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sin

/**
 * Deterministic UTC radio programme matching awc_radio.py (same song order, timestamps, crossfades,
 * DJ voiceovers, talk-over ducking, and music beds between PC and Android).
 */
class Schedule @JvmOverloads constructor(
    private val name: String,
    songs: List<Track>,
    jingles: List<Track>,
    fade: Double = FADE,
    private val talk: Boolean = false
) {
    companion object {
        const val DAY = 86400.0
        const val FADE = 3.0
        const val FADE_MAX = 12
        const val ADS = 1
        const val NEWS_ON = 2
        const val DJ_TALK = 4
        const val TALK_ON = 8
        const val JINGLES = 16
        const val EVERYTHING = ADS or NEWS_ON or DJ_TALK or TALK_ON or JINGLES
        const val STANDARD = DJ_TALK or JINGLES
        private const val MUSIC = 32
        private const val SHOW = 64
        private const val DJ_INTRO = 50
        private const val DJ_OUTRO = 35
        private const val DJ_BEFORE_ADS = 70
        private const val SPOKEN_FROM = 25.0

        @JvmField val SONG = "song"
        @JvmField val JINGLE = "jingle"
        @JvmField val AD = "ad"
        @JvmField val NEWS = "news"
        @JvmField val TALK = "talk"

        private val SONG_CATEGORIES = listOf("music", "music_night", "music_night2", "music_dj2")
        private val TALK_CATEGORIES = listOf("talk", "talk_night", "showintro", "showintro_night", "showoutro_night", "segment")

        @JvmStatic
        internal fun switchesOf(category: String, kind: String, talkRadio: Boolean): Int {
            if (kind == SONG) return MUSIC
            if (kind == AD) return ADS
            if (kind == NEWS) return NEWS_ON
            if (talkRadio) return if (kind == JINGLE) JINGLES else SHOW
            if (category.startsWith("dj_banter")) {
                return when (category) {
                    "dj_banter_from_ads" -> DJ_TALK or ADS
                    "dj_banter_from_news" -> DJ_TALK or NEWS_ON
                    else -> DJ_TALK
                }
            }
            if (category.startsWith("show") || category in TALK_CATEGORIES) return TALK_ON
            return if (kind == TALK) TALK_ON else JINGLES
        }

        @JvmStatic
        internal fun kindOf(rules: Rules, category: String, t: Track): String = when {
            category in SONG_CATEGORIES -> SONG
            category == "advert" || t.key in rules.ads -> AD
            category in TALK_CATEGORIES || t.sec > SPOKEN_FROM -> TALK
            else -> JINGLE
        }

        @JvmStatic
        internal fun isSpeech(category: String, kind: String): Boolean =
            kind == TALK || kind == AD || kind == NEWS || category.startsWith("dj_banter") || category.startsWith("show")

        private fun sorted(list: List<Track>): List<Track> = list.sortedBy { it.key }

        @JvmStatic
        internal fun hourOf(now: Double): Double {
            val c = Calendar.getInstance()
            c.timeInMillis = floor(now).toLong() * 1000L
            return c.get(Calendar.HOUR_OF_DAY) + if (c.get(Calendar.MINUTE) >= 30) 0.5 else 0.0
        }

        private fun h(vararg parts: Any): Long {
            val sb = StringBuilder()
            for (i in parts.indices) {
                if (i > 0) sb.append('|')
                sb.append(parts[i])
            }
            val crc = CRC32()
            crc.update(sb.toString().toByteArray(StandardCharsets.UTF_8))
            return crc.value
        }

        private fun swapRepeat(deck: MutableList<Track>, last: Track?) {
            if (deck.size > 1 && deck[deck.size - 1] === last) {
                val tmp = deck[deck.size - 1]
                deck[deck.size - 1] = deck[0]
                deck[0] = tmp
            }
        }
    }

    internal class Factor private constructor(
        @JvmField val what: Char,
        @JvmField val number: Double,
        @JvmField val category: String,
        @JvmField val xs: DoubleArray?,
        @JvmField val ys: DoubleArray?
    ) {
        constructor(number: Double) : this(0.toChar(), number, "", null, null)
        constructor(what: Char, category: String, xs: DoubleArray?, ys: DoubleArray) : this(what, 0.0, category, xs, ys)

        fun at(x: Double): Double {
            val y = ys ?: return 0.0
            val xx = xs ?: return y[max(x.toInt() - 1, 0).coerceAtMost(y.size - 1)]
            if (x < xx[0]) return y[0]
            var i = 0
            while (i + 1 < xx.size && xx[i + 1] <= x) i++
            if (i + 1 == xx.size) return y[i]
            return y[i] + (y[i + 1] - y[i]) * (x - xx[i]) / (xx[i + 1] - xx[i])
        }
    }

    internal class Row(
        @JvmField val next: String,
        @JvmField val factors: Array<Factor>
    )

    internal class Rules {
        @JvmField val table: MutableMap<String, MutableList<Row>> = HashMap()
        @JvmField val pools: MutableMap<String, List<String>> = HashMap()
        @JvmField val history: MutableMap<String, Int> = HashMap()
        @JvmField val sequence: MutableSet<String> = HashSet()
        @JvmField val ads: MutableSet<String> = HashSet()
        @JvmField var talkRadio: Boolean = false
        @JvmField var mix: MutableMap<String, MutableMap<String, Array<LongArray>>>? = null
    }

    class Fade(
        @JvmField val at: Double,
        @JvmField val len: Double,
        @JvmField val shape: Int
    ) {
        fun gain(x: Double): Double = if (shape == 1) sin(Math.PI / 2.0 * x) else x
    }

    private class Entry(val kind: String, val track: Track, val what: Int)

    class Window(
        @JvmField val from: Double,
        @JvmField val to: Double,
        @JvmField val lines: List<Track>
    )

    class Voice(
        @JvmField val at: Double,
        @JvmField val line: Track
    )

    class Track @JvmOverloads constructor(
        @JvmField val key: String,
        @JvmField val title: String,
        @JvmField val artist: String,
        @JvmField val sec: Double,
        @JvmField val partStart: DoubleArray? = null,
        @JvmField val partTitle: Array<String>? = null,
        @JvmField val partArtist: Array<String>? = null
    ) {
        @JvmField var intro: Window? = null
        @JvmField var outro: Window? = null
        @JvmField var cue: Double = 0.0
        @JvmField var bed: Boolean = false

        fun partAt(pos: Double): Int {
            val ps = partStart ?: return -1
            var lo = 0
            var hi = ps.size - 1
            var found = -1
            while (lo <= hi) {
                val mid = (lo + hi) ushr 1
                if (ps[mid] <= pos) {
                    found = mid
                    lo = mid + 1
                } else {
                    hi = mid - 1
                }
            }
            return found
        }
    }

    class Item(
        @JvmField val start: Double,
        @JvmField val end: Double,
        @JvmField val kind: String,
        @JvmField val track: Track,
        @JvmField val fadeIn: Fade?,
        @JvmField val fadeOut: Fade?
    ) {
        @JvmField val jingle: Boolean = kind == JINGLE
        @JvmField val ad: Boolean = kind == AD
    }

    private class Day(n: Int) {
        val starts = DoubleArray(n)
        val kinds = Array(n) { "" }
        val tracks = arrayOfNulls<Track>(n)
        val fadeIn = arrayOfNulls<Fade>(n)
        val fadeOut = arrayOfNulls<Fade>(n)
        val play = DoubleArray(n)
    }

    private inner class Filling {
        val starts = ArrayList<Double>()
        val kinds = ArrayList<String>()
        val tracks = ArrayList<Track>()
        val fin = ArrayList<Fade?>()
        val fout = ArrayList<Fade?>()
        val plays = ArrayList<Double>()

        fun add(kind: String, tr: Track, d: Int, beforeCategory: String, category: String): Boolean {
            val sec = max(1.0, tr.sec)
            var start = 0.0
            var fadeIn: Fade? = null
            if (starts.isNotEmpty()) {
                val last = starts.size - 1
                val before = plays[last]
                val began = starts[last]
                start = began + before
                var play = before
                var fadeOut: Fade? = null
                if (rules?.mix != null) {
                    val v = mixing(d, starts.size, beforeCategory, category)
                    if (v != null) {
                        val move = v[1]
                        val outMs = v[2]
                        val startMs = v[4]
                        val inMs = v[5]
                        val end = began + max(0.5 * before, before + move / 1000.0)
                        val cue = tr.cue
                        val lead = max(startMs / 1000.0, -0.5 * sec)
                        start = max(end + lead - cue, began + max(1.0, 0.5 * before))
                        play = end - began
                        if (outMs > 0) {
                            val length = min(outMs / 1000.0, play)
                            fadeOut = Fade(play - length, length, v[3].toInt())
                        }
                        if (inMs > 0) fadeIn = Fade(cue, min(inMs / 1000.0, 0.5 * sec), v[6].toInt())
                        val saidBefore = isSpeech(beforeCategory, kinds[last])
                        val said = isSpeech(category, kind)
                        if (kinds[last] != SONG && (kind == SONG || saidBefore)) fadeOut = null
                        if (kind != SONG && (kinds[last] == SONG || said)) fadeIn = null
                    }
                } else if (kind == SONG && kinds[last] == SONG && !talk) {
                    val overlap = min(fade, min(0.25 * before, 0.25 * sec))
                    if (overlap > 0) {
                        start = began + before - overlap
                        fadeOut = Fade(before - overlap, overlap, 1)
                        fadeIn = Fade(0.0, overlap, 1)
                    }
                }
                if (start >= DAY) return false
                fout[last] = fadeOut
                plays[last] = play
            }
            starts.add(start)
            kinds.add(kind)
            tracks.add(tr)
            fin.add(fadeIn)
            fout.add(null)
            plays.add(sec)
            return true
        }

        fun done(): Day {
            val out = Day(starts.size)
            for (i in starts.indices) {
                out.starts[i] = starts[i]
                out.kinds[i] = kinds[i]
                out.tracks[i] = tracks[i]
                out.fadeIn[i] = fin[i]
                out.fadeOut[i] = fout[i]
                out.play[i] = plays[i]
            }
            return out
        }
    }

    private val fade: Double = min(FADE_MAX.toDouble(), max(0.0, fade))
    private val songs: List<Track> = sorted(songs)
    private val jingles: List<Track> = sorted(jingles)
    private val days = HashMap<Int, Day>()
    private var toads: List<Track> = emptyList()
    private var tonews: List<Track> = emptyList()
    private var rules: Rules? = null
    private var content = STANDARD
    private val pools = HashMap<String, List<Entry>>()
    private val hosted = HashSet<String>()
    private var zone = ""
    private var beds: List<Track> = emptyList()

    internal fun setBeds(music: List<Track>) {
        beds = sorted(music)
    }

    internal fun setLinesIntoAds(lines: List<Track>) {
        toads = lines
    }

    internal fun setLinesIntoNews(lines: List<Track>) {
        tonews = lines
    }

    internal fun setContent(on: Int) {
        content = on and EVERYTHING
    }

    internal fun setRules(rules: Rules, tracks: Map<String, Track>, bulletins: List<Track>, on: Int) {
        this.rules = rules
        setContent(on)
        pools.clear()
        for ((category, keys) in rules.pools) {
            val own = ArrayList<Entry>()
            for (key in keys) {
                val t = tracks[key] ?: continue
                val kind = kindOf(rules, category, t)
                own.add(Entry(kind, t, switchesOf(category, kind, rules.talkRadio)))
            }
            if (own.isNotEmpty()) pools[category] = own
        }
        if (bulletins.isNotEmpty()) {
            pools["news"] = sorted(bulletins).map { Entry(NEWS, it, NEWS_ON) }
        }
        hosted.clear()
        if (rules.pools.containsKey("showintro_night")) {
            for (cat in arrayOf("music_night", "music_night2")) {
                rules.pools[cat]?.let { hosted.addAll(it) }
            }
        }
    }

    fun talkOver(item: Item, dj: Boolean): List<DoubleArray> {
        val out = ArrayList<DoubleArray>()
        if (item.kind != SONG || talk || rules?.talkRadio == true) return out
        val around = ArrayList<Item>()
        var at = item.start
        for (i in 0 until 2) {
            val before = itemsFrom(at - 0.001, 1)[0]
            if (before.start >= at) break
            around.add(before)
            at = before.start
        }
        val after = itemsFrom(item.start + 0.001, 4)
        around.addAll(after.subList(1, after.size))
        for (other in around) {
            val spans = ArrayList<DoubleArray>()
            if (other.kind != SONG) {
                spans.add(doubleArrayOf(other.start, other.end))
            } else if (dj) {
                for (v in voices(other)) spans.add(doubleArrayOf(other.start + v.at, other.start + v.at + v.line.sec))
            }
            for (span in spans) {
                val a = max(span[0], item.start)
                val b = min(span[1], item.end)
                if (b - a > 0.05) out.add(doubleArrayOf(a - item.start, b - item.start))
            }
        }
        out.sortWith { x, y -> if (x[0] != y[0]) x[0].compareTo(y[0]) else x[1].compareTo(y[1]) }
        return out
    }

    fun bedOf(item: Item): Track? {
        if (beds.isEmpty() || !item.track.bed || (item.kind != TALK && item.kind != JINGLE)) return null
        return beds[(h(name, "bed", item.start.toLong(), item.track.key) % beds.size).toInt()]
    }

    private fun mixing(d: Int, step: Int, before: String, after: String): LongArray? {
        val by = rules?.mix?.get(before) ?: return null
        val found = by[after] ?: by[""] ?: return null
        if (found.isEmpty()) return null
        var total = 0L
        for (v in found) total += v[0]
        var at = h(name, d, "mix", step) % total
        for (v in found) {
            at -= v[0]
            if (at < 0) return v
        }
        return found[found.size - 1]
    }

    fun voices(item: Item): List<Voice> {
        val out = ArrayList<Voice>()
        val tr = item.track
        if (item.kind != SONG || (tr.intro == null && tr.outro == null)) return out
        val hash = h(name, "dj", item.start.toLong(), tr.key)
        val length = item.end - item.start
        tr.intro?.let { window ->
            if (hash % 100 < DJ_INTRO) {
                val line = window.lines[((hash shr 8) % window.lines.size).toInt()]
                val inEnd = item.fadeIn?.let { it.at + it.len } ?: 0.0
                if (window.from >= inEnd && window.from + line.sec <= length) out.add(Voice(window.from, line))
            }
        }
        tr.outro?.let { window ->
            var lines = window.lines
            var chance = DJ_OUTRO
            if (tr.key !in hosted) {
                val following = itemsFrom(item.start + 0.001, 2)[1].kind
                val lead = when (following) {
                    AD -> toads
                    NEWS -> tonews
                    else -> emptyList()
                }
                val fit = lead.filter { it.sec <= window.to - window.from + 0.6 }
                if (fit.isNotEmpty()) {
                    lines = fit
                    chance = DJ_BEFORE_ADS
                }
            }
            if ((hash shr 16) % 100 < chance) {
                val line = lines[((hash shr 20) % lines.size).toInt()]
                val free = out.isEmpty() || window.from >= out[0].at + out[0].line.sec + 1.0
                if (free && window.from + line.sec <= length) out.add(Voice(window.from, line))
            }
        }
        return out
    }

    private fun shuffled(list: List<Track>, d: Int, pass: Int): MutableList<Track> {
        val hashes = HashMap<Track, Long>(list.size * 2)
        for (t in list) hashes[t] = h(name, d, pass, t.key)
        val out = ArrayList(list)
        out.sortWith { a, b -> hashes[b]!!.compareTo(hashes[a]!!) }
        return out
    }

    private fun day(d: Int): Day {
        val here = TimeZone.getDefault().id
        if (here != zone) {
            days.clear()
            zone = here
        }
        days[d]?.let { return it }
        val out = if (rules == null) plainDay(d) else ruledDay(d)
        if (days.size > 4) days.clear()
        days[d] = out
        return out
    }

    private fun plainDay(d: Int): Day {
        val day = Filling()
        var deck = ArrayList<Track>()
        var npass = 0
        var jn = 0
        var count = 0
        var lastSong: Track? = null
        var lastJingle: Track? = null
        var target = 2 + (h(name, d, "target", 0) % 3).toInt()
        while (true) {
            val tr: Track
            val kind: String
            if (jingles.isNotEmpty() && (content and JINGLES) != 0 && count >= target) {
                jn++
                count = 0
                target = 2 + (h(name, d, "target", jn) % 3).toInt()
                val pool = jingles.filter { it !== lastJingle }.ifEmpty { jingles }
                tr = pool[(h(name, d, "jingle", jn) % pool.size).toInt()]
                lastJingle = tr
                kind = JINGLE
            } else {
                if (deck.isEmpty()) {
                    npass++
                    deck = ArrayList(shuffled(songs, d, npass))
                    swapRepeat(deck, lastSong)
                }
                tr = deck.removeAt(deck.size - 1)
                lastSong = tr
                count++
                kind = SONG
            }
            if (!day.add(kind, tr, d, "", "")) return day.done()
        }
    }

    private fun weigh(
        rows: List<Row>?,
        current: String,
        run: Int,
        heard: Map<String, Double>,
        now: Double,
        hour: Double,
        allowed: Set<String>?
    ): List<Pair<String, Double>> {
        val found = ArrayList<Pair<String, Double>>()
        if (rows == null) return found
        for (row in rows) {
            if (!pools.containsKey(row.next) || (allowed != null && row.next !in allowed)) continue
            var weight = 1.0
            for (f in row.factors) {
                val value = when (f.what) {
                    0.toChar() -> f.number
                    'h' -> f.at(hour)
                    's' -> {
                        val last = heard[f.category]
                        f.at(now - (last ?: -1e9))
                    }
                    else -> f.at((if (f.category == current) run else 0).toDouble())
                }
                weight *= value
                if (weight <= 0.0) break
            }
            if (weight > 0.0) found.add(row.next to weight)
        }
        return found
    }

    private fun nextCategory(
        d: Int,
        step: Int,
        current: String,
        run: Int,
        heard: Map<String, Double>,
        now: Double,
        allowed: Set<String>?
    ): String {
        val r = rules!!
        val hour = hourOf(d * DAY + now)
        var found = weigh(if (current.isEmpty()) null else r.table[current], current, run, heard, now, hour, allowed)
        if (found.isEmpty()) found = weigh(r.table[""], current, run, heard, now, hour, allowed)
        if (found.isEmpty()) {
            for (cat in arrayOf("music", "music_night", "music_dj2")) {
                if (pools.containsKey(cat) && (allowed == null || cat in allowed)) return cat
            }
            val ordered = (allowed ?: pools.keys).sorted()
            return ordered[(h(name, d, "any", step) % ordered.size).toInt()]
        }
        var total = 0.0
        for (f in found) total += f.second
        var at = h(name, d, "next", step) / 4294967296.0 * total
        for (f in found) {
            at -= f.second
            if (at < 0.0) return f.first
        }
        return found[found.size - 1].first
    }

    private fun ruledDay(d: Int): Day {
        val r = rules!!
        val day = Filling()
        val heard = HashMap<String, Double>()
        for (rows in r.table.values) {
            for (row in rows) {
                for (f in row.factors) {
                    if (f.what == 's') heard[f.category] = -(h(name, d, "heard", f.category) % 3600).toDouble()
                }
            }
        }
        val recent = HashMap<String, ArrayList<String>>()
        val place = HashMap<String, Long>()
        var current = ""
        var previous = ""
        var aired = ""
        var run = 0
        var step = 0
        var stepped = 0
        var now = 0.0
        val on = content or MUSIC or SHOW
        while (pools.isNotEmpty()) {
            var allowed: MutableSet<String>? = null
            if (stepped >= 20) {
                allowed = HashSet()
                for ((cat, entries) in pools) {
                    if (entries.any { (it.what and on) == it.what }) allowed.add(cat)
                }
                if (allowed.isEmpty()) break
            }
            val category = nextCategory(d, step, current, run, heard, now, allowed)
            var pool = pools[category]!!
            if (allowed != null) {
                pool = pool.filter { (it.what and on) == it.what }
            }
            val chosen: Entry
            if (category in r.sequence) {
                val at = place[category] ?: (h(name, d, "order", category) % pool.size)
                chosen = pool[(at % pool.size).toInt()]
                place[category] = at + 1
            } else {
                val given = r.history[category]
                val keep = min(given ?: (pool.size * 2 / 3), pool.size - 1)
                val last = recent.getOrPut(category) { ArrayList() }
                val just = HashSet(last)
                var free = ArrayList<Entry>()
                val other = ArrayList<Entry>()
                for (e in pool) {
                    if (e.track.key in just) continue
                    free.add(e)
                    if (e.track.key != previous) other.add(e)
                }
                if (other.isNotEmpty()) free = other
                chosen = free[(h(name, d, "item", category, step) % free.size).toInt()]
                last.add(chosen.track.key)
                while (last.size > max(0, keep)) last.removeAt(0)
            }
            step++
            if ((chosen.what and on) != chosen.what) {
                stepped++
            } else {
                stepped = 0
                if (!day.add(chosen.kind, chosen.track, d, aired, category)) break
                now = day.starts[day.starts.size - 1] + max(1.0, chosen.track.sec)
                previous = chosen.track.key
                aired = category
                if (now >= DAY) break
            }
            run = if (category == current) run + 1 else 1
            current = category
            heard[category] = now
        }
        return day.done()
    }

    fun itemsFrom(now: Double, n: Int): List<Item> {
        var d = floor(now / DAY).toInt()
        var day = day(d)
        val local = now - d * DAY
        var lo = 0
        var hi = day.starts.size
        while (lo < hi) {
            val mid = (lo + hi) ushr 1
            if (local < day.starts[mid]) hi = mid else lo = mid + 1
        }
        var i = max(0, lo - 1)
        val out = ArrayList<Item>(n)
        while (out.size < n) {
            if (i >= day.starts.size) {
                d++
                i = 0
                day = day(d)
            }
            val tr = day.tracks[i]!!
            val end = min(day.starts[i] + day.play[i], DAY)
            out.add(Item(d * DAY + day.starts[i], d * DAY + end, day.kinds[i], tr, day.fadeIn[i], day.fadeOut[i]))
            i++
        }
        return out
    }
}
