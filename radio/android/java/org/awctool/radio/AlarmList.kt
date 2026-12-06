package org.awctool.radio

import android.Manifest
import android.app.Activity
import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast

/** Alarms tab: next-ring countdown, alarm cards with switches, and Android 12–17 permission banners. */
internal class AlarmList(private val activity: Activity) : ScrollView(activity) {

    companion object {
        const val REQ_NOTIFICATIONS = 7

        @JvmStatic
        fun notificationsAllowed(c: Context): Boolean =
            (c.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).areNotificationsEnabled()

        @JvmStatic
        fun askForNotifications(a: Activity) {
            if (Build.VERSION.SDK_INT >= 33 &&
                a.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
            ) {
                a.requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIFICATIONS)
            }
        }
    }

    private val box: LinearLayout
    private var countdown: TextView? = null

    init {
        isVerticalScrollBarEnabled = false
        isFillViewport = true
        box = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16f), dp(4f), dp(16f), dp(24f))
        }
        addView(box)
        refresh()
    }

    private fun dp(v: Float): Int = Ui.dp(activity, v)

    private fun row(topDp: Int): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(topDp.toFloat())
        }

    fun refresh() {
        box.removeAllViews()
        countdown = null
        val alarms = Alarms.list(activity)
        if (alarms.isNotEmpty()) warnings(box)
        if (alarms.isEmpty()) {
            box.gravity = Gravity.CENTER
            val bell = ImageView(activity).apply {
                setImageResource(R.drawable.ic_alarm)
                setColorFilter(Ui.SUN)
            }
            box.addView(bell, LinearLayout.LayoutParams(dp(72f), dp(72f)))
            val head = Ui.display(activity, activity.getString(R.string.alarm_empty_title), 28f, Ui.TEXT).apply {
                includeFontPadding = true
                gravity = Gravity.CENTER
            }
            box.addView(head, row(20))
            val hint = Ui.text(activity, activity.getString(R.string.alarm_empty_hint), 15f, Ui.MUTED).apply {
                gravity = Gravity.CENTER
                setLineSpacing(0f, 1.15f)
                setPadding(dp(16f), 0, dp(16f), 0)
            }
            box.addView(hint, row(8))
            val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
                topMargin = dp(28f)
            }
            box.addView(add(), lp)
            return
        }
        box.gravity = Gravity.TOP
        countdown = Ui.text(activity, "", 15f, Ui.MUTED).apply {
            setPadding(dp(8f), 0, 0, 0)
        }
        box.addView(countdown, row(4))
        for (a in alarms) box.addView(card(a), row(12))
        box.addView(add(), row(20))
        tick()
    }

    fun tick() {
        val cd = countdown ?: return
        val at = Alarms.nextAt(activity)
        val s = if (at == 0L) activity.getString(R.string.alarm_all_off)
        else activity.getString(R.string.alarm_next, Ui.until(activity, at, System.currentTimeMillis()))
        if (s != cd.text.toString()) cd.text = s
    }

    private fun add(): View = Ui.button(activity, activity.getString(R.string.alarm_new), true).apply {
        setOnClickListener { AlarmEditActivity.open(activity, 0, null) }
    }

    private fun card(a: Alarm): View {
        val card = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(20f), dp(16f), dp(14f), dp(16f))
            background = Ui.ripple(Ui.rounded(activity, Ui.SURFACE, 24f), Ui.rounded(activity, Color.WHITE, 24f))
            isClickable = true
            isFocusable = true
            setOnClickListener { AlarmEditActivity.open(activity, a.id, null) }
        }
        val col = LinearLayout(activity).apply { orientation = LinearLayout.VERTICAL }
        col.addView(Ui.display(activity, Ui.clock(a.hour, a.minute), 54f, Ui.TEXT))
        val days = if (a.snoozeAt != 0L) activity.getString(R.string.alarm_snoozing, Alarms.time(activity, a.snoozeAt))
        else Ui.days(activity, a.days)
        col.addView(Ui.text(activity, days, 14f, if (a.snoozeAt != 0L) Ui.SUN else Ui.MUTED), row(6))

        val st = LinearLayout(activity).apply { gravity = Gravity.CENTER_VERTICAL }
        val s = station(a.station)
        if (s != null) {
            val lp = LinearLayout.LayoutParams(dp(28f), dp(28f)).apply { rightMargin = dp(10f) }
            st.addView(Ui.logo(activity, Logos.get(s, 128), 7f), lp)
        }
        val name = a.station.ifEmpty { activity.getString(R.string.station_last) }
        val gone = a.station.isNotEmpty() && s == null
        st.addView(
            Ui.oneLine(
                Ui.strong(
                    activity,
                    if (gone) activity.getString(R.string.station_missing, name) else name,
                    14f,
                    if (gone) Ui.WARN else Ui.TEXT
                )
            )
        )
        col.addView(st, row(10))
        card.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))

        val on = Ui.toggle(activity, a.enabled || a.snoozeAt != 0L).apply {
            contentDescription = activity.getString(R.string.alarm_switch, Ui.clock(a.hour, a.minute))
            minimumHeight = dp(48f)
            setOnCheckedChangeListener { _, checked ->
                val now = Alarms.get(activity, a.id) ?: return@setOnCheckedChangeListener
                now.enabled = checked
                Alarms.save(activity, now)
                if (checked) {
                    Toast.makeText(
                        activity,
                        activity.getString(R.string.alarm_next, Ui.until(activity, now.nextAt, System.currentTimeMillis())),
                        Toast.LENGTH_SHORT
                    ).show()
                    askForNotifications(activity)
                }
                post(::refresh)
            }
        }
        card.addView(on)
        col.alpha = if (a.enabled || a.snoozeAt != 0L) 1f else 0.45f
        return card
    }

    private fun station(name: String): Library.Station? {
        val list = PackStore.get(activity).stations
        val i = Catalog.indexOf(list, name)
        return if (i < 0) null else list[i]
    }

    private fun warnings(into: LinearLayout) {
        if (!notificationsAllowed(activity)) {
            into.addView(warning(R.string.warn_notifications) {
                open(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, activity.packageName))
            }, row(4))
        }
        if (!Alarms.exactAllowed(activity) && Build.VERSION.SDK_INT >= 31) {
            into.addView(warning(R.string.warn_exact) { open(appSettings(Settings.ACTION_REQUEST_SCHEDULE_EXACT_ALARM)) }, row(8))
        }
        if (Build.VERSION.SDK_INT >= 34 &&
            !(activity.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).canUseFullScreenIntent()
        ) {
            into.addView(
                warning(R.string.warn_fullscreen) { open(appSettings(Settings.ACTION_MANAGE_APP_USE_FULL_SCREEN_INTENT)) },
                row(8)
            )
        }
    }

    private fun appSettings(action: String): Intent = Intent(action, Uri.parse("package:${activity.packageName}"))

    private fun open(i: Intent) {
        try {
            activity.startActivity(i)
        } catch (e: RuntimeException) {
            AppLog.e("settings", e)
            Toast.makeText(activity, R.string.battery_failed, Toast.LENGTH_LONG).show()
        }
    }

    private fun warning(textRes: Int, allow: () -> Unit): View {
        val w = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(18f), dp(14f), dp(18f), dp(12f))
            background = Ui.rounded(activity, 0x1FFFC46B, 18f).apply { setStroke(dp(1f), Ui.WARN) }
        }
        w.addView(Ui.text(activity, activity.getString(textRes), 14f, Ui.TEXT))
        val b = Ui.strong(activity, activity.getString(R.string.warn_allow), 14f, Ui.WARN).apply {
            setPadding(0, dp(10f), dp(16f), dp(4f))
            isClickable = true
            isFocusable = true
            setOnClickListener { allow() }
        }
        w.addView(b)
        return w
    }
}
