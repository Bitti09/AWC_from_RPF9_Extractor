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
import android.view.ViewGroup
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
        val swipe = GestureDetector(activity, object : GestureDetector.SimpleOnGestureListener() {
            override fun onDown(e: MotionEvent): Boolean = true

            override fun onFling(from: MotionEvent?, to: MotionEvent, vx: Float, vy: Float): Boolean {
                if (from == null || abs(vx) < abs(vy) * 1.3f || abs(to.x - from.x) < dp(48f)) {
                    if (vy > abs(vx) * 1.3f && vy > dp(600f)) {
                        actions.close()
                        return true
                    }
                    return false
                }
                actions.skip(if (vx < 0) 1 else -1)
                return true
            }
        })
        art.setOnTouchListener { _, e -> swipe.onTouchEvent(e) }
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

        station = Ui.FitText(activity, if (wide) 26f else 32f, 20f, Color.WHITE)
        col.addView(station, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        title = Ui.oneLine(Ui.strong(activity, "", 19f, Color.WHITE)).apply {
            gravity = Gravity.CENTER
            setPadding(0, dp(if (wide) 2f else 10f), 0, 0)
        }
        col.addView(title)
        artist = Ui.oneLine(Ui.text(activity, "", 15f, SOFT)).apply { gravity = Gravity.CENTER }
        col.addView(artist)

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

    /** Shows what the radio is doing; `st` is the station on air, or the one that "play" would start. */
    fun show(st: Library.Station?, radio: RadioService?) {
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
