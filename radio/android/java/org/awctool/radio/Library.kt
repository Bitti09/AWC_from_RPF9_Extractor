package org.awctool.radio

import org.json.JSONArray
import org.json.JSONObject

/** Stations, podcasts, playlists, news, and interactive score groups parsed from AWCPACK1 packs. */
internal object Library {
    const val SCORE_NAME = "score:"

    class Station private constructor(
        @JvmField val name: String,
        @JvmField val logo: String,
        @JvmField val talk: Boolean,
        @JvmField val podcast: Boolean,
        @JvmField val score: String?
    ) {
        @JvmField var pack: Pack? = null

        /** The manifest of the pack lists the station under "playlists" (a venue or club), not under "stations". */
        @JvmField var fromPlaylistPack: Boolean = false

        @JvmField var music: Boolean = false
        @JvmField var entries: List<Music.Song>? = null
        private var packs: MutableMap<String, Pack>? = null
        internal var mixes: MutableMap<String, ScoreMix>? = null
        internal var internalNames: MutableMap<String, String>? = null
        internal var bpms: MutableMap<String, Double>? = null

        @JvmField val songs: MutableList<Schedule.Track> = ArrayList()
        @JvmField val jingles: MutableList<Schedule.Track> = ArrayList()
        @JvmField val ads: MutableList<Schedule.Track> = ArrayList()
        @JvmField val toads: MutableList<Schedule.Track> = ArrayList()
        @JvmField val tonews: MutableList<Schedule.Track> = ArrayList()
        @JvmField val says: MutableList<Schedule.Track> = ArrayList()
        @JvmField val beds: MutableList<Schedule.Track> = ArrayList()
        @JvmField var rules: Schedule.Rules? = null
        @JvmField var playsNews: Boolean = false

        private var news: List<Schedule.Track> = emptyList()
        private var newsPack: Pack? = null
        private val programmes = HashMap<String, Schedule>()
        private var found = -1

        constructor(name: String, logo: String, talk: Boolean) : this(name, logo, talk, false, null)
        constructor(name: String, logo: String, talk: Boolean, podcast: Boolean) : this(name, logo, talk, podcast, null)

        companion object {
            @JvmStatic
            fun ofQueue(name: String, order: List<Music.Song>): Station {
                val q = Station(name, "", false, true)
                q.music = true
                q.entries = order
                val map = HashMap<String, Pack>()
                for (s in order) {
                    q.songs.add(s.track)
                    s.from.pack?.let { map[s.track.key] = it }
                }
                q.packs = map
                q.pack = order[0].from.pack
                return q
            }

            @JvmStatic
            fun ofScore(group: String): Station = Station(SCORE_NAME + group, "", false, true, group)
        }

        @Synchronized
        fun setNews(bulletins: List<Schedule.Track>, from: Pack?) {
            if (!playsNews || from === newsPack) return
            news = bulletins
            newsPack = from
            programmes.clear()
            found = -1
        }

        @Synchronized
        fun available(): Int {
            if (found >= 0) return found
            val r = rules
            if (r == null) {
                found = if (jingles.isEmpty()) 0 else Schedule.JINGLES
                return found
            }
            var all = if (news.isEmpty()) 0 else Schedule.NEWS_ON
            val trackMap = tracks()
            for ((poolName, keys) in r.pools) {
                for (key in keys) {
                    val t = trackMap[key] ?: continue
                    val kind = Schedule.kindOf(r, poolName, t)
                    all = all or (Schedule.switchesOf(poolName, kind, r.talkRadio) and Schedule.EVERYTHING)
                }
            }
            found = all
            return all
        }

        @Synchronized
        fun hasMore(): Boolean = available() != 0

        private fun tracks(): Map<String, Schedule.Track> {
            val map = HashMap<String, Schedule.Track>()
            for (list in listOf(songs, jingles, says, ads)) {
                for (t in list) map[t.key] = t
            }
            return map
        }

        @Synchronized
        fun packOf(t: Schedule.Track): Pack? {
            packs?.get(t.key)?.let { return it }
            val pk = pack
            return if (newsPack != null && pk?.entry("t/${t.key}") == null) newsPack else pk
        }

        fun mixOf(t: Schedule.Track?): ScoreMix? = if (t == null) null else mixes?.get(t.key)

        fun coverOf(i: Int): Station {
            val e = entries
            return if (e != null && i in e.indices) e[i].from else this
        }

        fun mixedAsInGame(): Boolean = rules?.mix != null

        @Synchronized
        fun programme(everything: Boolean, fade: Double): Schedule =
            programme(if (everything) Schedule.EVERYTHING else Schedule.STANDARD, fade)

        @Synchronized
        fun programme(content: Int, fade: Double): Schedule {
            val with = content and available()
            val actualFade = if (mixedAsInGame()) Schedule.FADE else fade
            val key = "$with $actualFade"
            return programmes.getOrPut(key) {
                Schedule(name, songs, jingles, actualFade, talk && rules == null).apply {
                    setContent(with)
                    rules?.let { setRules(it, tracks(), news, with) }
                    setBeds(beds)
                    setLinesIntoAds(toads)
                    setLinesIntoNews(tonews)
                }
            }
        }
    }

