package org.awctool.radio

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.text.SpannableString
import android.text.style.ImageSpan
import android.view.GestureDetector
import android.view.Gravity
import android.view.MotionEvent
import android.view.VelocityTracker
import android.view.View
import android.view.ViewConfiguration
import android.view.ViewGroup
import android.view.animation.DecelerateInterpolator
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/**
 * "Now playing" over the whole screen: the station's logo large, the sky behind it in the station's colour.
 * A swipe over the logo turns the dial to the next or previous station.
 */
@SuppressLint("ClickableViewAccessibility", "ViewConstructor")
internal class PlayerScreen(
    private val activity: Activity,
    wide: Boolean,
    actions: Actions
) : LinearLayout(activity) {

    interface Actions {
        fun close()
        fun toggle()
        fun skip(delta: Int)
        fun sleep()
        fun alarm()
        fun content()
    }

    companion object {
        private const val SOFT = 0xCCFFFFFF.toInt() // second-rank text on the coloured background

        private fun set(t: TextView, s: String) {
            if (s != t.text.toString()) t.text = s
        }

        /** The icon sticks to the first word (no-break spaces), also when the words need two lines. */
        private fun withIcon(icon: Drawable, label: String): CharSequence =
            SpannableString("\u00a0\u00a0$label").apply {
                setSpan(CenteredIcon(icon), 0, 1, 0)
            }
    }

    private val logo: Ui.SquareImage
    private val station: TextView
    private val title: TextView
    private val artist: TextView
    private val next: TextView
    private val position: TextView
    private val length: TextView
    private val sleepLabel: TextView
    private val bar: ProgressBar
    private val toggle: ImageButton
    private val eq: Ui.EqView
    private val live: TextView
    private val air: LinearLayout
    private val contentLabel: TextView
    private val contentRow: LinearLayout
    private val compact: Boolean
    private var shown: Library.Station? = null
    private var pendingStation: String? = null
    private var pendingUntilMs = 0L
    private var colorShown = 0
    private var lastPlaying: Boolean? = null
    private var lastSleepLabel: String? = null

    init {
        orientation = VERTICAL
        isClickable = true // touches do not fall through to the stations
        val side = dp(24f)
        val small = !wide && activity.resources.configuration.screenHeightDp < 640
        compact = small

        val top = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(8f), dp(6f), dp(8f), 0)
        }
        val close = Ui.icon(activity, R.drawable.ic_down, activity.getString(R.string.act_close), 48, Color.WHITE).apply {
            setOnClickListener { actions.close() }
        }
        top.addView(close, LayoutParams(dp(48f), dp(48f)))

        air = LinearLayout(activity).apply { gravity = Gravity.CENTER }
        eq = Ui.EqView(activity, Color.WHITE)
        air.addView(eq, LayoutParams(dp(14f), dp(12f)))
        live = Ui.strong(activity, activity.getString(R.string.live), 13f, Color.WHITE).apply {
            setPadding(dp(8f), 0, 0, 0)
        }
        air.addView(live)
        top.addView(air, LayoutParams(0, dp(48f), 1f))
        top.addView(ImageView(activity), LayoutParams(dp(48f), dp(48f))) // keeps "Live" in the middle
        addView(top)

        val body = LinearLayout(activity).apply { orientation = if (wide) HORIZONTAL else VERTICAL }
        addView(body, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))

        val art = FrameLayout(activity).apply {
            clipToPadding = false
            setPadding(dp(if (wide) 24f else 36f), dp(12f), if (wide) 0 else dp(36f), dp(12f))
        }
        logo = Ui.SquareImage(activity, 28f).apply { elevation = dp(16f).toFloat() }
        art.addView(logo, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER))
        body.addView(
            art,
            if (wide) LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 0.8f)
            else LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f)
        )

        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(side, 0, side, dp(if (wide) 4f else 16f))
        }
        body.addView(
            col,
            if (wide) LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f)
            else LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        )

        station = Ui.FitText(activity, if (wide) 26f else 32f, 20f, Color.WHITE, lines = 2)
        col.addView(station, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        title = Ui.oneLine(Ui.strong(activity, "", 19f, Color.WHITE)).apply {
            gravity = Gravity.CENTER
            setPadding(0, dp(if (wide) 2f else 10f), 0, 0)
        }
        col.addView(title)
        artist = Ui.oneLine(Ui.text(activity, "", 15f, SOFT)).apply { gravity = Gravity.CENTER }
        col.addView(artist)
        attachSwipe(art, logo, listOf(station, title, artist), actions::skip, actions::close)

        bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 1000
            progressDrawable = Ui.progressLine(activity, 0x38FFFFFF, Color.WHITE)
        }
        val blp = LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(5f)).apply {
            topMargin = dp(if (wide) 8f else 20f)
        }
        col.addView(bar, blp)

        val times = LinearLayout(activity).apply { setPadding(0, dp(6f), 0, 0) }
        position = Ui.text(activity, "0:00", 12f, SOFT)
        length = Ui.text(activity, "0:00", 12f, SOFT).apply { gravity = Gravity.END }
        times.addView(position, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        times.addView(length, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        col.addView(times)

        val controls = LinearLayout(activity).apply { gravity = Gravity.CENTER }
        val prev = Ui.icon(activity, R.drawable.ic_prev, activity.getString(R.string.act_prev), 64, Color.WHITE).apply {
            setOnClickListener { actions.skip(-1) }
        }
        val fwd = Ui.icon(activity, R.drawable.ic_next, activity.getString(R.string.act_next), 64, Color.WHITE).apply {
            setOnClickListener { actions.skip(1) }
        }
        toggle = Ui.icon(activity, R.drawable.ic_play, activity.getString(R.string.act_play), 76, Ui.NIGHT).apply {
            background = Ui.ripple(Ui.circle(Color.WHITE), Ui.circle(Color.WHITE))
            elevation = dp(6f).toFloat()
            setOnClickListener { actions.toggle() }
        }
        val sideBtn = dp(if (small) 52f else 64f)
        controls.addView(prev, LayoutParams(sideBtn, sideBtn))
        val midBtn = dp(if (small) 60f else 76f)
        val mid = LayoutParams(midBtn, midBtn).apply {
            setMargins(dp(24f), dp(if (small) 0f else 4f), dp(24f), dp(if (small) 0f else 4f))
        }
        controls.addView(toggle, mid)
        controls.addView(fwd, LayoutParams(sideBtn, sideBtn))
        col.addView(controls)

        val extras = LinearLayout(activity).apply {
            setPadding(0, dp(if (wide) 4f else if (small) 6f else 12f), 0, 0)
        }
        sleepLabel = extra(R.drawable.ic_timer, activity.getString(R.string.menu_sleep)).apply {
            setOnClickListener { actions.sleep() }
        }
        val alarm = extra(R.drawable.ic_alarm, activity.getString(R.string.wake_with_station)).apply {
            setOnClickListener { actions.alarm() }
        }
        val left = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { rightMargin = dp(6f) }
        val right = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { leftMargin = dp(6f) }
        extras.addView(sleepLabel, left)
        extras.addView(alarm, right)
        col.addView(extras)

        val row = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(16f), 0, dp(10f), 0)
            background = Ui.ripple(Ui.rounded(activity, 0x18FFFFFF, 18f), Ui.rounded(activity, Color.WHITE, 18f))
            isClickable = true
            isFocusable = true
            setOnClickListener { actions.content() }
        }
        contentLabel = Ui.oneLine(Ui.strong(activity, "", 13f, Color.WHITE))
        row.addView(contentLabel, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        val more = ImageView(activity).apply {
            setImageResource(R.drawable.ic_down)
            setColorFilter(Color.WHITE)
            rotation = -90f
        }
        row.addView(more, LayoutParams(dp(24f), dp(24f)))
        val clp = LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(if (wide || small) 40f else 48f)).apply {
            topMargin = dp(if (wide || small) 6f else 10f)
        }
        col.addView(row, clp)
        contentRow = row

        next = Ui.oneLine(Ui.text(activity, "", 13f, SOFT)).apply {
            gravity = Gravity.CENTER
            setPadding(0, dp(if (wide) 6f else 14f), 0, 0)
            if (small) visibility = GONE
        }
        col.addView(next)
        paint(StationColor.plain().tint)
    }

    private fun dp(v: Float): Int = Ui.dp(context, v)

    private fun attachSwipe(
        container: View,
        card: View,
        paired: List<View>,
        onSkip: (Int) -> Unit,
        onClose: () -> Unit
    ) {
        val slop = ViewConfiguration.get(activity).scaledTouchSlop
        var downX = 0f
        var downY = 0f
        var draggingX = false
        var tracker: VelocityTracker? = null
        val flingDetector = GestureDetector(activity, object : GestureDetector.SimpleOnGestureListener() {
            override fun onDown(e: MotionEvent): Boolean = true
            override fun onFling(from: MotionEvent?, to: MotionEvent, vx: Float, vy: Float): Boolean {
                if (!draggingX && vy > abs(vx) * 1.3f && vy > dp(600f)) {
                    onClose()
                    return true
                }
                return false
            }
        })
        container.setOnTouchListener { _, e ->
            flingDetector.onTouchEvent(e)
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downX = e.x
                    downY = e.y
                    draggingX = false
                    card.animate().cancel()
                    for (v in paired) v.animate().cancel()
                    tracker?.recycle()
                    tracker = VelocityTracker.obtain().apply { addMovement(e) }
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    tracker?.addMovement(e)
                    val dx = e.x - downX
                    val dy = e.y - downY
                    if (!draggingX && abs(dx) > slop && abs(dx) > abs(dy) * 1.2f) {
                        draggingX = true
                    }
                    if (draggingX) {
                        val w = max(1f, container.width.toFloat())
                        val a = (1f - abs(dx) / (w * 1.2f)).coerceIn(0.35f, 1f)
                        val s = (1f - abs(dx) / (w * 6f)).coerceIn(0.92f, 1f)
                        card.translationX = dx
                        card.alpha = a
                        card.scaleX = s
                        card.scaleY = s
                        for (v in paired) {
                            v.translationX = dx
                            v.alpha = a
                        }
                    }
                    true
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    tracker?.addMovement(e)
                    tracker?.computeCurrentVelocity(1000)
                    val vx = tracker?.xVelocity ?: 0f
                    tracker?.recycle()
                    tracker = null
                    if (draggingX) {
                        val dx = e.x - downX
                        val w = max(1f, container.width.toFloat())
                        val commit = e.actionMasked == MotionEvent.ACTION_UP &&
                            (abs(dx) > w * 0.25f || (abs(vx) > dp(450f) && dx * vx > 0f))
                        if (commit) {
                            val dir = if (dx < 0f) 1 else -1
                            for (v in paired) {
                                v.animate()
                                    .translationX(-dir * w * 0.85f)
                                    .alpha(0f)
                                    .setDuration(130L)
                                    .setInterpolator(DecelerateInterpolator())
                                    .start()
                            }
                            card.animate()
                                .translationX(-dir * w * 0.85f)
                                .alpha(0f)
                                .scaleX(0.92f)
                                .scaleY(0.92f)
                                .setDuration(130L)
                                .setInterpolator(DecelerateInterpolator())
                                .withEndAction {
                                    onSkip(dir)
                                    previewAdjacent(dir)
                                    card.translationX = dir * w * 0.42f
                                    card.alpha = 0f
                                    card.scaleX = 0.94f
                                    card.scaleY = 0.94f
                                    card.animate()
                                        .translationX(0f)
                                        .alpha(1f)
                                        .scaleX(1f)
                                        .scaleY(1f)
                                        .setDuration(180L)
                                        .setInterpolator(DecelerateInterpolator())
                                        .start()
                                    for (v in paired) {
                                        v.translationX = dir * w * 0.42f
                                        v.alpha = 0f
                                        v.animate()
                                            .translationX(0f)
                                            .alpha(1f)
                                            .setDuration(180L)
                                            .setInterpolator(DecelerateInterpolator())
                                            .start()
                                    }
                                }
                                .start()
                        } else {
                            card.animate()
                                .translationX(0f)
                                .alpha(1f)
                                .scaleX(1f)
                                .scaleY(1f)
                                .setDuration(180L)
                                .setInterpolator(DecelerateInterpolator())
                                .start()
                            for (v in paired) {
                                v.animate()
                                    .translationX(0f)
                                    .alpha(1f)
                                    .setDuration(180L)
                                    .setInterpolator(DecelerateInterpolator())
                                    .start()
                            }
                        }
                        draggingX = false
                    }
                    true
                }
                else -> false
            }
        }
    }

    private fun extra(icon: Int, label: String): TextView {
        val sp = if (activity.resources.configuration.screenWidthDp < 360) 12f else 13f
        val d = activity.getDrawable(icon)!!.mutate().apply {
            setBounds(0, 0, dp(20f), dp(20f))
            setTint(Color.WHITE)
        }
        return Ui.strong(activity, label, sp, Color.WHITE).apply {
            gravity = Gravity.CENTER
            maxLines = 2
            minHeight = dp(if (activity.resources.configuration.screenHeightDp < 640) 44f else 52f)
            setPadding(dp(8f), dp(8f), dp(8f), dp(8f))
            tag = d
            text = withIcon(d, label)
            background = Ui.ripple(Ui.rounded(activity, 0x24FFFFFF, 18f), Ui.rounded(activity, Color.WHITE, 18f))
            isClickable = true
            isFocusable = true
        }
    }

    /** An icon inside a line of text, vertically centered with the letters. */
    private class CenteredIcon(d: Drawable) : ImageSpan(d) {
        override fun getSize(paint: Paint, text: CharSequence, start: Int, end: Int, fm: Paint.FontMetricsInt?): Int =
            drawable.bounds.right

        override fun draw(
            c: Canvas, text: CharSequence, start: Int, end: Int,
            x: Float, top: Int, y: Int, bottom: Int, paint: Paint
        ) {
            val d = drawable
            val fm = paint.fontMetrics
            c.save()
            c.translate(x, y + (fm.ascent + fm.descent) / 2f - d.bounds.height() / 2f)
            d.draw(c)
            c.restore()
        }
    }

    private fun setExtra(t: TextView, label: String) {
        if (t === sleepLabel && label == lastSleepLabel) return
        if (t === sleepLabel) lastSleepLabel = label
        val s = withIcon(t.tag as Drawable, label)
        if (s.toString() != t.text.toString()) t.text = s
    }

    private fun paint(tint: Int) {
        if (tint == colorShown) return
        colorShown = tint
        background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(tint, tint, Ui.NIGHT))
    }

    fun color(): Int = colorShown

    private fun previewAdjacent(dir: Int) {
        val list = PackStore.get(context).stations
        if (list.isEmpty()) return
        val curIdx = list.indexOfFirst { it === shown || it.name == shown?.name }
        if (curIdx < 0) return
        val nextSt = list[((curIdx + dir) % list.size + list.size) % list.size]
        pendingStation = nextSt.name
        pendingUntilMs = System.currentTimeMillis() + 400L
        shown = nextSt
        logo.setImageBitmap(Logos.get(nextSt, 256))
        logo.contentDescription = nextSt.name
        paint(Logos.color(nextSt).tint)
        set(station, nextSt.name)
        val now = System.currentTimeMillis() / 1000.0
        val items = nextSt.programme(RadioService.content(context), RadioService.crossfade(context)).itemsFrom(now, 2)
        val cur = items.firstOrNull { now < it.end } ?: items.firstOrNull()
        if (cur != null) {
            var t = RadioService.itemTitle(context, cur)
            var a = RadioService.itemArtist(context, cur)
            if (cur.kind == Schedule.SONG && cur.track.partStart != null) {
                val k = cur.track.partAt(now - cur.start)
                if (k >= 0 && cur.track.partTitle != null && cur.track.partTitle[k].isNotEmpty()) {
                    t = cur.track.partTitle[k]
                    a = cur.track.partArtist?.getOrNull(k) ?: a
                }
            }
            set(title, t)
            set(artist, a)
        }
    }

    /** Shows what the radio is doing; `st` is the station on air, or the one that "play" would start. */
    fun show(st: Library.Station?, radio: RadioService?) {
        val pend = pendingStation
        if (pend != null) {
            if (st?.name == pend || radio?.stationName == pend || System.currentTimeMillis() >= pendingUntilMs) {
                pendingStation = null
            } else {
                return
            }
        }
        val has = st != null && st.hasMore()
        set(contentLabel, Content.summary(context, st))
        if (contentRow.isEnabled != has) {
            contentRow.isEnabled = has
            contentRow.isClickable = has
        }
        val rowVis = if (has || !compact) VISIBLE else GONE
        if (contentRow.visibility != rowVis) contentRow.visibility = rowVis
        contentRow.alpha = if (has) 1f else 0.55f
        val active = radio != null && radio.state != RadioService.STOPPED && st != null && st.name == radio.stationName
        val playing = active && radio.state == RadioService.PLAYING
        if (st !== shown) {
            shown = st
            logo.setImageBitmap(st?.let { Logos.get(it, 256) })
            logo.contentDescription = st?.name
            paint(st?.let { Logos.color(it).tint } ?: StationColor.plain().tint)
            set(station, st?.name ?: "")
        }
        eq.setDancing(playing)
        air.alpha = if (playing) 1f else 0.6f
        set(live, context.getString(if (active && !playing) R.string.paused else R.string.live))
        air.visibility = if (active) VISIBLE else INVISIBLE
        if (lastPlaying == null || lastPlaying != playing) {
            lastPlaying = playing
            toggle.setImageResource(if (playing) R.drawable.ic_pause else R.drawable.ic_play)
            toggle.contentDescription = context.getString(if (playing) R.string.act_pause else R.string.act_play)
        }
        val len = if (active && radio.itemStart > 0) max(1.0, radio.itemEnd - radio.itemStart) else 0.0
        val pos = if (len > 0) max(0.0, System.currentTimeMillis() / 1000.0 - radio!!.itemStart) else 0.0
        bar.progress = if (len > 0) min(1000.0, 1000.0 * pos / len).toInt() else 0
        set(position, Ui.fmt(pos))
        set(length, Ui.fmt(len))
        if (active) {
            set(title, if (radio.title.isEmpty()) context.getString(R.string.loading) else radio.title)
            set(artist, radio.artist)
            set(next, if (radio.nextText.isEmpty()) "" else context.getString(R.string.up_next, radio.nextText))
        } else {
            set(title, if (st == null) "" else context.getString(R.string.tap_play))
            set(artist, if (st == null) "" else context.getString(if (st.talk) R.string.shows_count else R.string.songs_count, st.songs.size))
            set(next, "")
        }
        val left = if (active) radio.sleepAt - System.currentTimeMillis() else 0L
        setExtra(
            sleepLabel,
            if (left > 0) context.getString(R.string.sleep_active, ((left + 59_999L) / 60_000L).toInt())
            else context.getString(R.string.menu_sleep)
        )
    }
}
