package org.awctool.radio

import android.annotation.SuppressLint
import android.app.Activity
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.AbsListView
import android.widget.BaseAdapter
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * The score tab: groups, sub-groups (missions/areas), pieces, and full-score search.
 */
@SuppressLint("ViewConstructor")
internal class ScoreList(
    private val activity: Activity,
    private val scores: List<Library.Station>,
    private val open: Library.Station?,
    sub: String?,
    words: String?,
    private val actions: Actions
) : LinearLayout(activity) {

    companion object {
        private const val SUB_HITS = 8

        private fun seconds(pieces: List<Schedule.Track>, from: Int, to: Int): Double {
            var s = 0.0
            for (i in from until to) s += pieces[i].sec
            return s
        }
    }

    interface Actions {
        /** Show a group and one of its sub groups; null for the level above. */
        fun show(group: String?, sub: String?)
        fun searched(words: String)
        fun play(group: String, piece: Int)
    }

    private class Row(
        val from: Int,
        val to: Int,
        val view: View,
        val title: TextView,
        val mark: ImageView,
        val eq: Ui.EqView,
        val spinner: ProgressBar
    )

    private class Hit {
        var heading: String? = null
        var hint: String? = null
        var sub: ScoreSearch.Sub? = null
        var piece: ScoreSearch.Piece? = null
    }

    private val sub: String? = if (open == null) null else sub
    private var words: String = words ?: ""
    private val box: LinearLayout
    private val browse: ScrollView
    private var search: SearchField? = null
    private var results: ListView? = null
    private val adapter = Hits()
    private val hits = ArrayList<Hit>()
    private var index: ScoreSearch? = null
    private var onGroup = ""
    private var onTitle = ""
    private var onPiece = -1
    private var onPlaying = false
    private var onMixing = false
    private var rowsUpdated = false
    private val rows = ArrayList<Row>()
    private val states = ArrayList<TextView>()
    private val cardSpinners = ArrayList<View>()

    init {
        orientation = VERTICAL
        browse = ScrollView(activity).apply {
            isVerticalScrollBarEnabled = false
            isVerticalFadingEdgeEnabled = true
            setFadingEdgeLength(dp(18f))
            isFillViewport = true
        }
        box = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(14f), dp(2f), dp(14f), dp(20f))
        }
        browse.addView(box)
        if (scores.isNotEmpty()) {
            search = SearchField(activity, R.string.score_search_hint, this.words) { typed(it) }.also {
                it.addTo(this)
            }
        }
        addView(browse, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        when {
            scores.isEmpty() -> empty()
            open == null -> {
                for (g in scores) box.addView(card(g), row(8))
                val hint = Ui.text(activity, activity.getString(R.string.score_names), 13f, Ui.MUTED).apply {
                    setPadding(dp(6f), dp(6f), dp(6f), 0)
                }
                box.addView(hint, row(8))
            }
            this.sub == null -> groups(open)
            else -> pieces(open, this.sub)
        }
        search?.let { sf ->
            val lv = ListView(activity).apply {
                divider = null
                selector = ColorDrawable(Color.TRANSPARENT)
                isVerticalScrollBarEnabled = false
                isVerticalFadingEdgeEnabled = true
                setFadingEdgeLength(dp(18f))
                clipToPadding = false
                setPadding(0, 0, 0, dp(16f))
                setOnScrollListener(object : AbsListView.OnScrollListener {
                    override fun onScrollStateChanged(v: AbsListView, state: Int) {
                        if (state == AbsListView.OnScrollListener.SCROLL_STATE_TOUCH_SCROLL) sf.keyboardAway()
                    }
                    override fun onScroll(v: AbsListView, first: Int, visible: Int, total: Int) {}
                })
            }
            results = lv
            find()
            lv.adapter = adapter
            addView(lv, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        }
        update(null)
    }

    private fun typed(now: String) {
        words = now
        actions.searched(now)
        find()
        adapter.notifyDataSetChanged()
        results?.setSelection(0)
    }

    private fun dp(v: Float): Int = Ui.dp(activity, v)

    private fun row(topDp: Int): LayoutParams =
        LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(topDp.toFloat())
        }

    private fun empty() {
        box.gravity = Gravity.CENTER
        val note = ImageView(activity).apply {
            setImageResource(R.drawable.ic_score)
            setColorFilter(Ui.SUN)
        }
        box.addView(note, LayoutParams(dp(72f), dp(72f)))
        val head = Ui.display(activity, activity.getString(R.string.score_empty_title), 28f, Ui.TEXT).apply {
            includeFontPadding = true
            gravity = Gravity.CENTER
        }
        box.addView(head, row(20))
        val hint = Ui.text(activity, activity.getString(R.string.score_empty), 15f, Ui.MUTED).apply {
            gravity = Gravity.CENTER
            setLineSpacing(0f, 1.15f)
            setPadding(dp(16f), 0, dp(16f), 0)
        }
        box.addView(hint, row(8))
    }

    private fun summary(g: Library.Station, from: Int, to: Int): String {
        val minutes = max(1, (seconds(g.songs, from, to) / 60.0).roundToInt())
        return activity.resources.getQuantityString(R.plurals.score_summary, to - from, to - from, minutes)
    }

    private fun line(radiusDp: Float): LinearLayout = LinearLayout(activity).apply {
        gravity = Gravity.CENTER_VERTICAL
        background = Ui.ripple(Ui.rounded(activity, Ui.SURFACE, radiusDp), Ui.rounded(activity, Color.WHITE, radiusDp))
        isClickable = true
        isFocusable = true
    }

    private fun card(g: Library.Station): View {
        val card = line(22f).apply {
            setPadding(dp(10f), dp(10f), dp(12f), dp(10f))
        }
        val name = Ui.nameOf(activity, g)
        card.contentDescription = name
        val logoBox = FrameLayout(activity)
        logoBox.addView(
            Ui.logo(activity, Logos.get(g, 256), 16f),
            FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
        )
        val spinWrap = FrameLayout(activity).apply {
            background = Ui.rounded(activity, 0x88000000.toInt(), 16f)
            visibility = GONE
        }
        val sp = ProgressBar(activity).apply {
            isIndeterminate = true
            indeterminateTintList = ColorStateList.valueOf(Color.WHITE)
        }
        spinWrap.addView(sp, FrameLayout.LayoutParams(dp(36f), dp(36f), Gravity.CENTER))
        logoBox.addView(spinWrap, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        cardSpinners.add(spinWrap)
        card.addView(logoBox, LayoutParams(dp(84f), dp(84f)))

        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(14f), 0, 0, 0)
        }
        val title = Ui.strong(activity, name, 17f, Ui.TEXT).apply { maxLines = 2 }
        col.addView(title)
        val sum = Ui.text(activity, summary(g, 0, g.songs.size), 13f, Ui.MUTED).apply { setPadding(0, dp(3f), 0, 0) }
        col.addView(sum)
        val state = Ui.oneLine(Ui.strong(activity, "", 13f, Logos.color(g).light)).apply { setPadding(0, dp(3f), 0, 0) }
        col.addView(state)
        states.add(state)
        card.addView(col, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        card.setOnClickListener { actions.show(g.name, null) }
        return card
    }

    private fun back(label: String, to: () -> Unit) {
        val back = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(44f)
            background = Ui.ripple(null, ColorDrawable(Color.WHITE))
            isClickable = true
            isFocusable = true
            setOnClickListener { to() }
        }
        val arrow = ImageView(activity).apply {
            setImageResource(R.drawable.ic_back)
            setColorFilter(Ui.SUN)
        }
        back.addView(arrow, LayoutParams(dp(22f), dp(22f)))
        val t = Ui.strong(activity, label, 14f, Ui.SUN).apply { setPadding(dp(10f), 0, 0, 0) }
        back.addView(t)
        box.addView(back, row(0))
    }

    private fun head(g: Library.Station, title: String, below: String) {
        val head = LinearLayout(activity).apply { gravity = Gravity.CENTER_VERTICAL }
        head.addView(Ui.logo(activity, Logos.get(g, 256), 18f), LayoutParams(dp(88f), dp(88f)))
        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(16f), 0, 0, 0)
            val name = Ui.display(activity, title, 26f, Ui.TEXT).apply {
                includeFontPadding = true
                maxLines = 3
            }
            addView(name)
            addView(Ui.text(activity, below, 13f, Ui.MUTED))
        }
        head.addView(col, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        box.addView(head, row(4))
    }

    private fun groups(g: Library.Station) {
        back(activity.getString(R.string.tab_score)) { actions.show(null, null) }
        head(g, Ui.nameOf(activity, g), summary(g, 0, g.songs.size))
        val all = Ui.button(activity, activity.getString(R.string.score_play_all), true).apply {
            setOnClickListener { actions.play(g.name, 0) }
        }
        box.addView(all, row(14))
        val subs = LinkedHashMap<String, IntArray>()
        for (i in g.songs.indices) {
            val s = g.songs[i].artist
            val span = subs[s]
            if (span == null) subs[s] = intArrayOf(i, i + 1)
            else span[1] = i + 1
        }
        var first = true
        for ((key, span) in subs) {
            val v = entry(g, key, summary(g, span[0], span[1]), span[0], span[1], R.drawable.ic_score)
            v.setOnClickListener { actions.show(g.name, key) }
            box.addView(v, row(if (first) 14 else 6))
            first = false
        }
    }

    private fun pieces(g: Library.Station, name: String) {
        back(Ui.nameOf(activity, g)) { actions.show(g.name, null) }
        var from = -1
        var to = 0
        for (i in g.songs.indices) {
            if (g.songs[i].artist != name) continue
            if (from < 0) from = i
            to = i + 1
        }
        if (from < 0) return
        head(g, name, summary(g, from, to))
        for (i in from until to) {
            val v = entry(g, g.songs[i].title, Ui.fmt(g.songs[i].sec), i, i + 1, R.drawable.ic_play)
            v.setOnClickListener { actions.play(g.name, i) }
            box.addView(v, row(if (i == from) 14 else 6))
        }
    }

    private fun entry(g: Library.Station, title: String, below: String, from: Int, to: Int, icon: Int): View {
        val r = made(g, title, below, from, to, icon)
        rows.add(r)
        return r.view
    }

    private fun made(g: Library.Station, title: String, below: String, from: Int, to: Int, icon: Int): Row {
        val card = line(18f).apply {
            setPadding(dp(12f), dp(8f), dp(14f), dp(8f))
            minimumHeight = dp(60f)
        }
        val markBox = FrameLayout(activity).apply { background = Ui.circle(Ui.RAISED) }
        val markImg = ImageView(activity).apply {
            setImageResource(icon)
            setColorFilter(Ui.TEXT)
        }
        val eq = Ui.EqView(activity, Logos.color(g).light)
        val spinner = ProgressBar(activity).apply {
            isIndeterminate = true
            indeterminateTintList = ColorStateList.valueOf(Logos.color(g).light)
            visibility = GONE
        }
        markBox.addView(markImg, FrameLayout.LayoutParams(dp(20f), dp(20f), Gravity.CENTER))
        markBox.addView(eq, FrameLayout.LayoutParams(dp(16f), dp(14f), Gravity.CENTER))
        markBox.addView(spinner, FrameLayout.LayoutParams(dp(22f), dp(22f), Gravity.CENTER))
        card.addView(markBox, LayoutParams(dp(38f), dp(38f)))

        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            setPadding(dp(14f), 0, 0, 0)
        }
        val titleView = Ui.strong(activity, title, 15f, Ui.TEXT).apply { maxLines = 2 }
        col.addView(titleView)
        val info = Ui.oneLine(Ui.text(activity, below, 13f, Ui.MUTED)).apply { setPadding(0, dp(1f), 0, 0) }
        col.addView(info)
        card.addView(col, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        return Row(from, to, card, titleView, markImg, eq, spinner)
    }

    private fun mark(r: Row, g: Library.Station, current: Boolean, playing: Boolean, mixing: Boolean) {
        r.title.setTextColor(if (current) Logos.color(g).light else Ui.TEXT)
        val spin = current && mixing
        r.spinner.visibility = if (spin) VISIBLE else GONE
        r.eq.visibility = if (!spin && playing) VISIBLE else GONE
        r.eq.setDancing(!spin && playing)
        r.mark.visibility = if (!spin && !playing) VISIBLE else GONE
    }

    // ------------------------------------------------------------------------------------------ what a search finds
    private fun hit(): Hit = Hit().also { hits.add(it) }

    private fun find() {
        hits.clear()
        val searching = words.trim().isNotEmpty()
        browse.visibility = if (searching) GONE else VISIBLE
        results?.visibility = if (searching) VISIBLE else GONE
        if (!searching) return
        val idx = index ?: ScoreSearch(scores).also { index = it }
        val found = idx.find(words)
        if (found.subs.isEmpty() && found.pieces.isEmpty()) {
            hit().hint = activity.getString(R.string.search_nothing, words.trim())
            return
        }
        if (found.subs.isNotEmpty()) {
            hit().heading = activity.getString(R.string.score_found_subs)
            for (s in found.subs.subList(0, min(SUB_HITS, found.subs.size))) hit().sub = s
        }
        if (found.pieces.isNotEmpty()) {
            hit().heading = activity.getString(R.string.score_found_pieces)
            for (p in found.pieces) hit().piece = p
        }
    }

    private fun hitView(h: Hit): View {
        h.heading?.let { text ->
            return Ui.strong(activity, text, 14f, Ui.SUN).apply {
                setPadding(dp(20f), dp(12f), dp(20f), dp(4f))
            }
        }
        h.hint?.let { text ->
            return Ui.text(activity, text, 15f, Ui.MUTED).apply {
                gravity = Gravity.CENTER
                setPadding(dp(32f), dp(40f), dp(32f), dp(16f))
            }
        }
        val g = h.sub?.group ?: h.piece!!.group
        val r: Row = if (h.sub != null) {
            val s = h.sub!!
            made(g, s.name, "${Ui.nameOf(activity, g)} • ${summary(g, s.from, s.to)}", s.from, s.to, R.drawable.ic_score).also { row ->
                row.view.setOnClickListener {
                    search?.keyboardAway()
                    actions.show(g.name, s.name)
                }
            }
        } else {
            val p = h.piece!!
            val t = p.track()
            made(g, t.title, "${Ui.fmt(t.sec)} • ${t.artist} • ${Ui.nameOf(activity, g)}", p.index, p.index + 1, R.drawable.ic_play).also { row ->
                row.view.setOnClickListener {
                    search?.keyboardAway()
                    actions.play(g.name, p.index)
                }
            }
        }
        val current = g.name == onGroup && onPiece in r.from until r.to
        mark(r, g, current, current && onPlaying, current && onMixing)
        return FrameLayout(activity).apply {
            setPadding(dp(14f), dp(3f), dp(14f), dp(3f))
            addView(r.view)
        }
    }

    private inner class Hits : BaseAdapter() {
        override fun getCount(): Int = hits.size
        override fun getItem(i: Int): Any = hits[i]
        override fun getItemId(i: Int): Long = i.toLong()
        override fun isEnabled(i: Int): Boolean = false
        override fun areAllItemsEnabled(): Boolean = false
        override fun getItemViewType(i: Int): Int = IGNORE_ITEM_VIEW_TYPE

        override fun getView(i: Int, old: View?, parent: ViewGroup): View =
            hitView(hits[i]).apply {
                layoutParams = AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            }
    }

    /** Marks what is playing; `radio` may be null. */
    fun update(radio: RadioService?) {
        val on = radio != null && radio.state != RadioService.STOPPED && radio.isScore()
        val group = if (on) radio.stationName else ""
        val piece = if (on) radio.episodeIndex() else -1
        val mixing = on && radio.mixTotal() > 0
        val sounding = on && radio.state == RadioService.PLAYING
        val title = if (on) radio.title else ""
        val changed = group != onGroup || piece != onPiece || sounding != onPlaying || mixing != onMixing || title != onTitle
        if (changed) {
            onGroup = group
            onPiece = piece
            onPlaying = sounding
            onMixing = mixing
            onTitle = title
            if (hits.isNotEmpty()) adapter.notifyDataSetChanged()
        } else if (rowsUpdated) {
            return
        }
        rowsUpdated = true
        if (open == null) {
            var i = 0
            while (i < states.size && i < scores.size) {
                val thisOne = on && radio.stationName == scores[i].name
                val text = if (thisOne) {
                    if (mixing) activity.getString(R.string.mixing_stems, radio.mixDone(), radio.mixTotal())
                    else activity.getString(R.string.score_playing, radio.title)
                } else ""
                if (text != states[i].text.toString()) states[i].text = text
                states[i].visibility = if (thisOne) VISIBLE else GONE
                if (i < cardSpinners.size) cardSpinners[i].visibility = if (thisOne && mixing) VISIBLE else GONE
                i++
            }
            return
        }
        for (r in rows) {
            val at = if (on && radio.stationName == open.name) radio.episodeIndex() else -1
            val current = at in r.from until r.to
            val playing = current && radio!!.state == RadioService.PLAYING
            mark(r, open, current, playing, current && mixing)
        }
    }
}