    @JvmStatic
    @Throws(Exception::class)
    fun parsePodcasts(arr: JSONArray, out: MutableList<Station>) {
        for (i in 0 until arr.length()) {
            val o = arr.getJSONObject(i)
            val p = Station(o.getString("name"), o.optString("logo", ""), false, true)
            val episodes = o.getJSONArray("episodes")
            for (j in 0 until episodes.length()) {
                val e = episodes.getJSONObject(j)
                p.songs.add(Schedule.Track(e.getString("k"), e.optString("t", ""), p.name, e.getDouble("s")))
            }
            if (p.songs.isNotEmpty()) out.add(p)
        }
    }

    @JvmStatic
    @Throws(Exception::class)
    fun parsePlaylists(arr: JSONArray, out: MutableList<Station>) {
        for (i in 0 until arr.length()) {
            val o = arr.getJSONObject(i)
            val list = Station(o.getString("name"), o.optString("logo", ""), false, true)
            tracks(o.getJSONArray("songs"), list.songs)
            if (list.songs.isNotEmpty()) out.add(list)
        }
    }

    @JvmStatic
    @Throws(Exception::class)
    fun parseScores(arr: JSONArray, out: MutableList<Station>) {
        for (i in 0 until arr.length()) {
            val o = arr.getJSONObject(i)
            val group = Station.ofScore(o.getString("group"))
            val pieces = o.getJSONArray("pieces")
            for (j in 0 until pieces.length()) {
                val p = pieces.getJSONObject(j)
                val key = p.getString("k")
                val sec = p.getDouble("s")
                val partArr = p.optJSONArray("p")
                val track = if (partArr != null && partArr.length() > 0) {
                    val ps = DoubleArray(partArr.length())
                    val pt = Array(partArr.length()) { "" }
                    val pa = Array(partArr.length()) { "" }
                    for (k in 0 until partArr.length()) {
                        val e = partArr.getJSONArray(k)
                        ps[k] = e.getDouble(0)
                        pt[k] = e.optString(1, "")
                    }
                    Schedule.Track(key, p.optString("t", ""), p.optString("g", ""), sec, ps, pt, pa)
                } else {
                    Schedule.Track(key, p.optString("t", ""), p.optString("g", ""), sec)
                }
                group.songs.add(track)
                val internalName = p.optString("n", "")
                if (internalName.isNotEmpty()) {
                    if (group.internalNames == null) group.internalNames = HashMap()
                    group.internalNames!![key] = internalName
                }
                val bpm = p.optDouble("bpm", 0.0)
                if (bpm > 0.0) {
                    if (group.bpms == null) group.bpms = HashMap()
                    group.bpms!![key] = bpm
                }
                val mixArr = p.optJSONArray("mix")
                if (mixArr != null && mixArr.length() > 0) {
                    if (group.mixes == null) group.mixes = HashMap()
                    group.mixes!![key] = ScoreMix.parse(sec, mixArr)
                }
            }
            if (group.songs.isNotEmpty()) out.add(group)
        }
    }

    @Throws(Exception::class)
    private fun window(w: JSONArray?, lines: Map<String, Schedule.Track>): Schedule.Window? {
        if (w == null) return null
        val keys = w.getJSONArray(2)
        val found = ArrayList<Schedule.Track>()
        for (k in 0 until keys.length()) {
            lines[keys.getString(k)]?.let { found.add(it) }
        }
        return if (found.isEmpty()) null else Schedule.Window(w.getDouble(0), w.getDouble(1), found)
    }

    @JvmStatic
    @Throws(Exception::class)
    fun parseNews(arr: JSONArray, out: MutableList<Schedule.Track>) {
        for (i in 0 until arr.length()) {
            tracks(arr.getJSONObject(i).getJSONArray("items"), out)
        }
    }

    @Throws(Exception::class)
    private fun tracks(arr: JSONArray?, out: MutableList<Schedule.Track>) {
        if (arr == null) return
        for (i in 0 until arr.length()) {
            val s = arr.getJSONObject(i)
            val t = Schedule.Track(s.getString("k"), s.optString("t", ""), s.optString("a", ""), s.getDouble("s"))
            t.bed = s.optInt("b", 0) != 0
            out.add(t)
        }
    }

    @Throws(Exception::class)
    private fun texts(arr: JSONArray?): List<String> {
        if (arr == null) return emptyList()
        return List(arr.length()) { arr.getString(it) }
    }

    @Throws(Exception::class)
    private fun factor(o: Any): Schedule.Factor {
        if (o is Number) return Schedule.Factor(o.toDouble())
        val f = o as JSONArray
        val curve = f.getJSONArray(2)
        val points = curve.get(0) is JSONArray
        val xs = if (points) DoubleArray(curve.length()) else null
        val ys = DoubleArray(curve.length())
        for (i in 0 until curve.length()) {
            if (points) {
                xs!![i] = curve.getJSONArray(i).getDouble(0)
                ys[i] = curve.getJSONArray(i).getDouble(1)
            } else {
                ys[i] = curve.getDouble(i)
            }
        }
        return Schedule.Factor(f.getString(0)[0], f.getString(1), xs, ys)
    }

