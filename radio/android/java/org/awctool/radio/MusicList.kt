package org.awctool.radio

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.AbsListView
import android.widget.BaseAdapter
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * The On-Demand tab: songs from all packs like a music app (playlists, artists, all songs, and search).
 */
@SuppressLint("ViewConstructor")
internal class MusicList(
    private val activity: Activity,
    private val music: Music,
    private val view: String?,
    words: String?,
    private val actions: Actions
) : LinearLayout(activity) {

    companion object {
        const val ARTISTS = "artists"
        const val SONGS = "all"
        private const val ARTIST_HITS = 5
    }

    interface Actions {
        /** Another view was chosen: null (the start), ARTISTS, or a list as Music names it. */
        fun show(view: String?)
        fun searched(words: String)
        fun play(queue: String, index: Int)
    }

    private enum class Kind { HEADING, TILES, LINK, SONG, ARTIST, TOP, HINT }

    private class Row(val kind: Kind) {
        var text: String = ""
        var below: String = ""
        var view: String? = null
        var queue: String? = null
        var index: Int = 0
        var icon: Int = 0
        var song: Music.Song? = null
        var cover: Library.Station? = null
        var tiles: List<Music.Playlist> = emptyList()
    }

    private val search: SearchField
    private val list: ListView
    private val adapter = Rows()
    private val rows = ArrayList<Row>()
    private val columns: Int = max(3, min(8, activity.resources.configuration.screenWidthDp / 118))
    private var words: String = words ?: ""
    private var onKey = ""
    private var onList = ""
    private var onPlaying = false

    init {
        orientation = VERTICAL
        search = SearchField(activity, R.string.search_hint, this.words) { typed(it) }
        search.addTo(this)

        list = ListView(activity).apply {
            divider = null
            selector = ColorDrawable(Color.TRANSPARENT)
            isVerticalScrollBarEnabled = false
            isVerticalFadingEdgeEnabled = true
            setFadingEdgeLength(dp(18f))
            clipToPadding = false
            setPadding(0, 0, 0, dp(16f))
            setOnScrollListener(object : AbsListView.OnScrollListener {
                override fun onScrollStateChanged(v: AbsListView, state: Int) {
                    if (state == AbsListView.OnScrollListener.SCROLL_STATE_TOUCH_SCROLL) search.keyboardAway()
                }
                override fun onScroll(v: AbsListView, first: Int, visible: Int, total: Int) {}
            })
        }
        fill()
        list.adapter = adapter
        addView(list, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
    }

    private fun typed(now: String) {
        words = now
        actions.searched(words)
        fill()
        adapter.notifyDataSetChanged()
        list.setSelection(0)
    }

    private fun dp(v: Float): Int = Ui.dp(activity, v)

    // ------------------------------------------------------------------------------------------ what is listed
    private fun add(kind: Kind): Row = Row(kind).also { rows.add(it) }

    private fun heading(text: String) {
        add(Kind.HEADING).text = text
    }

    private fun hint(text: String) {
        add(Kind.HINT).text = text
    }

    private fun songs(songs: List<Music.Song>, queue: String) {
        for (i in songs.indices) {
            add(Kind.SONG).apply {
                song = songs[i]
                this.queue = queue
                index = i
            }
        }
    }

    private fun artist(a: Music.Artist) {
        add(Kind.ARTIST).apply {
            text = a.name
            below = count(a.songs.size)
            view = Music.ARTIST + a.name
            cover = a.songs[0].from
        }
    }

    private fun count(n: Int): String = activity.resources.getQuantityString(R.plurals.songs_n, n, n)

    private fun summary(songs: List<Music.Song>): String {
        val sec = songs.sumOf { it.track.sec }
        return activity.getString(R.string.songs_summary, count(songs.size), max(1, (sec / 60.0).roundToInt()))
    }

    private fun fill() {
        rows.clear()
        when {
            music.songs.isEmpty() -> hint(activity.getString(R.string.music_empty))
            words.trim().isNotEmpty() -> found()
            view == null -> start()
            view == ARTISTS -> {
                add(Kind.TOP).apply {
                    text = activity.getString(R.string.artists)
                    below = activity.resources.getQuantityString(R.plurals.artists_n, music.artists.size, music.artists.size)
                }
                for (a in music.artists) artist(a)
            }
            else -> {
                val listName = if (view == SONGS) Music.ALL else view
                val songList = music.songsIn(listName)
                if (songList.isNullOrEmpty()) {
                    start()
                    return
                }
                add(Kind.TOP).apply {
                    text = Ui.queueName(activity, listName)
                    below = summary(songList)
                    queue = listName
                    val p = if (listName.startsWith(Music.LIST)) music.playlist(listName.substring(Music.LIST.length)) else null
                    cover = p?.cover ?: if (listName.startsWith(Music.ARTIST)) songList[0].from else null
                }
                songs(songList, listName)
            }
        }
    }

    private fun start() {
        add(Kind.LINK).apply {
            text = activity.getString(R.string.all_songs)
            below = count(music.songs.size)
            view = SONGS
            icon = R.drawable.ic_music
        }
        add(Kind.LINK).apply {
            text = activity.getString(R.string.artists)
            below = activity.resources.getQuantityString(R.plurals.artists_n, music.artists.size, music.artists.size)
            view = ARTISTS
            icon = R.drawable.ic_podcast
        }
        heading(activity.getString(R.string.playlists))
        var i = 0
        while (i < music.playlists.size) {
            add(Kind.TILES).tiles = music.playlists.subList(i, min(music.playlists.size, i + columns))
            i += columns
        }
    }

    private fun found() {
        val artists = music.searchArtists(words)
        val foundSongs = music.search(words)
        if (artists.isEmpty() && foundSongs.isEmpty()) {
            hint(activity.getString(R.string.search_nothing, words.trim()))
            return
        }
        if (artists.isNotEmpty()) {
            heading(activity.getString(R.string.artists))
            for (a in artists.subList(0, min(ARTIST_HITS, artists.size))) artist(a)
        }
        if (foundSongs.isNotEmpty()) {
            heading(activity.getString(R.string.songs))
            songs(foundSongs, Music.SEARCH + words)
        }
    }

    // ------------------------------------------------------------------------------------------ the rows
    private inner class Rows : BaseAdapter() {
        override fun getCount(): Int = rows.size
        override fun getItem(i: Int): Any = rows[i]
        override fun getItemId(i: Int): Long = i.toLong()
        override fun getViewTypeCount(): Int = Kind.entries.size
        override fun getItemViewType(i: Int): Int = rows[i].kind.ordinal
        override fun isEnabled(i: Int): Boolean = false
        override fun areAllItemsEnabled(): Boolean = false

        override fun getView(i: Int, old: View?, parent: ViewGroup): View {
            val r = rows[i]
            val v: View = when (r.kind) {
                Kind.HEADING -> headingView(r)
                Kind.TILES -> tilesView(r)
                Kind.TOP -> topView(r)
                Kind.HINT -> Ui.text(activity, r.text, 15f, Ui.MUTED).apply {
                    gravity = Gravity.CENTER
                    setLineSpacing(0f, 1.15f)
                    setPadding(dp(32f), dp(40f), dp(32f), dp(16f))
                }
                Kind.SONG -> songView(r)
                else -> linkView(r)
            }
            v.layoutParams = AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            return v
        }
    }

    private fun headingView(r: Row): View = Ui.strong(activity, r.text, 14f, Ui.SUN).apply {
        setPadding(dp(20f), dp(16f), dp(20f), dp(6f))
    }

    private fun line(frame: FrameLayout): LinearLayout {
        val card = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            background = Ui.ripple(Ui.rounded(activity, Ui.SURFACE, 18f), Ui.rounded(activity, Color.WHITE, 18f))
            isClickable = true
            isFocusable = true
            setPadding(dp(10f), dp(8f), dp(14f), dp(8f))
            minimumHeight = dp(62f)
        }
        frame.setPadding(dp(14f), dp(3f), dp(14f), dp(3f))
        frame.addView(card)
        return card
    }

    private fun words(card: LinearLayout, title: String, below: String, titleColor: Int): LinearLayout {
        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(12f), 0, 0, 0)
            addView(Ui.oneLine(Ui.strong(activity, title, 15f, titleColor)))
            val info = Ui.oneLine(Ui.text(activity, below, 13f, Ui.MUTED)).apply { setPadding(0, dp(1f), 0, 0) }
            addView(info)
        }
        card.addView(col, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        return col
    }

    private fun songView(r: Row): View {
        val frame = FrameLayout(activity)
        val card = line(frame)
        val s = r.song!!
        val on = s.track.key == onKey && r.queue == onList
        val art = FrameLayout(activity)
        art.addView(
            Ui.logo(activity, Logos.get(s.from, 128), 10f),
            FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
        )
        if (on) {
            val shade = View(activity).apply { background = Ui.rounded(activity, 0xB015122A.toInt(), 10f) }
            art.addView(shade)
            val eq = Ui.EqView(activity, Logos.color(s.from).light).apply { setDancing(onPlaying) }
            art.addView(eq, FrameLayout.LayoutParams(dp(18f), dp(16f), Gravity.CENTER))
        }
        card.addView(art, LayoutParams(dp(46f), dp(46f)))
        words(card, s.track.title, s.track.artist, if (on) Logos.color(s.from).light else Ui.TEXT)
        val time = Ui.text(activity, Ui.fmt(s.track.sec), 12f, Ui.MUTED).apply { setPadding(dp(10f), 0, 0, 0) }
        card.addView(time)
        card.contentDescription = "${s.track.title}, ${s.track.artist}"
        card.setOnClickListener {
            search.keyboardAway()
            actions.play(r.queue!!, r.index)
        }
        return frame
    }

    private fun linkView(r: Row): View {
        val frame = FrameLayout(activity)
        val card = line(frame)
        if (r.kind == Kind.ARTIST) {
            val initialText = if (r.text.isEmpty()) "" else r.text.substring(0, r.text.offsetByCodePoints(0, 1))
            val initial = Ui.strong(activity, initialText, 18f, Ui.TEXT).apply {
                gravity = Gravity.CENTER
                background = Ui.circle(Ui.RAISED)
            }
            card.addView(initial, LayoutParams(dp(44f), dp(44f)))
        } else {
            val icon = ImageView(activity).apply {
                setImageResource(r.icon)
                setColorFilter(Ui.SUN)
                background = Ui.circle(Ui.RAISED)
                setPadding(dp(11f), dp(11f), dp(11f), dp(11f))
            }
            card.addView(icon, LayoutParams(dp(44f), dp(44f)))
        }
        words(card, r.text, r.below, Ui.TEXT)
        card.contentDescription = r.text
        card.setOnClickListener {
            search.keyboardAway()
            if (words.isNotEmpty()) actions.searched("")
            actions.show(r.view)
        }
        return frame
    }

    private fun tilesView(r: Row): View {
        val line = LinearLayout(activity).apply { setPadding(dp(12f), 0, dp(12f), dp(6f)) }
        for (i in 0 until columns) {
            val tile = LinearLayout(activity).apply { orientation = VERTICAL }
            val lp = LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply {
                leftMargin = dp(if (i == 0) 0f else 8f)
            }
            line.addView(tile, lp)
            if (i >= r.tiles.size) continue
            val p = r.tiles[i]
            tile.apply {
                setPadding(0, 0, 0, dp(2f))
                contentDescription = p.name
                background = Ui.ripple(null, Ui.rounded(activity, Color.WHITE, 20f))
                isClickable = true
                isFocusable = true
                setOnClickListener { actions.show(Music.LIST + p.name) }
            }
            val box = FrameLayout(activity).apply { setPadding(dp(4f), dp(4f), dp(4f), dp(4f)) }
            box.addView(
                Ui.logo(activity, Logos.get(p.cover, 256), 16f),
                FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            )
            tile.addView(box)
            val name = Ui.strong(activity, p.name, 12f, Ui.TEXT).apply {
                gravity = Gravity.CENTER_HORIZONTAL
                maxLines = 2
                ellipsize = TextUtils.TruncateAt.END
                setPadding(dp(4f), dp(3f), dp(4f), 0)
            }
            tile.addView(name)
            val n = Ui.oneLine(Ui.text(activity, count(p.songs.size), 11f, Ui.MUTED)).apply {
                gravity = Gravity.CENTER_HORIZONTAL
            }
            tile.addView(n)
        }
        return line
    }

    /** The head of a list: the way back, its picture and name, and for songs the buttons to play them. */
    private fun topView(r: Row): View {
        val box = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(14f), 0, dp(14f), dp(10f))
        }
        val artist = r.queue != null && r.queue!!.startsWith(Music.ARTIST)
        val back = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(44f)
            background = Ui.ripple(null, ColorDrawable(Color.WHITE))
            isClickable = true
            isFocusable = true
            setOnClickListener { actions.show(if (artist) ARTISTS else null) }
        }
        val arrow = ImageView(activity).apply {
            setImageResource(R.drawable.ic_back)
            setColorFilter(Ui.SUN)
        }
        back.addView(arrow, LayoutParams(dp(22f), dp(22f)))
        val to = Ui.strong(activity, activity.getString(if (artist) R.string.artists else R.string.tab_music), 14f, Ui.SUN).apply {
            setPadding(dp(10f), 0, 0, 0)
        }
        back.addView(to)
        box.addView(back)

        val head = LinearLayout(activity).apply { gravity = Gravity.CENTER_VERTICAL }
        r.cover?.let { c ->
            head.addView(Ui.logo(activity, Logos.get(c, 256), 18f), LayoutParams(dp(96f), dp(96f)))
        }
        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(if (r.cover != null) dp(16f) else dp(4f), 0, 0, 0)
            val name = Ui.display(activity, r.text, 26f, Ui.TEXT).apply {
                includeFontPadding = true
                maxLines = 3
            }
            addView(name)
            addView(Ui.text(activity, r.below, 13f, Ui.MUTED))
        }
        head.addView(col, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        box.addView(head)

        r.queue?.let { q ->
            val buttons = LinearLayout(activity).apply { setPadding(0, dp(12f), 0, 0) }
            val play = Ui.button(activity, activity.getString(R.string.score_play_all), true).apply {
                setOnClickListener { actions.play(q, 0) }
            }
            buttons.addView(play, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            val mix = Ui.button(activity, activity.getString(R.string.shuffle), false).apply {
                setOnClickListener { actions.play(Music.shuffled(q, System.currentTimeMillis() % 1_000_000_000L, null), 0) }
            }
            val ml = LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { leftMargin = dp(10f) }
            buttons.addView(mix, ml)
            box.addView(buttons)
        }
        return box
    }

    /** Marks the song that is on; `radio` may be null. */
    fun update(radio: RadioService?) {
        val on = radio != null && radio.state != RadioService.STOPPED && radio.isMusic()
        val key = if (on) radio.currentKey() else ""
        val from = if (on) Music.listOf(radio.stationName) else ""
        val playing = on && radio.state == RadioService.PLAYING
        if (key == onKey && from == onList && playing == onPlaying) return
        onKey = key
        onList = from
        onPlaying = playing
        adapter.notifyDataSetChanged()
    }
}
