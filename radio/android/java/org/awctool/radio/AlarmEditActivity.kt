package org.awctool.radio

import android.Manifest
import android.app.AlertDialog
import android.app.TimePickerDialog
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Build
import android.os.Bundle
import android.text.TextUtils
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import org.json.JSONException
import org.json.JSONObject
import java.util.TimeZone
import kotlin.math.min

/** Create or change one alarm: time, days, station, how loud, how gently, how long to snooze; try it out. */
class AlarmEditActivity : ComponentActivity() {
    companion object {
        private const val EXTRA_ID = "id"
        private const val EXTRA_STATION = "station"
        private const val STATE = "alarm"
        private val FADES = intArrayOf(0, 15, 30, 60, 180)
        private val SNOOZES = intArrayOf(5, 9, 10, 15, 20, 30)

        /** id 0 = a new alarm, optionally already set to a station. */
        fun open(from: Context, id: Int, station: String?) {
            from.startActivity(
                Intent(from, AlarmEditActivity::class.java)
                    .putExtra(EXTRA_ID, id)
                    .putExtra(EXTRA_STATION, station)
            )
        }
    }

    private lateinit var alarm: Alarm
    private var time: TextView? = null
    private lateinit var countdown: TextView
    private lateinit var daySummary: TextView
    private lateinit var stationName: TextView
    private lateinit var fadeValue: TextView
    private lateinit var snoozeValue: TextView
    private lateinit var stationLogoBox: LinearLayout
    private val dayChips = ArrayList<TextView>()

