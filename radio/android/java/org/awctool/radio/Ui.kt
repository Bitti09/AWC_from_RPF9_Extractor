package org.awctool.radio

import android.app.Dialog
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Outline
import android.graphics.Paint
import android.graphics.Typeface
import android.graphics.drawable.ClipDrawable
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.LayerDrawable
import android.graphics.drawable.RippleDrawable
import android.graphics.drawable.ShapeDrawable
import android.graphics.drawable.shapes.OvalShape
import android.os.SystemClock
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.ViewOutlineProvider
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import java.util.Locale
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sin

/**
 * The look of the app in one place: Vice City evening palette, Poiret One display lettering,
 * and shared View building blocks for all screens.
 */
internal object Ui {
    const val NIGHT = 0xFF15122A.toInt()          // the app's background
    const val SURFACE = 0xFF211D3C.toInt()        // bars, sheets
    const val RAISED = 0xFF2E2951.toInt()         // things on a surface
    const val TEXT = 0xFFF5F2FF.toInt()
    const val MUTED = 0xFFABA4CC.toInt()
    const val SUN = 0xFFFF8A6C.toInt()            // actions and everything that is switched on
    const val WARN = 0xFFFFC46B.toInt()
    const val RIPPLE = 0x33FFFFFF

    /** The sky of the icon, from top to horizon: the ringing alarm is a sunrise. */
    val SKY = intArrayOf(
        0xFF2A2064.toInt(),
        0xFF6D4398.toInt(),
        0xFFD2599B.toInt(),
        0xFFFF8C60.toInt(),
        0xFFFFBC64.toInt()
    )

    @Volatile
    var displayFont: Typeface? = null

