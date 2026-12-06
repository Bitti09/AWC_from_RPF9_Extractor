package org.awctool.radio

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.BitmapShader
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Shader
import android.net.Uri
import android.os.Bundle
import android.view.View
import android.widget.RemoteViews
import java.io.File
import java.io.FileOutputStream
import java.io.IOException

/** Home-screen player widget and per-station tile widgets. */
internal object Widgets {
    private const val PREFS = "widgets"
    private const val LAST_NAME = "last"
    private const val LAST_TINT = "lastTint"
    private const val STATION = "station_"
    private const val TINT = "tint_"
    private const val PICTURE = 192
    private const val WITH_TEXT = 180
    private const val WITH_SKIP = 290
    private const val LARGE_HEIGHT = 110
    private const val TILE_NAME_HEIGHT = 96

    private class Now(
        val radio: String,
        val label: String,
        val title: String,
        val artist: String,
        val playing: Boolean,
        val logo: Bitmap,
        val tint: Int
    )

    private var now: Now? = null
    private var shown = ""

    @JvmStatic
    fun on(
        c: Context,
        cover: Library.Station,
        radio: String,
        label: String,
        title: String,
        artist: String,
        playing: Boolean
    ) {
        try {
            val say = "$playing\n$radio\n$label\n$title\n$artist\n${cover.name}\n${System.identityHashCode(cover.pack)}"
            if (say == shown) return
            val other = now == null || now!!.radio != radio
            val cur = Now(radio, label, title, artist, playing, rounded(Logos.get(cover, 256)), Logos.color(cover).tint)
            now = cur
            shown = say
            if (other && radio.isNotEmpty()) remember(c, radio, cur.logo, cur.tint)
            update(c)
        } catch (e: RuntimeException) {
            AppLog.e("widgets", e)
        }
    }

    @JvmStatic
    fun off(c: Context) {
        if (now == null && shown == "off") return
        now = null
        shown = "off"
        update(c)
    }

    @JvmStatic
    fun update(c: Context) {
        try {
            val m = AppWidgetManager.getInstance(c) ?: return
            for (id in ids(c, m, PlayerWidget::class.java)) m.updateAppWidget(id, player(c, m.getAppWidgetOptions(id)))
            for (id in ids(c, m, StationWidget::class.java)) m.updateAppWidget(id, tile(c, id, m.getAppWidgetOptions(id)))
        } catch (e: RuntimeException) {
            AppLog.e("widgets", e)
        }
    }

    private fun ids(c: Context, m: AppWidgetManager, widget: Class<*>): IntArray =
        m.getAppWidgetIds(ComponentName(c, widget)) ?: IntArray(0)

