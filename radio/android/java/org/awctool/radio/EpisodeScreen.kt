package org.awctool.radio

import android.annotation.SuppressLint
import android.app.Activity
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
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
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.SeekBar
import android.widget.TextView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.roundToInt

/**
 * The large player for on-demand playback: podcasts, score groups, and music queues.
 */
@SuppressLint("ClickableViewAccessibility", "ViewConstructor")
internal class EpisodeScreen(
    private val activity: Activity,
    wide: Boolean,
    actions: Actions
) : LinearLayout(activity) {

    interface Actions {
        fun close()
        fun toggle()
        fun jump(seconds: Int)
        fun seek(seconds: Double)
        fun skip(delta: Int)
        fun sleep()
        fun episodes(podcast: String)
        fun shuffle()
        fun repeat()
        fun layers()
        fun stems()
    }

    companion object {
        private const val SOFT = 0xCCFFFFFF.toInt()

        private fun set(t: TextView, s: String) {
            if (s != t.text.toString()) t.text = s
        }
    }

    private val cover: Ui.SquareImage
    private val coverScrim: View
    private val coverSpinner: ProgressBar
    private val kind: TextView
    private val name: TextView
    private val title: TextView
    private val position: TextView
    private val left: TextView
    private val sleep: TextView
    private val next: TextView
    private val list: TextView
    private val shuffle: TextView
    private val repeat: TextView
    private val order: LinearLayout // shuffle and repeat: only for songs
    private val layersBtn: ImageButton
    private val layersPill: TextView
    private val stemsPill: TextView
    private val layersRow: LinearLayout // only for multi-layer interactive score pieces
    private var coverShown: Library.Station? = null
    private val bar: SeekBar
    private val toggle: ImageButton
    private val before: ImageButton
    private val after: ImageButton
    private val back: FrameLayout
    private val forward: FrameLayout
    private var shown: Library.Station? = null
    private var lastIndex = -1
    private var lastRepeat = Episodes.REPEAT_OFF
    private var pendingIndex = -1
    private var pendingUntilMs = 0L
    private var colorShown = 0
    private var length = 0.0
    private var dragging = false
    private var lastPlaying: Boolean? = null

    init {
        orientation = VERTICAL
        isClickable = true
        val small = !wide && activity.resources.configuration.screenHeightDp < 640

        val top = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(8f), dp(6f), dp(8f), 0)
        }
        val close = Ui.icon(activity, R.drawable.ic_down, activity.getString(R.string.act_close), 48, Color.WHITE).apply {
            setOnClickListener { actions.close() }
        }
        top.addView(close, LayoutParams(dp(48f), dp(48f)))
        kind = Ui.strong(activity, activity.getString(R.string.podcast), 13f, Color.WHITE).apply { gravity = Gravity.CENTER }
        top.addView(kind, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        layersBtn = Ui.icon(activity, R.drawable.ic_layers, activity.getString(R.string.layers_title), 48, Color.WHITE).apply {
            visibility = INVISIBLE
            setOnClickListener { actions.layers() }
        }
        top.addView(layersBtn, LayoutParams(dp(48f), dp(48f)))
        addView(top)

        val body = LinearLayout(activity).apply { orientation = if (wide) HORIZONTAL else VERTICAL }
        addView(body, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))

        val art = FrameLayout(activity).apply {
            clipToPadding = false
            setPadding(dp(if (wide) 24f else 36f), dp(12f), if (wide) 0 else dp(36f), dp(12f))
        }
        cover = Ui.SquareImage(activity, 28f).apply { elevation = dp(16f).toFloat() }
        art.addView(cover, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER))
        coverScrim = View(activity).apply {
            background = Ui.circle(0x88000000.toInt())
            elevation = dp(18f).toFloat()
            visibility = GONE
        }
        art.addView(coverScrim, FrameLayout.LayoutParams(dp(84f), dp(84f), Gravity.CENTER))
        coverSpinner = ProgressBar(activity).apply {
            isIndeterminate = true
            indeterminateTintList = ColorStateList.valueOf(Color.WHITE)
            elevation = dp(20f).toFloat()
            visibility = GONE
        }
        art.addView(coverSpinner, FrameLayout.LayoutParams(dp(48f), dp(48f), Gravity.CENTER))
        body.addView(
            art,
            if (wide) LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 0.8f)
            else LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f)
        )

        val col = LinearLayout(activity).apply {
            orientation = VERTICAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(18f), 0, dp(18f), dp(if (wide) 4f else 16f))
        }
        body.addView(
            col,
            if (wide) LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f)
            else LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        )

        name = Ui.FitText(activity, if (wide) 26f else 32f, 20f, Color.WHITE, lines = 2)
        col.addView(name, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        title = Ui.oneLine(Ui.strong(activity, "", 18f, Color.WHITE)).apply {
            gravity = Gravity.CENTER
            setPadding(0, dp(if (wide || small) 2f else 10f), 0, 0)
        }
        col.addView(title)
        attachSwipe(art, cover, listOf(name, title), actions::skip, actions::close)

        bar = SeekBar(activity).apply {
            max = 1000
            contentDescription = activity.getString(R.string.act_seek)
            progressTintList = ColorStateList.valueOf(Color.WHITE)
            thumbTintList = ColorStateList.valueOf(Color.WHITE)
            progressBackgroundTintList = ColorStateList.valueOf(0x66FFFFFF)
            setPadding(dp(8f), dp(8f), dp(8f), dp(8f))
            setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                override fun onProgressChanged(s: SeekBar, value: Int, fromUser: Boolean) {
                    if (!fromUser) return
                    times(length * value / 1000.0)
                    if (!dragging) actions.seek(length * value / 1000.0)
                }

                override fun onStartTrackingTouch(s: SeekBar) {
                    dragging = true
                }

                override fun onStopTrackingTouch(s: SeekBar) {
                    dragging = false
                    actions.seek(length * s.progress / 1000.0)
                }
            })
        }
        val blp = LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(if (wide || small) 4f else 14f)
        }
        col.addView(bar, blp)

        val times = LinearLayout(activity).apply { setPadding(dp(8f), 0, dp(8f), 0) }
        position = Ui.text(activity, "0:00", 12f, SOFT)
        left = Ui.text(activity, "0:00", 12f, SOFT).apply { gravity = Gravity.END }
        times.addView(position, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        times.addView(left, LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        col.addView(times)

        val controls = LinearLayout(activity).apply { gravity = Gravity.CENTER }
        before = Ui.icon(activity, R.drawable.ic_prev, activity.getString(R.string.act_prev_episode), 48, Color.WHITE).apply {
            setOnClickListener { actions.skip(-1) }
        }
        after = Ui.icon(activity, R.drawable.ic_next, activity.getString(R.string.act_next_episode), 48, Color.WHITE).apply {
            setOnClickListener { actions.skip(1) }
        }
        toggle = Ui.icon(activity, R.drawable.ic_play, activity.getString(R.string.act_resume), 72, Ui.NIGHT).apply {
            background = Ui.ripple(Ui.circle(Color.WHITE), Ui.circle(Color.WHITE))
            elevation = dp(6f).toFloat()
            setOnClickListener { actions.toggle() }
        }
        back = jumpButton(R.drawable.ic_rewind, R.string.act_rewind, RadioService.BACK_SECONDS).apply {
            getChildAt(0).setOnClickListener { actions.jump(-RadioService.BACK_SECONDS) }
        }
        forward = jumpButton(R.drawable.ic_forward, R.string.act_forward, RadioService.FORWARD_SECONDS).apply {
            getChildAt(0).setOnClickListener { actions.jump(RadioService.FORWARD_SECONDS) }
        }
        val side = dp(48f)
        val jump = dp(if (small) 52f else 58f)
        val big = dp(if (small) 60f else 72f)
        controls.addView(before, LayoutParams(side, side))
        space(controls)
        controls.addView(back, LayoutParams(jump, jump))
        space(controls)
        controls.addView(toggle, LayoutParams(big, big))
        space(controls)
        controls.addView(forward, LayoutParams(jump, jump))
        space(controls)
        controls.addView(after, LayoutParams(side, side))
        val clp = LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(if (wide || small) 0f else 8f)
        }
        col.addView(controls, clp)

        val extras = LinearLayout(activity).apply {
            setPadding(dp(6f), dp(if (wide || small) 6f else 16f), dp(6f), 0)
        }
        sleep = extra(activity.getString(R.string.menu_sleep), small).apply {
            setOnClickListener { actions.sleep() }
        }
        list = extra(activity.getString(R.string.all_episodes), small).apply {
            setOnClickListener { shown?.let { actions.episodes(it.name) } }
        }
        val l = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { rightMargin = dp(6f) }
        val r = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { leftMargin = dp(6f) }
        extras.addView(sleep, l)
        extras.addView(list, r)

        order = LinearLayout(activity).apply {
            setPadding(dp(6f), dp(if (wide || small) 6f else 16f), dp(6f), 0)
            visibility = GONE
        }
        shuffle = extra("", small).apply { setOnClickListener { actions.shuffle() } }
        repeat = extra("", small).apply { setOnClickListener { actions.repeat() } }
        val ol = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { rightMargin = dp(6f) }
        val or = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { leftMargin = dp(6f) }
        order.addView(shuffle, ol)
        order.addView(repeat, or)
        col.addView(order)

        layersRow = LinearLayout(activity).apply {
            setPadding(dp(6f), dp(if (wide || small) 6f else 12f), dp(6f), 0)
            visibility = GONE
        }
        layersPill = extra(activity.getString(R.string.layers_title), small).apply {
            setOnClickListener { actions.layers() }
        }
        stemsPill = extra(activity.getString(R.string.stems_title), small).apply {
            setOnClickListener { actions.stems() }
        }
        val ll = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { rightMargin = dp(6f) }
        val lr = LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f).apply { leftMargin = dp(6f) }
        layersRow.addView(layersPill, ll)
        layersRow.addView(stemsPill, lr)
        col.addView(layersRow)

        col.addView(extras)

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

    private fun space(row: LinearLayout) {
        row.addView(TextView(activity), LayoutParams(0, 1, 1f))
    }

    /** A round arrow with the number of seconds in it. */
    private fun jumpButton(icon: Int, label: Int, seconds: Int): FrameLayout {
        val box = FrameLayout(activity)
        val b = Ui.icon(activity, icon, activity.getString(label), 56, Color.WHITE).apply {
            setPadding(dp(4f), dp(4f), dp(4f), dp(4f))
        }
        box.addView(b, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        val n = Ui.strong(activity, seconds.toString(), 11f, Color.WHITE).apply {
            setPadding(0, dp(4f), 0, 0)
            importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        box.addView(n, FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER))
        return box
    }

    private fun extra(label: String, small: Boolean): TextView =
        Ui.strong(activity, label, 13f, Color.WHITE).apply {
            gravity = Gravity.CENTER
            maxLines = 2
            minHeight = dp(if (small) 44f else 52f)
            setPadding(dp(8f), dp(8f), dp(8f), dp(8f))
            background = Ui.ripple(Ui.rounded(activity, 0x24FFFFFF, 18f), Ui.rounded(activity, Color.WHITE, 18f))
            isClickable = true
            isFocusable = true
        }

    private fun paint(tint: Int) {
        if (tint == colorShown) return
        colorShown = tint
        background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(tint, tint, Ui.NIGHT))
    }

    fun color(): Int = colorShown

    private fun times(at: Double) {
        set(position, Ui.fmt(at))
        set(left, "-${Ui.fmt(max(0.0, length - at))}")
    }

    /** The words and buttons of a podcast, of the score or of songs. */
    private fun kindOf(score: Boolean, music: Boolean) {
        val c = context
        val plain = score || music
        set(kind, c.getString(if (music) R.string.tab_music else if (score) R.string.tab_score else R.string.podcast))
        back.visibility = if (plain) GONE else VISIBLE
        forward.visibility = if (plain) GONE else VISIBLE
        order.visibility = if (music) VISIBLE else GONE
        before.contentDescription = c.getString(
            if (music) R.string.act_prev_song else if (score) R.string.act_prev_piece else R.string.act_prev_episode
        )
        after.contentDescription = c.getString(
            if (music) R.string.act_next_song else if (score) R.string.act_next_piece else R.string.act_next_episode
        )
        bar.contentDescription = c.getString(if (plain) R.string.act_seek_piece else R.string.act_seek)
        set(list, c.getString(if (music) R.string.show_list else if (score) R.string.score_all_pieces else R.string.all_episodes))
    }

    /** Shows the podcast, score group or queue of songs that the radio service is playing. */
    private fun previewAdjacent(dir: Int) {
        val st = shown ?: return
        if (st.songs.isEmpty() || lastIndex < 0) return
        val nextIdx = when {
            dir > 0 && lastIndex + 1 < st.songs.size -> lastIndex + 1
            dir > 0 && lastRepeat == Episodes.REPEAT_ALL -> 0
            dir < 0 && lastIndex > 0 -> lastIndex - 1
            dir < 0 && lastRepeat == Episodes.REPEAT_ALL -> st.songs.lastIndex
            else -> return
        }
        pendingIndex = nextIdx
        pendingUntilMs = System.currentTimeMillis() + 400L
        val art = st.coverOf(nextIdx)
        if (art !== coverShown) {
            coverShown = art
            cover.setImageBitmap(Logos.get(art, 256))
            cover.contentDescription = Ui.nameOf(context, art)
            paint(Logos.color(art).tint)
        }
        val t = st.songs[nextIdx]
        val score = st.score != null
        val music = st.music
        when {
            music -> {
                set(name, t.title)
                set(title, t.artist)
            }
            score -> {
                set(name, t.title)
                set(title, "${t.artist} • ${Ui.nameOf(context, st)}")
            }
            else -> {
                set(name, st.name)
                set(title, Ui.episodeName(context, st, nextIdx))
            }
        }
    }

    fun show(podcast: Library.Station, radio: RadioService) {
        val curIdx = radio.episodeIndex()
        if (pendingIndex >= 0) {
            if (curIdx == pendingIndex || System.currentTimeMillis() >= pendingUntilMs) {
                pendingIndex = -1
            } else {
                return
            }
        }
        lastIndex = curIdx
        lastRepeat = radio.repeatMode()
        val score = podcast.score != null
        val music = podcast.music
        if (podcast !== shown) {
            shown = podcast
            coverShown = null
            kindOf(score, music)
            if (!score && !music) set(name, podcast.name)
        }
        val art = podcast.coverOf(radio.episodeIndex())
        if (art !== coverShown) {
            coverShown = art
            cover.setImageBitmap(Logos.get(art, 256))
            cover.contentDescription = Ui.nameOf(context, art)
            paint(Logos.color(art).tint)
        }
        if (score || music) set(name, radio.title)
        if (music) {
            val c = context
            val mixed = Music.isShuffled(podcast.name)
            val how = radio.repeatMode()
            set(shuffle, c.getString(if (mixed) R.string.shuffle_on else R.string.shuffle_off))
            shuffle.isSelected = mixed
            shuffle.setTextColor(if (mixed) Ui.SUN else Color.WHITE)
            set(
                repeat,
                c.getString(
                    when (how) {
                        Episodes.REPEAT_ONE -> R.string.repeat_one
                        Episodes.REPEAT_ALL -> R.string.repeat_all
                        else -> R.string.repeat_off
                    }
                )
            )
            repeat.isSelected = how != Episodes.REPEAT_OFF
            repeat.setTextColor(if (how != Episodes.REPEAT_OFF) Ui.SUN else Color.WHITE)
        }
        val playing = radio.state == RadioService.PLAYING
        if (lastPlaying == null || lastPlaying != playing) {
            lastPlaying = playing
            toggle.setImageResource(if (playing) R.drawable.ic_pause else R.drawable.ic_play)
            toggle.contentDescription = context.getString(if (playing) R.string.act_pause else R.string.act_resume)
        }
        val i = radio.episodeIndex()
        val failed = radio.title == context.getString(if (score || music) R.string.piece_error else R.string.episode_error)
        val named = !score && !music && i >= 0 && podcast.songs[i].title.isNotEmpty()
        val place = if (score || music) "" else context.getString(R.string.episode_of, i + 1, podcast.songs.size)
        if (!score && !music) set(kind, if (named) place else context.getString(R.string.podcast))
        if (music) set(kind, Ui.nameOf(context, podcast))
        val mix = radio.currentScoreMix()
        val hasLayers = score && mix != null && mix.clips.isNotEmpty()
        layersBtn.visibility = if (hasLayers) VISIBLE else INVISIBLE
        layersRow.visibility = if (hasLayers) VISIBLE else GONE
        if (hasLayers) {
            val soloSet = radio.soloStems()
            val mutedCount = radio.mutedStems().size
            val filtered = soloSet.isNotEmpty() || mutedCount > 0
            val layerCount = mix.layers().size
            val stemCount = mix.stemInfos().size
            layersBtn.setColorFilter(if (filtered) Ui.SUN else Color.WHITE)
            layersPill.setTextColor(if (filtered) Ui.SUN else Color.WHITE)
            val label = when {
                soloSet.size == 1 -> {
                    val key = soloSet.first()
                    val nameOfSolo = mix.layers().firstOrNull { it.key == key }?.label ?: key
                    context.getString(R.string.layers_solo_badge, nameOfSolo)
                }
                soloSet.size > 1 -> context.getString(R.string.layers_selected_count, soloSet.size)
                mutedCount > 0 -> context.getString(R.string.layers_muted_count, mutedCount)
                else -> context.getString(R.string.layers_button, layerCount)
            }
            set(layersPill, label)
            set(stemsPill, context.getString(R.string.stems_button, stemCount))
        }
        val mixTotal = radio.mixTotal()
        val mixing = mixTotal > 0
        coverScrim.visibility = if (mixing) VISIBLE else GONE
        coverSpinner.visibility = if (mixing) VISIBLE else GONE
        val subtitle = when {
            mixing -> context.getString(R.string.mixing_stems, radio.mixDone(), mixTotal)
            music -> radio.artist
            score -> "${radio.artist} • ${Ui.nameOf(context, podcast)}"
            failed || named -> radio.title
            else -> place
        }
        set(title, subtitle)
        length = radio.duration()
        if (!dragging) {
            val at = radio.position()
            bar.progress = if (length > 0) (1000.0 * at / length).roundToInt() else 0
            times(at)
        }
        set(next, if (radio.nextText.isEmpty()) "" else context.getString(R.string.up_next, radio.nextText))
        val rest = radio.sleepAt - System.currentTimeMillis()
        set(
            sleep,
            if (rest > 0) context.getString(R.string.sleep_active, ((rest + 59_999L) / 60_000L).toInt())
            else context.getString(R.string.menu_sleep)
        )
    }
}
