package org.awctool.radio

import android.app.Activity
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/** Podcasts tab: show list or episode list with progress bars and heard checkmarks. */
internal class PodcastList(
    private val activity: Activity,
    private val podcasts: List<Library.Station>,
    private val open: Library.Station?,
    actions: Actions
) : ScrollView(activity) {

    interface Actions {
        fun show(podcast: String?)
        fun play(podcast: String, episode: Int)
    }

    private class Row(
        val title: TextView,
        val info: TextView,
        val bar: ProgressBar,
        val mark: ImageView,
        val eq: Ui.EqView
    )

    private val box: LinearLayout
    private val heard = Heard(activity)
    private val rows = ArrayList<Row>()
    private val states = ArrayList<TextView>()

    private var updated = false
    private var lastOn = false
    private var lastPlaying = false
    private var lastStation = ""
    private var lastIndex = -1
    private var lastSec = -1

    init {
        isVerticalScrollBarEnabled = false
        isVerticalFadingEdgeEnabled = true
        setFadingEdgeLength(dp(18f))
        isFillViewport = true
        box = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(14f), dp(2f), dp(14f), dp(20f))
        }
        addView(box)
        when {
            podcasts.isEmpty() -> empty()
            open == null -> for (p in podcasts) box.addView(card(p, actions), row(8))
            else -> episodes(open, actions)
        }
        update(null)
    }

    private fun dp(v: Float): Int = Ui.dp(activity, v)

    private fun row(topDp: Int): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(topDp.toFloat())
        }

    private fun empty() {
        box.gravity = Gravity.CENTER
        val mic = ImageView(activity).apply {
            setImageResource(R.drawable.ic_podcast)
            setColorFilter(Ui.SUN)
        }
        box.addView(mic, LinearLayout.LayoutParams(dp(72f), dp(72f)))
        val head = Ui.display(activity, activity.getString(R.string.podcasts_empty_title), 28f, Ui.TEXT).apply {
            includeFontPadding = true
            gravity = Gravity.CENTER
        }
        box.addView(head, row(20))
        val hint = Ui.text(activity, activity.getString(R.string.podcasts_empty), 15f, Ui.MUTED).apply {
            gravity = Gravity.CENTER
            setLineSpacing(0f, 1.15f)
            setPadding(dp(16f), 0, dp(16f), 0)
        }
        box.addView(hint, row(8))
    }

    private fun minutes(p: Library.Station): Int = (p.songs.sumOf { it.sec } / 60.0).roundToInt()

    private fun card(p: Library.Station, actions: Actions): View {
        val card = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(10f), dp(10f), dp(12f), dp(10f))
            background = Ui.ripple(Ui.rounded(activity, Ui.SURFACE, 22f), Ui.rounded(activity, Color.WHITE, 22f))
            isClickable = true
            isFocusable = true
            contentDescription = p.name
            setOnClickListener { actions.show(p.name) }
        }
        card.addView(Ui.logo(activity, Logos.get(p, 256), 16f), LinearLayout.LayoutParams(dp(84f), dp(84f)))
        val col = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(14f), 0, 0, 0)
        }
        col.addView(Ui.strong(activity, p.name, 17f, Ui.TEXT).apply { maxLines = 2 })
        col.addView(
            Ui.text(activity, activity.getString(R.string.podcast_summary, p.songs.size, minutes(p)), 13f, Ui.MUTED).apply {
                setPadding(0, dp(3f), 0, 0)
            }
        )
        val state = Ui.oneLine(Ui.strong(activity, "", 13f, Logos.color(p).light)).apply {
            setPadding(0, dp(3f), 0, 0)
        }
        col.addView(state)
        states.add(state)
        card.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        return card
    }

    private fun episodes(p: Library.Station, actions: Actions) {
        val back = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(44f)
            background = Ui.ripple(null, ColorDrawable(Color.WHITE))
            isClickable = true
            isFocusable = true
            setOnClickListener { actions.show(null) }
        }
        back.addView(
            ImageView(activity).apply {
                setImageResource(R.drawable.ic_back)
                setColorFilter(Ui.SUN)
            },
            LinearLayout.LayoutParams(dp(22f), dp(22f))
        )
        back.addView(
            Ui.strong(activity, activity.getString(R.string.all_podcasts), 14f, Ui.SUN).apply {
                setPadding(dp(10f), 0, 0, 0)
            }
        )
        box.addView(back, row(0))

        val head = LinearLayout(activity).apply { gravity = Gravity.CENTER_VERTICAL }
        head.addView(Ui.logo(activity, Logos.get(p, 256), 18f), LinearLayout.LayoutParams(dp(104f), dp(104f)))
        val col = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16f), 0, 0, 0)
        }
        col.addView(Ui.display(activity, p.name, 26f, Ui.TEXT).apply { includeFontPadding = true; maxLines = 3 })
        col.addView(Ui.text(activity, activity.getString(R.string.podcast_summary, p.songs.size, minutes(p)), 13f, Ui.MUTED))
        head.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        box.addView(head, row(4))

        for (i in p.songs.indices) box.addView(episode(p, i, actions), row(if (i == 0) 16 else 8))
    }

    private fun episode(p: Library.Station, i: Int, actions: Actions): View {
        val card = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(12f), dp(10f), dp(14f), dp(10f))
            minimumHeight = dp(64f)
            background = Ui.ripple(Ui.rounded(activity, Ui.SURFACE, 18f), Ui.rounded(activity, Color.WHITE, 18f))
            isClickable = true
            isFocusable = true
            setOnClickListener { actions.play(p.name, i) }
        }
        val button = FrameLayout(activity).apply { background = Ui.circle(Ui.RAISED) }
        val mark = ImageView(activity)
        val eq = Ui.EqView(activity, Logos.color(p).light)
        button.addView(mark, FrameLayout.LayoutParams(dp(22f), dp(22f), Gravity.CENTER))
        button.addView(eq, FrameLayout.LayoutParams(dp(16f), dp(14f), Gravity.CENTER))
        card.addView(button, LinearLayout.LayoutParams(dp(42f), dp(42f)))

        val col = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(14f), 0, 0, 0)
        }
        val title = Ui.oneLine(Ui.strong(activity, Ui.episodeName(activity, p, i), 16f, Ui.TEXT))
        val info = Ui.oneLine(Ui.text(activity, "", 13f, Ui.MUTED)).apply { setPadding(0, dp(2f), 0, 0) }
        val bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 1000
            progressDrawable = Ui.progressLine(activity, 0x33FFFFFF, Logos.color(p).light)
        }
        col.addView(title)
        col.addView(info)
        col.addView(bar, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(4f)).apply { topMargin = dp(7f) })
        card.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        rows.add(Row(title, info, bar, mark, eq))
        return card
    }

    private fun set(t: TextView, s: String) {
        if (s != t.text.toString()) t.text = s
    }

    fun update(radio: RadioService?) {
        val on = radio != null && radio.state != RadioService.STOPPED && radio.isPodcast()
        val station = if (on) radio.stationName else ""
        val idx = if (on) radio.episodeIndex() else -1
        val playingNow = on && radio.state == RadioService.PLAYING
        val sec = if (on) radio.position().toInt() else -1
        if (updated && on == lastOn && playingNow == lastPlaying && idx == lastIndex && sec == lastSec && station == lastStation) {
            return
        }
        updated = true
        lastOn = on
        lastPlaying = playingNow
        lastStation = station
        lastIndex = idx
        lastSec = sec
        val curOpen = open
        if (curOpen == null) {
            for (i in states.indices) {
                if (i >= podcasts.size) break
                val p = podcasts[i]
                val text = if (on && radio.stationName == p.name) {
                    activity.getString(R.string.podcast_playing, radio.episodeIndex() + 1)
                } else {
                    val done = p.songs.count { heard.done(it.key) }
                    val go = heard.resumeAt(p)
                    when {
                        done == p.songs.size -> activity.getString(R.string.podcast_all_heard)
                        go >= 0 -> activity.getString(R.string.podcast_continue, go + 1)
                        else -> ""
                    }
                }
                set(states[i], text)
                states[i].visibility = if (text.isEmpty()) GONE else VISIBLE
            }
            return
        }
        for (i in rows.indices) {
            val r = rows[i]
            val t = curOpen.songs[i]
            val current = on && radio.stationName == curOpen.name && radio.episodeIndex() == i
            val playing = current && radio.state == RadioService.PLAYING
            val at = if (current) radio.position() else heard.position(t.key)
            val done = heard.done(t.key) && at <= 0
            val length = Ui.fmt(t.sec)
            val info = when {
                at >= 1 -> activity.getString(R.string.episode_left, Ui.fmt(t.sec - at), length)
                done -> activity.getString(R.string.episode_heard, length)
                else -> length
            }
            set(r.info, if (t.title.isEmpty()) info else "${activity.getString(R.string.episode_n, i + 1)} \u00b7 $info")
            r.bar.visibility = if (at >= 1) VISIBLE else GONE
            r.bar.progress = min(1000.0, 1000.0 * at / max(1.0, t.sec)).toInt()
            r.title.setTextColor(if (current) Logos.color(curOpen).light else if (done) Ui.MUTED else Ui.TEXT)
            r.eq.visibility = if (playing) VISIBLE else GONE
            r.eq.setDancing(playing)
            r.mark.visibility = if (playing) GONE else VISIBLE
            val icon = if (done && !current) R.drawable.ic_check else R.drawable.ic_play
            if (r.mark.tag != icon) {
                r.mark.tag = icon
                r.mark.setImageResource(icon)
                r.mark.setColorFilter(if (icon == R.drawable.ic_check) Ui.SUN else Ui.TEXT)
            }
        }
    }
}