    private fun player(c: Context, size: Bundle?): RemoteViews {
        val minW = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_WIDTH) ?: 0
        val maxW = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MAX_WIDTH) ?: 0
        val minH = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_HEIGHT) ?: 0
        val maxH = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MAX_HEIGHT) ?: 0
        return RemoteViews(player(c, maxW, minH), player(c, minW, maxH))
    }

    @JvmStatic
    fun player(c: Context, w: Int, h: Int): RemoteViews {
        val large = h >= LARGE_HEIGHT && (w == 0 || w >= WITH_TEXT)
        val v = RemoteViews(c.packageName, if (large) R.layout.widget_player_large else R.layout.widget_player)
        val p = prefs(c)
        val cur = now
        val station = cur?.label ?: (p.getString(LAST_NAME, c.getString(R.string.app_name)) ?: c.getString(R.string.app_name))
        val title = if (cur == null) "" else cur.title.ifEmpty { c.getString(R.string.loading) }
        val artist = cur?.artist ?: ""
        val playing = cur?.playing == true
        v.setInt(R.id.w_bg, "setColorFilter", cur?.tint ?: p.getInt(LAST_TINT, StationColor.plain().tint))
        picture(v, cur?.logo ?: read(last(c)))
        when {
            large -> {
                text(v, R.id.w_station, station)
                text(v, R.id.w_title, if (cur != null) title else c.getString(R.string.widget_tap))
                text(v, R.id.w_artist, artist)
            }
            cur == null -> {
                text(v, R.id.w_title, station)
                text(v, R.id.w_artist, c.getString(R.string.widget_tap))
            }
            else -> {
                text(v, R.id.w_title, title)
                text(v, R.id.w_artist, if (artist.isEmpty()) station else "$artist • $station")
            }
        }
        v.setViewVisibility(R.id.w_texts, if (w == 0 || w >= WITH_TEXT) View.VISIBLE else View.INVISIBLE)
        val skip = if (large || w == 0 || w >= WITH_SKIP) View.VISIBLE else View.GONE
        v.setViewVisibility(R.id.w_prev, skip)
        v.setViewVisibility(R.id.w_next, skip)
        v.setImageViewResource(R.id.w_play, if (playing) R.drawable.ic_pause else R.drawable.ic_play)
        v.setContentDescription(R.id.w_play, c.getString(if (playing) R.string.act_pause else R.string.act_play))
        v.setOnClickPendingIntent(R.id.w_play, control(c, RadioService.WIDGET_TOGGLE, null))
        v.setOnClickPendingIntent(R.id.w_prev, control(c, RadioService.WIDGET_PREV, null))
        v.setOnClickPendingIntent(R.id.w_next, control(c, RadioService.WIDGET_NEXT, null))
        val openPi = open(c)
        v.setOnClickPendingIntent(R.id.w_logo, openPi)
        v.setOnClickPendingIntent(R.id.w_texts, openPi)
        return v
    }

    private fun tile(c: Context, id: Int, size: Bundle?): RemoteViews {
        val minH = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_HEIGHT) ?: 0
        val maxH = size?.getInt(AppWidgetManager.OPTION_APPWIDGET_MAX_HEIGHT) ?: 0
        return RemoteViews(tileOf(c, id, minH), tileOf(c, id, maxH))
    }

    @JvmStatic
    fun tileOf(c: Context, id: Int, h: Int): RemoteViews {
        val v = RemoteViews(c.packageName, R.layout.widget_station)
        val p = prefs(c)
        val name = p.getString(STATION + id, "") ?: ""
        v.setInt(R.id.w_bg, "setColorFilter", p.getInt(TINT + id, StationColor.plain().tint))
        picture(v, if (name.isEmpty()) null else read(file(c, id)))
        text(v, R.id.w_station, name.ifEmpty { c.getString(R.string.widget_choose) })
        v.setViewVisibility(R.id.w_station, if (name.isEmpty() || h >= TILE_NAME_HEIGHT) View.VISIBLE else View.GONE)
        val cur = now
        val here = cur != null && name.isNotEmpty() && name == cur.radio
        v.setViewVisibility(R.id.w_badge, if (here) View.VISIBLE else View.GONE)
        if (here) v.setImageViewResource(R.id.w_badge, if (cur.playing) R.drawable.ic_pause else R.drawable.ic_play)
        if (name.isEmpty()) {
            v.setContentDescription(R.id.w_logo, c.getString(R.string.widget_choose))
            v.setOnClickPendingIntent(android.R.id.background, choose(c, id))
        } else {
            v.setContentDescription(
                R.id.w_logo,
                if (here && cur.playing) "${c.getString(R.string.act_pause)}: $name"
                else c.getString(R.string.widget_play_station, name)
            )
            v.setOnClickPendingIntent(android.R.id.background, control(c, RadioService.WIDGET_TOGGLE, name))
        }
        return v
    }

    @JvmStatic
    fun stationOf(c: Context, id: Int): String = prefs(c).getString(STATION + id, "") ?: ""

    @JvmStatic
    fun choose(c: Context, id: Int, st: Library.Station) {
        val logo = rounded(Logos.get(st, 256))
        write(file(c, id), logo)
        prefs(c).edit().putString(STATION + id, st.name).putInt(TINT + id, Logos.color(st).tint).apply()
        update(c)
    }

    @JvmStatic
    fun forget(c: Context, ids: IntArray) {
        val e = prefs(c).edit()
        for (id in ids) {
            e.remove(STATION + id).remove(TINT + id)
            val f = file(c, id)
            if (f.exists() && !f.delete()) AppLog.d("widget picture stays: ${f.name}")
        }
        e.apply()
    }

    private fun control(c: Context, what: Int, station: String?): PendingIntent {
        val i = Intent(c, RadioService::class.java)
            .setAction(RadioService.ACTION_WIDGET)
            .putExtra(RadioService.EXTRA_DO, what)
            .setData(Uri.parse("awcradio://widget/$what${if (station == null) "" else "/${Uri.encode(station)}"}"))
        if (station != null) i.putExtra(RadioService.EXTRA_STATION, station)
        return PendingIntent.getForegroundService(
            c, 0, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
    }

    private fun open(c: Context): PendingIntent {
        val i = Intent(c, MainActivity::class.java).setFlags(
            Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        )
        return PendingIntent.getActivity(c, 0, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    private fun choose(c: Context, id: Int): PendingIntent {
        val i = Intent(c, StationWidgetActivity::class.java)
            .putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, id)
            .setData(Uri.parse("awcradio://widget/choose/$id"))
            .setFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        return PendingIntent.getActivity(c, 0, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    private fun text(v: RemoteViews, id: Int, s: String) {
        v.setTextViewText(id, s)
        v.setViewVisibility(id, if (s.isEmpty()) View.GONE else View.VISIBLE)
    }

    private fun picture(v: RemoteViews, logo: Bitmap?) {
        if (logo != null) v.setImageViewBitmap(R.id.w_logo, logo)
        else v.setImageViewResource(R.id.w_logo, R.mipmap.ic_launcher)
    }

    private fun rounded(logo: Bitmap): Bitmap {
        val out = Bitmap.createBitmap(PICTURE, PICTURE, Bitmap.Config.ARGB_8888)
        val p = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
        p.shader = BitmapShader(Bitmap.createScaledBitmap(logo, PICTURE, PICTURE, true), Shader.TileMode.CLAMP, Shader.TileMode.CLAMP)
        Canvas(out).drawRoundRect(RectF(0f, 0f, PICTURE.toFloat(), PICTURE.toFloat()), PICTURE * 0.16f, PICTURE * 0.16f, p)
        return out
    }

    private fun prefs(c: Context): SharedPreferences = c.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
    private fun last(c: Context): File = File(c.filesDir, "widget_last.png")
    private fun file(c: Context, id: Int): File = File(c.filesDir, "widget_$id.png")

    private fun remember(c: Context, station: String, logo: Bitmap, tint: Int) {
        val p = prefs(c)
        write(last(c), logo)
        val e = p.edit().putString(LAST_NAME, station).putInt(LAST_TINT, tint)
        val m = AppWidgetManager.getInstance(c)
        for (id in if (m == null) IntArray(0) else ids(c, m, StationWidget::class.java)) {
            if (station != p.getString(STATION + id, "")) continue
            write(file(c, id), logo)
            e.putInt(TINT + id, tint)
        }
        e.apply()
    }

    private fun write(f: File, b: Bitmap) {
        try {
            FileOutputStream(f).use { out -> b.compress(Bitmap.CompressFormat.PNG, 100, out) }
        } catch (e: IOException) {
            AppLog.e("widget picture", e)
        }
    }

    private fun read(f: File): Bitmap? = if (f.exists()) BitmapFactory.decodeFile(f.path) else null
}
