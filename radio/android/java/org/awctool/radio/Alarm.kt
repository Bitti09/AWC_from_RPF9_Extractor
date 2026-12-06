package org.awctool.radio

import org.json.JSONException
import org.json.JSONObject
import java.util.Calendar
import java.util.GregorianCalendar
import java.util.TimeZone
import kotlin.math.max
import kotlin.math.min

/** One radio alarm and its scheduling rules (pure Kotlin). */
internal class Alarm {
    companion object {
        const val EVERY_DAY = 0x7F
        const val WORKDAYS = 0x1F
        const val WEEKEND = 0x60
        const val LATE_MS = 10L * 60 * 1000

        @JvmStatic
        fun dayIndex(calendarDay: Int): Int = (calendarDay + 5) % 7

        @JvmStatic
        fun nextRing(hour: Int, minute: Int, days: Int, after: Long, zone: TimeZone): Long {
            for (d in 0..8) {
                val c = GregorianCalendar(zone).apply {
                    timeInMillis = after
                    set(Calendar.HOUR_OF_DAY, 12)
                    add(Calendar.DAY_OF_MONTH, d)
                    set(Calendar.HOUR_OF_DAY, hour)
                    set(Calendar.MINUTE, minute)
                    set(Calendar.SECOND, 0)
                    set(Calendar.MILLISECOND, 0)
                }
                val t = c.timeInMillis
                if (t > after && (days == 0 || (days and (1 shl dayIndex(c.get(Calendar.DAY_OF_WEEK)))) != 0)) {
                    return t
                }
            }
            return 0L
        }

        @JvmStatic
        @Throws(JSONException::class)
        fun fromJson(o: JSONObject): Alarm = Alarm().apply {
            id = o.getInt("id")
            hour = o.getInt("h").coerceIn(0, 23)
            minute = o.getInt("m").coerceIn(0, 59)
            days = o.optInt("days", 0) and EVERY_DAY
            enabled = o.optBoolean("on", true)
            station = o.optString("station", "")
            volume = o.optInt("vol", 70).coerceIn(10, 100)
            fadeSec = o.optInt("fade", 30).coerceIn(0, 600)
            snoozeMin = o.optInt("snooze", 10).coerceIn(1, 60)
            vibrate = o.optBoolean("vib", false)
            nextAt = o.optLong("next", 0L)
            snoozeAt = o.optLong("snoozeAt", 0L)
        }
    }

    @JvmField var id: Int = 0
    @JvmField var hour: Int = 7
    @JvmField var minute: Int = 0
    @JvmField var days: Int = 0
    @JvmField var enabled: Boolean = true
    @JvmField var station: String = ""
    @JvmField var volume: Int = 70
    @JvmField var fadeSec: Int = 30
    @JvmField var snoozeMin: Int = 10
    @JvmField var vibrate: Boolean = false
    @JvmField var nextAt: Long = 0L
    @JvmField var snoozeAt: Long = 0L

    fun copy(): Alarm = try {
        fromJson(toJson())
    } catch (e: JSONException) {
        throw IllegalStateException(e)
    }

    fun arm(now: Long, zone: TimeZone) {
        snoozeAt = 0L
        nextAt = if (enabled) nextRing(hour, minute, days, now, zone) else 0L
    }

    fun fired(snooze: Boolean, now: Long, zone: TimeZone) {
        if (snooze) {
            snoozeAt = 0L
            return
        }
        snoozeAt = 0L
        if (days == 0) {
            enabled = false
            nextAt = 0L
        } else {
            nextAt = nextRing(hour, minute, days, max(now, nextAt), zone)
        }
    }

    fun snooze(now: Long) {
        snoozeAt = now + snoozeMin * 60_000L
    }

    fun replan(now: Long, zone: TimeZone): Boolean {
        var missed = false
        if (snoozeAt != 0L && now - snoozeAt > LATE_MS) {
            snoozeAt = 0L
            missed = true
        }
        if (!enabled) {
            nextAt = 0L
        } else if (nextAt != 0L && nextAt <= now) {
            if (now - nextAt > LATE_MS) {
                missed = true
                if (days == 0) {
                    enabled = false
                    nextAt = 0L
                } else {
                    nextAt = nextRing(hour, minute, days, now, zone)
                }
            }
        } else {
            nextAt = nextRing(hour, minute, days, now, zone)
        }
        return missed
    }

    fun upcoming(): Long {
        val regular = if (enabled) nextAt else 0L
        if (snoozeAt == 0L) return regular
        return if (regular == 0L) snoozeAt else min(regular, snoozeAt)
    }

    @Throws(JSONException::class)
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("h", hour)
        .put("m", minute)
        .put("days", days)
        .put("on", enabled)
        .put("station", station)
        .put("vol", volume)
        .put("fade", fadeSec)
        .put("snooze", snoozeMin)
        .put("vib", vibrate)
        .put("next", nextAt)
        .put("snoozeAt", snoozeAt)
}
