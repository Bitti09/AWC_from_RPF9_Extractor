package org.awctool.radio

import android.app.AlarmManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.graphics.drawable.Icon
import android.media.AudioAttributes
import android.media.RingtoneManager
import android.net.Uri
import android.os.Build
import android.os.UserManager
import android.text.format.DateFormat
import org.json.JSONArray
import org.json.JSONException
import java.util.Date
import java.util.TimeZone

/**
 * Saved alarms stored in device-protected storage (Direct Boot safe) and scheduled with AlarmManager.
 */
internal object Alarms {
    const val ACTION_FIRE = "org.awctool.radio.ALARM_FIRE"
    const val EXTRA_ID = "alarm"
    const val EXTRA_SNOOZE = "snooze"
    const val CHANNEL_INFO = "alarm_info"
    private const val PREFS = "alarms"
    private const val KEY_LIST = "list"
    private const val KEY_NEXT_ID = "nextId"
    private const val CHANNEL_BACKUP = "alarm_backup"
    private const val NOTIF_SNOOZE = 2000
    private const val NOTIF_MISSED = 3000
    private const val NOTIF_BACKUP = 4000

    private fun prefs(ctx: Context): SharedPreferences =
        ctx.createDeviceProtectedStorageContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    @JvmStatic
    fun unlocked(ctx: Context): Boolean {
        val um = ctx.getSystemService(Context.USER_SERVICE) as? UserManager
        return um == null || um.isUserUnlocked
    }

    @JvmStatic
    @Synchronized
    fun list(ctx: Context): MutableList<Alarm> {
        val out = ArrayList<Alarm>()
        try {
            val arr = JSONArray(prefs(ctx).getString(KEY_LIST, "[]"))
            for (i in 0 until arr.length()) out.add(Alarm.fromJson(arr.getJSONObject(i)))
        } catch (e: Exception) {
            AppLog.e("reading the alarms", e)
        }
        out.sortWith(compareBy<Alarm>({ it.hour }, { it.minute }, { it.id }))
        return out
    }

    @JvmStatic
    fun get(ctx: Context, id: Int): Alarm? = list(ctx).firstOrNull { it.id == id }

    @Synchronized
    private fun write(ctx: Context, all: List<Alarm>) {
        val arr = JSONArray()
        try {
            for (a in all) arr.put(a.toJson())
        } catch (e: JSONException) {
            AppLog.e("saving the alarms", e)
            return
        }
        prefs(ctx).edit().putString(KEY_LIST, arr.toString()).commit()
    }

    @Synchronized
    private fun put(ctx: Context, alarm: Alarm) {
        val all = list(ctx)
        val idx = all.indexOfFirst { it.id == alarm.id }
        if (idx >= 0) all[idx] = alarm else all.add(alarm)
        write(ctx, all)
    }

    @JvmStatic
    @Synchronized
    fun save(ctx: Context, alarm: Alarm): Alarm {
        if (alarm.id == 0) {
            alarm.id = prefs(ctx).getInt(KEY_NEXT_ID, 1)
            prefs(ctx).edit().putInt(KEY_NEXT_ID, alarm.id + 1).commit()
        }
        alarm.arm(System.currentTimeMillis(), TimeZone.getDefault())
        put(ctx, alarm)
        notifications(ctx).cancel(NOTIF_SNOOZE + alarm.id)
        plan(ctx, alarm)
        AppLog.d("alarm ${alarm.id}" + if (alarm.enabled) " set for ${Date(alarm.nextAt)}" else " off")
        return alarm
    }

    @JvmStatic
    @Synchronized
    fun delete(ctx: Context, id: Int) {
        val all = list(ctx)
        for (i in all.indices.reversed()) {
            val a = all[i]
            if (a.id != id) continue
            a.enabled = false
            a.snoozeAt = 0L
            plan(ctx, a)
            all.removeAt(i)
        }
        write(ctx, all)
        notifications(ctx).cancel(NOTIF_SNOOZE + id)
        AppLog.d("alarm $id deleted")
    }

    @JvmStatic
    @Synchronized
    fun fire(ctx: Context, id: Int, snooze: Boolean): Alarm? {
        val a = get(ctx, id) ?: return null
        if (if (snooze) a.snoozeAt == 0L else !a.enabled) return null
        val ringing = a.copy()
        a.fired(snooze, System.currentTimeMillis(), TimeZone.getDefault())
        put(ctx, a)
        plan(ctx, a)
        notifications(ctx).cancel(NOTIF_SNOOZE + id)
        return ringing
    }

    @JvmStatic
    @Synchronized
    fun snooze(ctx: Context, id: Int) {
        val a = get(ctx, id) ?: return
        a.snooze(System.currentTimeMillis())
        put(ctx, a)
        plan(ctx, a)
        AppLog.d("alarm $id snoozes ${a.snoozeMin} min")
        val cancel = Intent(ctx, AlarmReceiver::class.java)
            .setAction(AlarmReceiver.ACTION_CANCEL_SNOOZE)
            .setData(Uri.parse("awc://snooze/$id"))
            .putExtra(EXTRA_ID, id)
        val b = builder(ctx)
            .setSmallIcon(R.drawable.ic_alarm)
            .setContentTitle(ctx.getString(R.string.alarm_snoozing, time(ctx, a.snoozeAt)))
            .setContentIntent(showIntent(ctx))
            .setShowWhen(false)
            .setOngoing(true)
            .addAction(
                Notification.Action.Builder(
                    Icon.createWithResource(ctx, R.drawable.ic_stop),
                    ctx.getString(R.string.alarm_cancel_snooze),
                    PendingIntent.getBroadcast(
                        ctx, 0, cancel, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
                    )
                ).build()
            )
        post(ctx, NOTIF_SNOOZE + id, b.build())
    }

