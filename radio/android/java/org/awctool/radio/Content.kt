package org.awctool.radio

import android.app.Dialog
import android.content.Context

/**
 * Toggles for programme segments between songs: adverts, news, DJ talk, other talk, and jingles.
 */
internal object Content {
    @JvmField val KINDS = intArrayOf(Schedule.ADS, Schedule.NEWS_ON, Schedule.DJ_TALK, Schedule.TALK_ON, Schedule.JINGLES)
    @JvmField val NAMES = intArrayOf(R.string.c_ads, R.string.c_news, R.string.c_dj, R.string.c_talk, R.string.c_jingles)
    @JvmField val WHAT = intArrayOf(R.string.c_ads_what, R.string.c_news_what, R.string.c_dj_what, R.string.c_talk_what, R.string.c_jingles_what)

    @JvmStatic
    fun detail(c: Context, available: Int, talkOnly: Boolean = false): String {
        if (available == 0) return c.getString(R.string.content_nothing)
        val on = RadioService.content(c) and available
        return when {
            on == 0 -> c.getString(if (talkOnly) R.string.content_shows_only else R.string.content_songs_only)
            on == available -> c.getString(R.string.content_all)
            else -> KINDS.indices
                .filter { (on and KINDS[it]) != 0 }
                .joinToString(", ") { c.getString(NAMES[it]) }
        }
    }

    @JvmStatic
    fun summary(c: Context, available: Int, talkOnly: Boolean = false): String {
        if (available == 0) return c.getString(R.string.content_nothing)
        return c.getString(R.string.content_row, detail(c, available, talkOnly))
    }

    @JvmStatic
    fun summary(c: Context, st: Library.Station?): String =
        summary(c, st?.available() ?: 0, st?.talk == true)

    @JvmStatic
    fun sheet(c: Context, available: Int): Dialog {
        val on = RadioService.content(c)
        val rows = KINDS.indices.map { i ->
            val kind = KINDS[i]
            val has = (available and kind) != 0
            Ui.Toggle(
                c.getString(NAMES[i]),
                c.getString(if (has) WHAT[i] else R.string.content_not_here),
                has && (on and kind) != 0,
                has
            ) { now -> RadioService.setContent(c, kind, now) }
        }
        return Ui.switchSheet(c, c.getString(R.string.content_title), rows)
    }

    @JvmStatic
    fun sheet(c: Context, st: Library.Station?): Dialog = sheet(c, st?.available() ?: 0)

    @JvmStatic
    fun sheet(c: Context, stations: List<Library.Station>): Dialog {
        var available = 0
        for (st in stations) available = available or st.available()
        return sheet(c, available)
    }
}
