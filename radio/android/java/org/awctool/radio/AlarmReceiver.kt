package org.awctool.radio

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import org.json.JSONException

/** Handles due alarms, snooze cancellations, and replanning after boot/time/update events. */
class AlarmReceiver : BroadcastReceiver() {
    companion object {
        const val ACTION_CANCEL_SNOOZE = "org.awctool.radio.ALARM_CANCEL_SNOOZE"

        @JvmStatic
        @JvmName("ring")
        internal fun ring(context: Context, alarm: Alarm, test: Boolean) {
            val i = try {
                Intent(context, AlarmService::class.java)
                    .setAction(AlarmService.ACTION_RING)
                    .putExtra(AlarmService.EXTRA_ALARM, alarm.toJson().toString())
                    .putExtra(AlarmService.EXTRA_TEST, test)
            } catch (e: JSONException) {
                AppLog.e("ring", e)
                return
            }
            try {
                context.startForegroundService(i)
            } catch (e: RuntimeException) {
                AppLog.e("the ringing service cannot start", e)
                Alarms.ringByNotification(context, alarm)
            }
        }
    }

    override fun onReceive(context: Context, intent: Intent?) {
        AppLog.init(context)
        val action = intent?.action ?: return
        try {
            when (action) {
                Alarms.ACTION_FIRE -> {
                    val id = intent.getIntExtra(Alarms.EXTRA_ID, 0)
                    val snooze = intent.getBooleanExtra(Alarms.EXTRA_SNOOZE, false)
                    val ringing = Alarms.fire(context, id, snooze)
                    AppLog.d("alarm $id${if (snooze) " (snooze)" else ""} is due${if (ringing == null) ", but not wanted any more" else ""}")
                    if (ringing != null) ring(context, ringing, false)
                }
                ACTION_CANCEL_SNOOZE -> Alarms.cancelSnooze(context, intent.getIntExtra(Alarms.EXTRA_ID, 0))
                else -> Alarms.replanAll(context, action.substring(action.lastIndexOf('.') + 1))
            }
        } catch (e: RuntimeException) {
            AppLog.e("alarm receiver $action", e)
        }
    }
}