    @JvmStatic
    @Synchronized
    fun cancelSnooze(ctx: Context, id: Int) {
        get(ctx, id)?.let { a ->
            a.snoozeAt = 0L
            put(ctx, a)
            plan(ctx, a)
        }
        notifications(ctx).cancel(NOTIF_SNOOZE + id)
    }

    @JvmStatic
    @Synchronized
    fun replanAll(ctx: Context, why: String) {
        val all = list(ctx)
        val now = System.currentTimeMillis()
        for (a in all) {
            val was = a.upcoming()
            if (a.replan(now, TimeZone.getDefault())) {
                AppLog.d("alarm ${a.id} was missed (${Date(was)})")
                missed(ctx, a, was)
            }
        }
        write(ctx, all)
        for (a in all) plan(ctx, a)
        if (all.isNotEmpty()) AppLog.d("alarms planned again ($why): ${all.size}")
    }

    @JvmStatic
    fun missed(ctx: Context, a: Alarm, whenMs: Long) {
        post(
            ctx,
            NOTIF_MISSED + a.id,
            builder(ctx)
                .setSmallIcon(R.drawable.ic_alarm)
                .setContentTitle(ctx.getString(R.string.alarm_missed))
                .setContentText(time(ctx, whenMs))
                .setAutoCancel(true)
                .setContentIntent(showIntent(ctx))
                .build()
        )
    }

    @JvmStatic
    fun ringByNotification(ctx: Context, a: Alarm) {
        val sound = RingtoneManager.getDefaultUri(RingtoneManager.TYPE_ALARM)
        val asAlarm = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_ALARM).build()
        val ch = NotificationChannel(CHANNEL_BACKUP, ctx.getString(R.string.notif_alarm), NotificationManager.IMPORTANCE_HIGH).apply {
            setSound(sound, asAlarm)
            enableVibration(true)
        }
        notifications(ctx).createNotificationChannel(ch)
        val n = Notification.Builder(ctx, CHANNEL_BACKUP)
            .setSmallIcon(R.drawable.ic_alarm)
            .setContentTitle(ctx.getString(R.string.alarm_ringing_title, Ui.clock(a.hour, a.minute)))
            .setCategory(Notification.CATEGORY_ALARM)
            .setAutoCancel(true)
            .setContentIntent(showIntent(ctx))
            .build()
        n.flags = n.flags or Notification.FLAG_INSISTENT
        post(ctx, NOTIF_BACKUP + a.id, n)
    }

    @JvmStatic
    fun nextAt(ctx: Context): Long =
        list(ctx).map { it.upcoming() }.filter { it != 0L }.minOrNull() ?: 0L

    @JvmStatic
    fun time(ctx: Context, at: Long): String = DateFormat.getTimeFormat(ctx).format(Date(at))

    @JvmStatic
    fun exactAllowed(ctx: Context): Boolean {
        if (Build.VERSION.SDK_INT < 31) return true
        val am = ctx.getSystemService(Context.ALARM_SERVICE) as AlarmManager
        return am.canScheduleExactAlarms()
    }

    private fun showIntent(ctx: Context): PendingIntent {
        val i = Intent(ctx, MainActivity::class.java)
            .setAction(MainActivity.ACTION_SHOW_ALARMS)
            .setFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        return PendingIntent.getActivity(ctx, 1, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    private fun fireIntent(ctx: Context, id: Int, snooze: Boolean): PendingIntent {
        val i = Intent(ctx, AlarmReceiver::class.java)
            .setAction(ACTION_FIRE)
            .setData(Uri.parse("awc://alarm/$id${if (snooze) "/snooze" else ""}"))
            .putExtra(EXTRA_ID, id)
            .putExtra(EXTRA_SNOOZE, snooze)
        return PendingIntent.getBroadcast(ctx, 0, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    private fun plan(ctx: Context, a: Alarm) {
        set(ctx, fireIntent(ctx, a.id, false), if (a.enabled) a.nextAt else 0L)
        set(ctx, fireIntent(ctx, a.id, true), a.snoozeAt)
    }

    private fun set(ctx: Context, operation: PendingIntent, at: Long) {
        val am = ctx.getSystemService(Context.ALARM_SERVICE) as AlarmManager
        if (at == 0L) {
            am.cancel(operation)
            return
        }
        try {
            if (exactAllowed(ctx)) {
                am.setAlarmClock(AlarmManager.AlarmClockInfo(at, showIntent(ctx)), operation)
                return
            }
        } catch (e: SecurityException) {
            AppLog.e("exact alarm refused", e)
        }
        am.setAndAllowWhileIdle(AlarmManager.RTC_WAKEUP, at, operation)
    }

    private fun notifications(ctx: Context): NotificationManager =
        ctx.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager

    private fun builder(ctx: Context): Notification.Builder {
        val ch = NotificationChannel(CHANNEL_INFO, ctx.getString(R.string.notif_alarm_info), NotificationManager.IMPORTANCE_DEFAULT).apply {
            setSound(null, null)
        }
        notifications(ctx).createNotificationChannel(ch)
        return Notification.Builder(ctx, CHANNEL_INFO)
    }

    private fun post(ctx: Context, id: Int, n: Notification) {
        try {
            notifications(ctx).notify(id, n)
        } catch (e: RuntimeException) {
            AppLog.e("alarm notification", e)
        }
    }
}