    fun dp(c: Context, v: Float): Int =
        TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, c.resources.displayMetrics).toInt()

    /** Pad an Activity root view for status bar, camera notch/cutout, and bottom nav bar (Android 15+ edge-to-edge). */
    fun applySystemInsets(v: View) {
        val pl = v.paddingLeft
        val pt = v.paddingTop
        val pr = v.paddingRight
        val pb = v.paddingBottom
        ViewCompat.setOnApplyWindowInsetsListener(v) { view, insets ->
            val sys = insets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout()
            )
            view.setPadding(pl + sys.left, pt + sys.top, pr + sys.right, pb + sys.bottom)
            insets
        }
        ViewCompat.requestApplyInsets(v)
    }

    /** Pad a bottom sheet for bottom navigation bar / gesture pill and side cutouts. */
    fun applyBottomInsets(v: View) {
        val pl = v.paddingLeft
        val pt = v.paddingTop
        val pr = v.paddingRight
        val pb = v.paddingBottom
        ViewCompat.setOnApplyWindowInsetsListener(v) { view, insets ->
            val sys = insets.getInsets(
                WindowInsetsCompat.Type.navigationBars() or WindowInsetsCompat.Type.displayCutout()
            )
            view.setPadding(pl + sys.left, pt, pr + sys.right, pb + sys.bottom)
            insets
        }
        ViewCompat.requestApplyInsets(v)
    }

    // ------------------------------------------------------------------------------------------ text
    fun text(c: Context, s: CharSequence, sp: Float, color: Int): TextView = TextView(c).apply {
        text = s
        setTextSize(TypedValue.COMPLEX_UNIT_SP, sp)
        setTextColor(color)
    }

    fun strong(c: Context, s: CharSequence, sp: Float, color: Int): TextView = text(c, s, sp, color).apply {
        typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
    }

    /** Headlines and clock digits in Poiret One (assets, SIL Open Font License); only for large sizes, it is thin. */
    fun display(c: Context, s: CharSequence, sp: Float, color: Int): TextView = text(c, s, sp, color).apply {
        typeface = displayFont(c)
        includeFontPadding = false
    }

    fun displayFont(c: Context): Typeface {
        displayFont?.let { return it }
        val loaded = try {
            Typeface.createFromAsset(c.applicationContext.assets, "PoiretOne-Regular.ttf")
        } catch (e: RuntimeException) {
            AppLog.e("display font", e)
            Typeface.create("sans-serif-thin", Typeface.NORMAL)
        }
        displayFont = loaded
        return loaded
    }

    /** Display lettering that shrinks to fit; when `lines > 1`, wraps cleanly instead of truncating long titles. */
    class FitText(
        c: Context,
        private val largest: Float,
        private val smallest: Float,
        color: Int,
        private val lines: Int = 1
    ) : TextView(c) {
        private val probe = Paint()

        init {
            typeface = displayFont(c)
            setTextColor(color)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, largest)
            maxLines = lines
            ellipsize = TextUtils.TruncateAt.END
            gravity = Gravity.CENTER
        }

        override fun onMeasure(widthSpec: Int, heightSpec: Int) {
            val room = MeasureSpec.getSize(widthSpec) - paddingLeft - paddingRight
            if (MeasureSpec.getMode(widthSpec) != MeasureSpec.UNSPECIFIED && room > 0 && text.isNotEmpty()) {
                val px = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 1f, resources.displayMetrics)
                probe.set(paint)
                probe.textSize = largest * px
                val need = probe.measureText(text.toString())
                val singleSize = if (need <= room) largest * px else largest * px * room / need * 0.97f
                val size = if (singleSize >= smallest * px) {
                    singleSize
                } else if (lines > 1) {
                    // Wrap cleanly to 2 lines at a comfortable size, shrinking only if still too long for 2 lines
                    val twoRoom = room * lines * 0.92f
                    val twoSize = if (need <= twoRoom) min(largest * 0.8f * px, largest * px * twoRoom / need) else largest * px * twoRoom / need
                    max(smallest * 0.85f * px, min(largest * 0.82f * px, twoSize))
                } else {
                    smallest * px
                }
                if (abs(size - textSize) > 0.5f) setTextSize(TypedValue.COMPLEX_UNIT_PX, size)
            }
            super.onMeasure(widthSpec, heightSpec)
        }
    }

    fun oneLine(t: TextView): TextView = t.apply {
        isSingleLine = true
        ellipsize = TextUtils.TruncateAt.END
    }

    // ------------------------------------------------------------------------------------------ shapes
    fun rounded(c: Context, color: Int, radiusDp: Float): GradientDrawable = GradientDrawable().apply {
        setColor(color)
        cornerRadius = dp(c, radiusDp).toFloat()
    }

    /** Ripple touch feedback that stays inside the mask shape. */
    fun ripple(content: Drawable?, mask: Drawable?): Drawable =
        RippleDrawable(ColorStateList.valueOf(RIPPLE), content, mask)

    fun circle(color: Int): Drawable = ShapeDrawable(OvalShape()).apply {
        paint.color = color
    }

    fun clip(v: View, radiusDp: Float) {
        v.clipToOutline = true
        v.outlineProvider = object : ViewOutlineProvider() {
            override fun getOutline(view: View, o: Outline) {
                o.setRoundRect(0, 0, view.width, view.height, dp(view.context, radiusDp).toFloat())
            }
        }
    }

    /** An image that is as high as it is wide, with rounded corners. */
    class SquareImage(c: Context, radiusDp: Float) : ImageView(c) {
        init {
            scaleType = ScaleType.CENTER_CROP
            clip(this, radiusDp)
        }

        override fun onMeasure(w: Int, h: Int) {
            var side = MeasureSpec.getSize(w)
            if (MeasureSpec.getMode(h) != MeasureSpec.UNSPECIFIED) side = min(side, MeasureSpec.getSize(h))
            setMeasuredDimension(side, side)
        }
    }

    fun logo(c: Context, b: Bitmap?, radiusDp: Float): ImageView = SquareImage(c, radiusDp).apply {
        if (b != null) setImageBitmap(b)
    }

    // ------------------------------------------------------------------------------------------ controls
    /** A pill button: filled for the one main action of a screen, quiet for the others. */
    fun button(c: Context, label: CharSequence, main: Boolean): TextView =
        strong(c, label, 15f, if (main) NIGHT else TEXT).apply {
            gravity = Gravity.CENTER
            background = ripple(rounded(c, if (main) SUN else RAISED, 28f), rounded(c, Color.WHITE, 28f))
            setPadding(dp(c, 24f), dp(c, 14f), dp(c, 24f), dp(c, 14f))
            minHeight = dp(c, 52f)
            isClickable = true
            isFocusable = true
        }

    fun icon(c: Context, res: Int, description: CharSequence, sizeDp: Int, color: Int): ImageButton =
        ImageButton(c).apply {
            setImageResource(res)
            setColorFilter(color)
            background = ripple(null, circle(Color.WHITE))
            scaleType = ImageView.ScaleType.FIT_CENTER
            val pad = dp(c, sizeDp / 4f)
            setPadding(pad, pad, pad, pad)
            contentDescription = description
        }

    fun toggle(c: Context, on: Boolean): Switch = Switch(c).apply {
        isChecked = on
        val states = arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf())
        thumbTintList = ColorStateList(states, intArrayOf(SUN, 0xFFCFCAE6.toInt()))
        trackTintList = ColorStateList(states, intArrayOf(SUN, MUTED))
    }

    /** A rounded line that fills from the left: the progress of the song. */
    fun progressLine(c: Context, track: Int, fill: Int): Drawable {
        val done = ClipDrawable(rounded(c, fill, 3f), Gravity.START, ClipDrawable.HORIZONTAL)
        return LayerDrawable(arrayOf(rounded(c, track, 3f), done)).apply {
            setId(0, android.R.id.background)
            setId(1, android.R.id.progress)
        }
    }

    /** Three bars that dance while a station plays (and rest while it is paused): the "this is on air" sign. */
    class EqView(c: Context, color: Int) : View(c) {
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply { this.color = color }
        private var dancing = true

        fun setDancing(on: Boolean) {
            if (on != dancing) {
                dancing = on
                invalidate()
            }
        }

        override fun onDraw(c: Canvas) {
            val w = width.toFloat()
            val h = height.toFloat()
            val bw = w / 5f
            val t = SystemClock.uptimeMillis()
            for (i in 0 until 3) {
                val f = if (dancing) 0.3 + 0.7 * abs(sin(t / 240.0 * (1 + 0.43 * i) + i * 1.7)) else 0.35
                val bh = (h * f).toFloat()
                c.drawRoundRect(i * 2 * bw, h - bh, i * 2 * bw + bw, h, bw / 2, bw / 2, paint)
            }
            if (dancing) postInvalidateDelayed(33)
        }
    }

    // ------------------------------------------------------------------------------------------ bottom sheets
    /** One choice in a bottom sheet. */
    class Choice(
        val label: CharSequence,
        val image: Bitmap?,
        val chosen: Boolean,
        val sub: CharSequence? = null,
        val action: () -> Unit
    )

    /** A list that slides up from the bottom; tapping a row runs its action and closes the sheet. */
    fun sheet(c: Context, title: CharSequence, choices: List<Choice>): Dialog {
        val d = Dialog(c, R.style.AppSheet)
        val r = dp(c, 28f).toFloat()
        val box = LinearLayout(c).apply {
            orientation = LinearLayout.VERTICAL
            background = GradientDrawable().apply {
                setColor(SURFACE)
                cornerRadii = floatArrayOf(r, r, r, r, 0f, 0f, 0f, 0f)
            }
            setPadding(0, dp(c, 20f), 0, dp(c, 8f))
        }
        val head = display(c, title, 26f, TEXT).apply {
            setPadding(dp(c, 24f), 0, dp(c, 24f), dp(c, 12f))
        }
        box.addView(head)
        val rows = LinearLayout(c).apply { orientation = LinearLayout.VERTICAL }
        var current: View? = null
        for (ch in choices) {
            val row = LinearLayout(c).apply {
                gravity = Gravity.CENTER_VERTICAL
                minimumHeight = dp(c, 56f)
                setPadding(dp(c, 24f), dp(c, 6f), dp(c, 24f), dp(c, 6f))
                background = ripple(if (ch.chosen) ColorDrawable(RAISED) else null, ColorDrawable(Color.WHITE))
                isClickable = true
                isFocusable = true
            }
            if (ch.image != null) {
                val lp = LinearLayout.LayoutParams(dp(c, 44f), dp(c, 44f)).apply { rightMargin = dp(c, 16f) }
                row.addView(logo(c, ch.image, 10f), lp)
            }
            if (ch.sub != null) {
                val col = LinearLayout(c).apply { orientation = LinearLayout.VERTICAL }
                col.addView(oneLine(strong(c, ch.label, 16f, if (ch.chosen) SUN else TEXT)))
                col.addView(
                    text(c, ch.sub, 13f, MUTED).apply {
                        maxLines = 2
                        ellipsize = TextUtils.TruncateAt.END
                        setPadding(0, dp(c, 2f), 0, 0)
                    }
                )
                row.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            } else {
                row.addView(
                    oneLine(strong(c, ch.label, 16f, if (ch.chosen) SUN else TEXT)),
                    LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
                )
            }
            if (ch.chosen) {
                val tick = ImageView(c).apply {
                    setImageResource(R.drawable.ic_check)
                    setColorFilter(SUN)
                }
                row.addView(tick, LinearLayout.LayoutParams(dp(c, 24f), dp(c, 24f)))
                current = row
            }
            row.setOnClickListener {
                d.dismiss()
                ch.action()
            }
            rows.addView(row)
        }
        val scroll = object : ScrollView(c) {
            override fun onMeasure(w: Int, h: Int) {
                val max = (resources.displayMetrics.heightPixels * 0.68f).toInt()
                super.onMeasure(w, MeasureSpec.makeMeasureSpec(max, MeasureSpec.AT_MOST))
            }
        }
        scroll.addView(rows)
        box.addView(scroll)
        applyBottomInsets(box)
        d.setContentView(box)
        d.window?.apply {
            setGravity(Gravity.BOTTOM)
            setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        }
        current?.let { show ->
            scroll.post { scroll.scrollTo(0, max(0, show.top - dp(c, 120f))) }
        }
        d.show()
        return d
    }

    /** One switch in a bottom sheet. */
    class Toggle(
        val name: CharSequence,
        val what: CharSequence,
        val on: Boolean,
        val enabled: Boolean,
        val changed: (Boolean) -> Unit
    )

    /** Switches in a sheet that slides up from the bottom; stays open until dismissed. */
    fun switchSheet(c: Context, title: CharSequence, toggles: List<Toggle>): Dialog {
        val d = Dialog(c, R.style.AppSheet)
        val r = dp(c, 28f).toFloat()
        val box = LinearLayout(c).apply {
            orientation = LinearLayout.VERTICAL
            background = GradientDrawable().apply {
                setColor(SURFACE)
                cornerRadii = floatArrayOf(r, r, r, r, 0f, 0f, 0f, 0f)
            }
            setPadding(0, dp(c, 20f), 0, dp(c, 8f))
        }
        val head = display(c, title, 26f, TEXT).apply {
            setPadding(dp(c, 24f), 0, dp(c, 24f), dp(c, 8f))
        }
        box.addView(head)
        val rows = LinearLayout(c).apply { orientation = LinearLayout.VERTICAL }
        for (t in toggles) {
            val row = LinearLayout(c).apply {
                gravity = Gravity.CENTER_VERTICAL
                minimumHeight = dp(c, 60f)
                setPadding(dp(c, 24f), dp(c, 6f), dp(c, 20f), dp(c, 6f))
                background = ripple(null, ColorDrawable(Color.WHITE))
            }
            val words = LinearLayout(c).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(0, 0, dp(c, 12f), 0)
                addView(strong(c, t.name, 16f, TEXT))
                addView(text(c, t.what, 13f, MUTED))
            }
            row.addView(words, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            val s = toggle(c, t.on).apply {
                contentDescription = t.name
                isEnabled = t.enabled
                setOnCheckedChangeListener { _, now -> t.changed(now) }
            }
            row.addView(s)
            if (t.enabled) {
                row.isClickable = true
                row.isFocusable = true
                row.setOnClickListener { s.toggle() }
            } else {
                row.alpha = 0.45f
            }
            rows.addView(row)
        }
        val scroll = object : ScrollView(c) {
            override fun onMeasure(w: Int, h: Int) {
                val max = (resources.displayMetrics.heightPixels * 0.78f).toInt()
                super.onMeasure(w, MeasureSpec.makeMeasureSpec(max, MeasureSpec.AT_MOST))
            }
        }
        scroll.addView(rows)
        box.addView(scroll)
        applyBottomInsets(box)
        d.setContentView(box)
        d.window?.apply {
            setGravity(Gravity.BOTTOM)
            setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        }
        d.show()
        return d
    }

    /** Pick one of the stations (with their logos). */
    fun stationSheet(
        c: Context,
        title: CharSequence,
        stations: List<Library.Station>,
        chosen: String,
        first: CharSequence?,
        picked: (String) -> Unit
    ): Dialog {
        val out = ArrayList<Choice>()
        if (first != null) out.add(Choice(first, null, chosen.isEmpty()) { picked("") })
        for (s in stations) {
            out.add(Choice(s.name, Logos.get(s, 128), s.name == chosen) { picked(s.name) })
        }
        return sheet(c, title, out)
    }

    // ------------------------------------------------------------------------------------------ words
    /** "Mon, Tue, Fri", "Every day", "Once" ... for the day bits of an alarm. */
    fun days(c: Context, days: Int): String {
        if (days == 0) return c.getString(R.string.days_once)
        if (days == Alarm.EVERY_DAY) return c.getString(R.string.days_every)
        if (days == Alarm.WORKDAYS) return c.getString(R.string.days_work)
        if (days == Alarm.WEEKEND) return c.getString(R.string.days_weekend)
        val names = c.resources.getStringArray(R.array.days_short)
        val out = ArrayList<String>()
        for (i in 0 until 7) if ((days and (1 shl i)) != 0) out.add(names[i])
        return TextUtils.join(", ", out)
    }

    /** "in 1 day 3 h", "in 8 h 12 min", "in 5 min": how long until the alarm rings. */
    fun until(c: Context, at: Long, now: Long): String {
        val min = max(1L, (at - now + 59_999L) / 60_000L)
        if (min >= 24 * 60) return c.getString(R.string.until_days, (min / (24 * 60)).toInt(), ((min % (24 * 60)) / 60).toInt())
        if (min >= 60) return c.getString(R.string.until_hours, (min / 60).toInt(), (min % 60).toInt())
        return c.getString(R.string.until_minutes, min.toInt())
    }

    fun clock(hour: Int, minute: Int): String =
        String.format(Locale.getDefault(), "%02d:%02d", hour, minute)

    /** The title of an episode; "Episode 3" for a pack that does not know it. */
    fun episodeName(c: Context, podcast: Library.Station, i: Int): String {
        val title = podcast.songs[i].title
        return if (title.isEmpty()) c.getString(R.string.episode_n, i + 1) else title
    }

    /** The name of a station or podcast; a group of the score has a translated one. */
    fun nameOf(c: Context, st: Library.Station?): String {
        if (st == null) return ""
        if (st.music) return queueName(c, Music.listOf(st.name))
        if (st.score == null) return st.name
        return c.getString(
            when (st.score) {
                "openworld" -> R.string.score_openworld
                "mission" -> R.string.score_mission
                "compound" -> R.string.score_compound
                "places" -> R.string.score_places
                "menu" -> R.string.score_menu
                "branches" -> R.string.score_branches
                else -> R.string.score_activity
            }
        )
    }

    /** What a queue of songs is called: its playlist or artist, "All songs", or what was searched for. */
    fun queueName(c: Context, list: String): String = when {
        list.startsWith(Music.LIST) -> list.substring(Music.LIST.length)
        list.startsWith(Music.ARTIST) -> list.substring(Music.ARTIST.length)
        list.startsWith(Music.SEARCH) -> c.getString(R.string.search_of, list.substring(Music.SEARCH.length))
        else -> c.getString(R.string.all_songs)
    }

    fun fmt(sec: Double): String {
        val s = max(0.0, sec).toInt()
        return "${s / 60}:${if (s % 60 < 10) "0" else ""}${s % 60}"
    }
}
