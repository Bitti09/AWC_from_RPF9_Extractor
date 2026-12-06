package org.awctool.radio

import android.content.Context
import android.content.Intent
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.media.AudioManager
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.OnBackPressedCallback
import java.util.Date
import java.util.Locale
import kotlin.math.min

/** The ringing alarm, over the lock screen: a sunrise, the time, what is playing, snooze and stop. */
class AlarmActivity : ComponentActivity() {
    companion object {
        private const val START_GRACE_MS = 3000L // the service may still be starting

        private fun set(t: TextView, s: CharSequence) {
            if (s.toString() != t.text.toString()) t.text = s
        }
    }

    private val handler = Handler(Looper.getMainLooper())
    private lateinit var time: TextView
    private lateinit var date: TextView
    private lateinit var station: TextView
    private lateinit var title: TextView
    private lateinit var snooze: TextView
    private lateinit var stop: TextView
    private lateinit var keep: TextView
    private lateinit var note: TextView
    private lateinit var logo: ImageView
    private var shownLogo: Any? = null // null until the ringing alarm has been shown once
    private var openedAt = 0L

    private val refresh = object : Runnable {
        override fun run() {
            if (update()) handler.postDelayed(this, 500)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setShowWhenLocked(true)
        setTurnScreenOn(true)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        volumeControlStream = AudioManager.STREAM_ALARM
        openedAt = SystemClock.elapsedRealtime()
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (AlarmService.running?.test == true) send(AlarmService.ACTION_DISMISS)
                // a real alarm is only ended with one of its buttons
            }
        })
        build()
    }

    private fun dp(v: Float): Int = Ui.dp(this, v)

    private fun build() {
        val wide = resources.configuration.screenHeightDp < 480
        val low = resources.configuration.screenHeightDp < 700
        val root = FrameLayout(this)
        root.addView(Sunrise(this))

        val all = LinearLayout(this).apply {
            orientation = if (wide) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(
                dp(24f),
                dp(if (wide) 8f else if (low) 20f else 36f),
                dp(24f),
                dp(if (wide) 8f else if (low) 14f else 28f)
            )
        }
        root.addView(all)

        val top = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
        }
        time = Ui.FitText(this, if (wide) 68f else if (low) 76f else 108f, 40f, Color.WHITE)
        top.addView(time, match(0))
        date = Ui.text(this, "", 16f, 0xE6FFFFFF.toInt()).apply {
            gravity = Gravity.CENTER
            setPadding(0, dp(if (low) 4f else 10f), 0, 0)
        }
        top.addView(date)

        val art = FrameLayout(this).apply {
            clipToPadding = false
            setPadding(
                dp(32f),
                dp(if (wide) 6f else if (low) 12f else 24f),
                dp(32f),
                dp(if (wide) 4f else 12f)
            )
        }
        logo = Ui.SquareImage(this, 28f).apply { elevation = dp(14f).toFloat() }
        art.addView(logo, FrameLayout.LayoutParams(dp(220f), ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER))
        top.addView(art, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))

        station = Ui.FitText(this, if (wide || low) 24f else 30f, 18f, Color.WHITE).apply {
            setShadowLayer(dp(8f).toFloat(), 0f, 0f, 0xCC301050.toInt())
        }
        top.addView(station, match(0))
        title = Ui.text(this, "", 15f, Color.WHITE).apply {
            gravity = Gravity.CENTER
            maxLines = 2
            setShadowLayer(dp(6f).toFloat(), 0f, 0f, 0x99301050.toInt())
        }
        top.addView(title)
        all.addView(
            top,
            if (wide) LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f)
            else LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f)
        )

        val bottom = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL
        }
        note = Ui.strong(this, "", 14f, Color.WHITE).apply {
            gravity = Gravity.CENTER
            background = Ui.rounded(this@AlarmActivity, 0xB315122A.toInt(), 16f)
            setPadding(dp(16f), dp(10f), dp(16f), dp(10f))
        }
        bottom.addView(note, match(8))

        snooze = Ui.button(this, "", true).apply {
            textSize = 20f
            minHeight = dp(if (wide) 52f else if (low) 64f else 80f)
            background = Ui.ripple(Ui.rounded(this@AlarmActivity, Color.WHITE, 40f), Ui.rounded(this@AlarmActivity, Color.WHITE, 40f))
            elevation = dp(6f).toFloat()
            setOnClickListener { send(AlarmService.ACTION_SNOOZE) }
        }
        bottom.addView(snooze, match(if (wide) 6 else 14))

        stop = Ui.button(this, getString(R.string.alarm_stop), false).apply {
            textSize = 18f
            minHeight = dp(if (wide) 48f else if (low) 52f else 62f)
            background = Ui.ripple(Ui.rounded(this@AlarmActivity, 0xE615122A.toInt(), 34f), Ui.rounded(this@AlarmActivity, Color.WHITE, 34f))
            setOnClickListener { send(AlarmService.ACTION_DISMISS) }
        }
        bottom.addView(stop, match(if (wide || low) 8 else 12))

        keep = Ui.strong(this, getString(R.string.alarm_keep), 15f, Ui.NIGHT).apply {
            gravity = Gravity.CENTER
            minHeight = dp(48f)
            background = Ui.ripple(null, Ui.rounded(this@AlarmActivity, Color.WHITE, 24f))
            isClickable = true
            isFocusable = true
            setOnClickListener { send(AlarmService.ACTION_KEEP) }
        }
        bottom.addView(keep, match(if (wide || low) 2 else 6))

        all.addView(
            bottom,
            if (wide) LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1f) else match(0)
        )
        Ui.applySystemInsets(root)
        setContentView(root)
    }

    private fun match(topDp: Int): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(topDp.toFloat())
        }

    private fun send(action: String) {
        val s = AlarmService.running
        if (s != null) {
            s.answer(action)
            if (AlarmService.ACTION_KEEP == action) {
                startActivity(
                    Intent(this, MainActivity::class.java)
                        .setFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                )
            }
        }
        finish()
    }

    /** False when the alarm is over and the screen closes. */
    private fun update(): Boolean {
        val s = AlarmService.running
        val now = System.currentTimeMillis()
        set(time, DateFormat.format(if (DateFormat.is24HourFormat(this)) "HH:mm" else "h:mm", now))
        set(date, DateFormat.format(DateFormat.getBestDateTimePattern(Locale.getDefault(), "EEEEdMMMM"), Date(now)))
        val al = s?.alarm
        if (s == null || al == null) {
            if (SystemClock.elapsedRealtime() - openedAt > START_GRACE_MS || shownLogo != null) {
                finish()
                return false
            }
            return true
        }
        val st = s.station
        val key: Any = st ?: R.drawable.logo
        if (key != shownLogo) {
            shownLogo = key
            if (st != null) logo.setImageBitmap(Logos.get(st, 256))
            else logo.setImageResource(R.drawable.logo)
        }
        set(station, st?.name ?: getString(if (s.fallback) R.string.alarm_tone else R.string.loading))
        set(title, if (s.artist.isEmpty()) s.title else "${s.artist} – ${s.title}")
        val n = when {
            s.fallback -> getString(R.string.alarm_fallback)
            s.test -> getString(R.string.alarm_testing)
            else -> ""
        }
        set(note, n)
        note.visibility = if (n.isEmpty()) View.GONE else View.VISIBLE
        set(snooze, getString(R.string.alarm_snooze, al.snoozeMin))
        snooze.visibility = if (s.test) View.GONE else View.VISIBLE
        set(stop, getString(if (s.test) R.string.alarm_test_end else R.string.alarm_stop))
        keep.visibility = if (st != null && !s.fallback) View.VISIBLE else View.INVISIBLE
        return true
    }

    override fun onStart() {
        super.onStart()
        handler.post(refresh)
    }

    override fun onStop() {
        handler.removeCallbacks(refresh)
        super.onStop()
    }

    /** The sky of the app's icon with the sun coming up behind the buttons, striped like in the icon. */
    internal class Sunrise(c: Context) : View(c) {
        private val sky = Paint()
        private val sun = Paint(Paint.ANTI_ALIAS_FLAG)

        override fun onSizeChanged(w: Int, h: Int, ow: Int, oh: Int) {
            sky.shader = LinearGradient(0f, 0f, 0f, h.toFloat(), Ui.SKY, floatArrayOf(0f, 0.34f, 0.6f, 0.8f, 1f), Shader.TileMode.CLAMP)
            sun.shader = LinearGradient(0f, h * 0.69f, 0f, h * 0.95f, 0xFFFFF0B0.toInt(), 0x00FF9A6E, Shader.TileMode.CLAMP)
        }

        override fun onDraw(c: Canvas) {
            val w = width.toFloat()
            val h = height.toFloat()
            c.drawRect(0f, 0f, w, h, sky)
            val r = min(w, h) * 0.46f
            val cy = h * 0.69f + r
            c.save()
            var y = cy - r * 0.62f
            var gap = r * 0.012f
            var i = 0
            while (i < 7 && y < h) {
                c.clipOutRect(0f, y, w, y + gap)
                y += r * 0.11f
                gap += r * 0.009f
                i++
            }
            c.drawCircle(w / 2f, cy, r, sun)
            c.restore()
        }
    }
}