    @JvmStatic
    @Throws(Exception::class)
    fun rules(o: JSONObject): Schedule.Rules {
        val r = Schedule.Rules()
        val table = o.getJSONObject("table")
        val tableIt = table.keys()
        while (tableIt.hasNext()) {
            val after = tableIt.next()
            val rows = table.getJSONArray(after)
            val out = ArrayList<Schedule.Row>(rows.length())
            for (i in 0 until rows.length()) {
                val row = rows.getJSONArray(i)
                val factors = row.getJSONArray(1)
                val f = Array(factors.length()) { k -> factor(factors.get(k)) }
                out.add(Schedule.Row(row.getString(0), f))
            }
            r.table[after] = out
        }
        val pools = o.getJSONObject("pools")
        val poolIt = pools.keys()
        while (poolIt.hasNext()) {
            val category = poolIt.next()
            r.pools[category] = texts(pools.getJSONArray(category))
        }
        o.optJSONObject("history")?.let { history ->
            val histIt = history.keys()
            while (histIt.hasNext()) {
                val category = histIt.next()
                r.history[category] = history.getInt(category)
            }
        }
        r.sequence.addAll(texts(o.optJSONArray("sequence")))
        r.ads.addAll(texts(o.optJSONArray("ads")))
        r.talkRadio = o.optBoolean("talkradio", false)
        o.optJSONObject("mix")?.let { mix ->
            val mixMap = HashMap<String, MutableMap<String, Array<LongArray>>>()
            val mixIt = mix.keys()
            while (mixIt.hasNext()) {
                val before = mixIt.next()
                val by = mix.getJSONObject(before)
                val own = HashMap<String, Array<LongArray>>()
                val nextIt = by.keys()
                while (nextIt.hasNext()) {
                    val after = nextIt.next()
                    val rows = by.getJSONArray(after)
                    val out = Array(rows.length()) { i ->
                        LongArray(7) { k -> rows.getJSONArray(i).getLong(k) }
                    }
                    own[after] = out
                }
                mixMap[before] = own
            }
            r.mix = mixMap
        }
        return r
    }

    @Throws(Exception::class)
    private fun songs(songs: JSONArray?, lines: Map<String, Schedule.Track>, out: MutableList<Schedule.Track>) {
        if (songs == null) return
        for (j in 0 until songs.length()) {
            val s = songs.getJSONObject(j)
            val m = s.optJSONArray("m")
            val song = if (m != null && m.length() > 0) {
                val ps = DoubleArray(m.length())
                val pt = Array(m.length()) { "" }
                val pa = Array(m.length()) { "" }
                for (k in 0 until m.length()) {
                    val e = m.getJSONArray(k)
                    ps[k] = e.getDouble(0)
                    pt[k] = e.optString(1, "")
                    pa[k] = e.optString(2, "")
                }
                Schedule.Track(s.getString("k"), s.optString("t", ""), s.optString("a", ""), s.getDouble("s"), ps, pt, pa)
            } else {
                Schedule.Track(s.getString("k"), s.optString("t", ""), s.optString("a", ""), s.getDouble("s"))
            }
            song.cue = s.optDouble("c", 0.0)
            s.optJSONObject("dj")?.let { dj ->
                song.intro = window(dj.optJSONArray("i"), lines)
                song.outro = window(dj.optJSONArray("o"), lines)
            }
            out.add(song)
        }
    }

    @Throws(Exception::class)
    private fun lineKeys(keys: JSONArray?, lines: Map<String, Schedule.Track>, out: MutableList<Schedule.Track>) {
        if (keys == null) return
        for (j in 0 until keys.length()) {
            lines[keys.getString(j)]?.let { out.add(it) }
        }
    }

    @JvmStatic
    @Throws(Exception::class)
    fun parse(arr: JSONArray, out: MutableList<Station>) {
        for (i in 0 until arr.length()) {
            val o = arr.getJSONObject(i)
            val st = Station(o.getString("name"), o.optString("logo", ""), o.optString("kind", "") == "talk")
            val lines = HashMap<String, Schedule.Track>()
            o.optJSONArray("voices")?.let { voices ->
                for (j in 0 until voices.length()) {
                    val v = voices.getJSONObject(j)
                    val k = v.getString("k")
                    lines[k] = Schedule.Track(k, "", "", v.getDouble("s"))
                }
            }
            lineKeys(o.optJSONArray("toads"), lines, st.toads)
            lineKeys(o.optJSONArray("tonews"), lines, st.tonews)
            songs(o.getJSONArray("songs"), lines, st.songs)
            tracks(o.optJSONArray("jingles"), st.jingles)
            tracks(o.optJSONArray("ads"), st.ads)
            tracks(o.optJSONArray("talk"), st.says)
            tracks(o.optJSONArray("beds"), st.beds)
            st.playsNews = o.optBoolean("news", false)
            o.optJSONObject("rules")?.let { st.rules = rules(it) }
            out.add(st)
        }
    }
}