    private val requestNotifications = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        var restored: Alarm? = null
        try {
            val raw = savedInstanceState?.getString(STATE)
            if (raw != null) restored = Alarm.fromJson(JSONObject(raw))
        } catch (e: Exception) {
            AppLog.e("restoring the editor", e)
        }
        if (restored == null) {
            val id = intent.getIntExtra(EXTRA_ID, 0)
            restored = if (id == 0) null else Alarms.get(this, id)
        }
        val fresh = restored == null
        alarm = restored ?: Alarm().apply {
            intent.getStringExtra(EXTRA_STATION)?.let { station = it }
        }
        build()
        if (fresh && savedInstanceState == null) pickTime() // a new alarm starts with the one thing it needs
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        try {
            outState.putString(STATE, alarm.toJson().toString())
        } catch (e: JSONException) {
            AppLog.e("keeping the editor", e)
        }
    }

    private fun dp(v: Float): Int = Ui.dp(this, v)

    private fun row(topDp: Int): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(topDp.toFloat())
        }

    private fun build() {
        dayChips.clear()
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Ui.NIGHT)
        }

        val head = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(8f), dp(10f), dp(16f), dp(4f))
        }
        val back = Ui.icon(this, R.drawable.ic_back, getString(R.string.act_close), 48, Ui.TEXT).apply {
            setOnClickListener { finish() }
        }
        head.addView(back, LinearLayout.LayoutParams(dp(48f), dp(48f)))
        val title = Ui.display(this, getString(if (alarm.id == 0) R.string.alarm_new else R.string.alarm_edit), 28f, Ui.TEXT).apply {
            includeFontPadding = true
            setPadding(dp(8f), 0, 0, 0)
        }
        head.addView(title)
        root.addView(head)

        val scroll = ScrollView(this).apply { isVerticalScrollBarEnabled = false }
        val box = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16f), 0, dp(16f), dp(16f))
        }
        scroll.addView(box)
        root.addView(scroll, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))

        val low = resources.configuration.screenHeightDp < 640
        val timeView = Ui.FitText(this, if (low) 72f else 104f, 40f, Ui.TEXT).apply {
            setPadding(dp(12f), dp(if (low) 4f else 18f), dp(12f), dp(if (low) 4f else 14f))
            background = Ui.ripple(null, Ui.rounded(this@AlarmEditActivity, Color.WHITE, 28f))
            isClickable = true
            isFocusable = true
            setOnClickListener { pickTime() }
        }
        time = timeView
        box.addView(timeView, row(0))

        countdown = Ui.text(this, "", 14f, Ui.SUN).apply { gravity = Gravity.CENTER }
        box.addView(countdown, row(0))

        val days = LinearLayout(this)
        val letters = resources.getStringArray(R.array.days_short)
        val full = resources.getStringArray(R.array.days_long)
        val chipDp = min(42, (resources.configuration.screenWidthDp - 32) / 7 - 4)
        for (i in 0 until 7) {
            val bit = 1 shl i
            val chip = Ui.strong(this, letters[i], 13f, Ui.TEXT).apply {
                gravity = Gravity.CENTER
                contentDescription = full[i]
                isClickable = true
                isFocusable = true
                setOnClickListener {
                    alarm.days = alarm.days xor bit
                    update()
                }
            }
            dayChips.add(chip)
            val cell = LinearLayout(this).apply {
                gravity = Gravity.CENTER
                addView(chip, LinearLayout.LayoutParams(dp(chipDp.toFloat()), dp(chipDp.toFloat())))
            }
            days.addView(cell, LinearLayout.LayoutParams(0, dp(48f), 1f))
        }
        box.addView(days, row(if (low) 8 else 20))

        daySummary = Ui.text(this, "", 13f, Ui.MUTED).apply { gravity = Gravity.CENTER }
        box.addView(daySummary, row(4))

        val group = group()
        val st = line(group, getString(R.string.alarm_station)) { pickStation() }
        stationLogoBox = LinearLayout(this)
        stationName = Ui.oneLine(Ui.strong(this, "", 15f, Ui.SUN)).apply { gravity = Gravity.END }
        st.addView(stationName, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        st.addView(stationLogoBox)

        val vol = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(18f), dp(14f), dp(18f), dp(10f))
            addView(Ui.text(this@AlarmEditActivity, getString(R.string.alarm_volume), 15f, Ui.TEXT))
        }
        val seek = SeekBar(this).apply {
            max = 90
            progress = alarm.volume - 10
            progressTintList = ColorStateList.valueOf(Ui.SUN)
            thumbTintList = ColorStateList.valueOf(Ui.SUN)
            progressBackgroundTintList = ColorStateList.valueOf(Ui.MUTED)
            contentDescription = getString(R.string.alarm_volume)
            setPadding(dp(12f), dp(10f), dp(12f), dp(10f))
            setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                override fun onProgressChanged(s: SeekBar, p: Int, user: Boolean) {
                    alarm.volume = p + 10
                }
                override fun onStartTrackingTouch(s: SeekBar) {}
                override fun onStopTrackingTouch(s: SeekBar) {}
            })
        }
        vol.addView(seek, row(4))
        group.addView(vol)

        val fade = line(group, getString(R.string.alarm_fade)) { pickFade() }
        fadeValue = value(fade)
        val snooze = line(group, getString(R.string.alarm_snooze_length)) { pickSnooze() }
        snoozeValue = value(snooze)
        val vibrate = Ui.toggle(this, alarm.vibrate).apply {
            setOnCheckedChangeListener { _, on -> alarm.vibrate = on }
            contentDescription = getString(R.string.alarm_vibrate)
        }
        val vib = line(group, getString(R.string.alarm_vibrate)) { vibrate.toggle() }
        vib.addView(View(this), LinearLayout.LayoutParams(0, 1, 1f))
        vib.addView(vibrate)
        box.addView(group, row(20))

        val net = Ui.text(this, getString(R.string.alarm_safety), 13f, Ui.MUTED).apply {
            setLineSpacing(0f, 1.15f)
            setPadding(dp(8f), 0, dp(8f), 0)
        }
        box.addView(net, row(14))

        if (alarm.id != 0) {
            val delete = Ui.strong(this, getString(R.string.alarm_delete), 15f, 0xFFFF9C9C.toInt()).apply {
                gravity = Gravity.CENTER
                minHeight = dp(48f)
                background = Ui.ripple(null, Ui.rounded(this@AlarmEditActivity, Color.WHITE, 24f))
                isClickable = true
                isFocusable = true
                setOnClickListener { confirmDelete() }
            }
            box.addView(delete, row(10))
        }

        val buttons = LinearLayout(this).apply { setPadding(dp(16f), dp(10f), dp(16f), dp(14f)) }
        val test = Ui.button(this, getString(R.string.alarm_test), false).apply {
            setOnClickListener {
                AlarmReceiver.ring(this@AlarmEditActivity, alarm, true)
                startActivity(Intent(this@AlarmEditActivity, AlarmActivity::class.java))
            }
        }
        val save = Ui.button(this, getString(R.string.alarm_save), true).apply {
            setOnClickListener { save() }
        }
        for (b in arrayOf(test, save)) {
            b.setPadding(dp(8f), dp(12f), dp(8f), dp(12f))
            b.maxLines = 1
            b.ellipsize = TextUtils.TruncateAt.END
        }
        val l = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = dp(10f) }
        buttons.addView(test, l)
        buttons.addView(save, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1.4f))
        root.addView(buttons)
        Ui.applySystemInsets(root)
        setContentView(root)
        update()
    }

    private fun group(): LinearLayout = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        background = Ui.rounded(this@AlarmEditActivity, Ui.SURFACE, 24f)
        setPadding(0, dp(6f), 0, dp(6f))
        Ui.clip(this, 24f)
    }

    /** A setting: its name on the left, its value to be added on the right. */
    private fun line(group: LinearLayout, name: String, tap: () -> Unit): LinearLayout {
        val r = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(58f)
            setPadding(dp(18f), dp(6f), dp(18f), dp(6f))
            background = Ui.ripple(null, ColorDrawable(Color.WHITE))
            isClickable = true
            isFocusable = true
            setOnClickListener { tap() }
        }
        val n = Ui.text(this, name, 15f, Ui.TEXT).apply { setPadding(0, 0, dp(16f), 0) }
        r.addView(n)
        group.addView(r)
        return r
    }

    private fun value(line: LinearLayout): TextView {
        val v = Ui.strong(this, "", 15f, Ui.SUN).apply { gravity = Gravity.END }
        line.addView(v, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        return v
    }

    private fun fadeText(sec: Int): String = when {
        sec == 0 -> getString(R.string.fade_off)
        sec < 60 -> getString(R.string.fade_seconds, sec)
        else -> getString(R.string.fade_minutes, sec / 60)
    }

    private fun update() {
        val clockStr = Ui.clock(alarm.hour, alarm.minute)
        time?.text = clockStr
        time?.contentDescription = getString(R.string.alarm_time, clockStr)
        val now = System.currentTimeMillis()
        countdown.text = getString(
            R.string.alarm_next,
            Ui.until(this, Alarm.nextRing(alarm.hour, alarm.minute, alarm.days, now, TimeZone.getDefault()), now)
        )
        for (i in dayChips.indices) {
            val on = (alarm.days and (1 shl i)) != 0
            dayChips[i].apply {
                setTextColor(if (on) Ui.NIGHT else Ui.TEXT)
                isSelected = on
                background = Ui.ripple(Ui.circle(if (on) Ui.SUN else Ui.SURFACE), Ui.circle(Color.WHITE))
            }
        }
        daySummary.text = Ui.days(this, alarm.days)
        val list = PackStore.get(this).stations
        val i = Catalog.indexOf(list, alarm.station)
        stationName.text = when {
            alarm.station.isEmpty() -> getString(R.string.station_last)
            i < 0 -> getString(R.string.station_missing, alarm.station)
            else -> alarm.station
        }
        stationLogoBox.removeAllViews()
        if (i >= 0) {
            val logo = Ui.logo(this, Logos.get(list[i], 128), 8f)
            val lp = LinearLayout.LayoutParams(dp(36f), dp(36f)).apply { leftMargin = dp(12f) }
            stationLogoBox.addView(logo, lp)
        }
        fadeValue.text = fadeText(alarm.fadeSec)
        snoozeValue.text = getString(R.string.sleep_minutes, alarm.snoozeMin)
    }

    private fun pickTime() {
        TimePickerDialog(
            this,
            R.style.AppDialog,
            { _, h, m ->
                alarm.hour = h
                alarm.minute = m
                update()
            },
            alarm.hour,
            alarm.minute,
            DateFormat.is24HourFormat(this)
        ).show()
    }

    private fun pickStation() {
        Ui.stationSheet(
            this,
            getString(R.string.alarm_station),
            PackStore.get(this).stations,
            alarm.station,
            getString(R.string.station_last)
        ) { name ->
            alarm.station = name
            update()
        }
    }

    private fun pickFade() {
        val out = FADES.map { f ->
            Ui.Choice(fadeText(f), null, f == alarm.fadeSec) {
                alarm.fadeSec = f
                update()
            }
        }
        Ui.sheet(this, getString(R.string.alarm_fade), out)
    }

    private fun pickSnooze() {
        val out = SNOOZES.map { m ->
            Ui.Choice(getString(R.string.sleep_minutes, m), null, m == alarm.snoozeMin) {
                alarm.snoozeMin = m
                update()
            }
        }
        Ui.sheet(this, getString(R.string.alarm_snooze_length), out)
    }

    private fun save() {
        alarm.enabled = true
        val saved = Alarms.save(this, alarm)
        Toast.makeText(
            this,
            getString(R.string.alarm_next, Ui.until(this, saved.nextAt, System.currentTimeMillis())),
            Toast.LENGTH_LONG
        ).show()
        alarm = saved
        if (Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            requestNotifications.launch(Manifest.permission.POST_NOTIFICATIONS)
        } else {
            finish()
        }
    }

    private fun confirmDelete() {
        AlertDialog.Builder(this, R.style.AppDialog)
            .setMessage(getString(R.string.alarm_delete_ask, Ui.clock(alarm.hour, alarm.minute)))
            .setNegativeButton(android.R.string.cancel, null)
            .setPositiveButton(R.string.alarm_delete) { _, _ ->
                Alarms.delete(this, alarm.id)
                finish()
            }
            .show()
    }

    override fun onResume() {
        super.onResume()
        if (time != null) update()
    }
}
