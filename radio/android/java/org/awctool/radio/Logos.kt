package org.awctool.radio

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.graphics.Typeface
import android.util.LruCache
import java.util.zip.CRC32

/** Station logos decoded from packs, with generated evening-sky fallback artwork. */
internal object Logos {
    private const val MAX_CACHE_KB = 16 * 1024 // 16 MB byte-budgeted bitmap cache
    private val cache = object : LruCache<String, Bitmap>(MAX_CACHE_KB) {
        override fun sizeOf(key: String, value: Bitmap): Int = (value.allocationByteCount / 1024).coerceAtLeast(1)
    }
    private val colors = HashMap<String, StationColor>()

    @JvmStatic
    @Synchronized
    fun get(st: Library.Station, size: Int): Bitmap {
        val pack = st.pack
        val key = "${st.name}@$size@${System.identityHashCode(pack)}"
        cache.get(key)?.let { return it }
        var b: Bitmap? = null
        if (pack != null && st.logo.isNotEmpty()) {
            try {
                val png = pack.read(st.logo)
                val raw = BitmapFactory.decodeByteArray(png, 0, png.size)
                if (raw != null) {
                    if (raw.width == size && raw.height == size) {
                        b = raw
                    } else {
                        b = Bitmap.createScaledBitmap(raw, size, size, true)
                        raw.recycle()
                    }
                }
            } catch (_: Exception) {
            }
        }
        val out = b ?: if (st.score != null) scoreCover(st.score, size) else initials(st.name, size)
        cache.put(key, out)
        return out
    }

    @JvmStatic
    @Synchronized
    fun clear() {
        cache.evictAll()
        colors.clear()
    }

    /** Release cached Bitmaps when the UI is hidden so Android's LMKD doesn't kill the idle process. */
    @JvmStatic
    @Synchronized
    fun trim() {
        cache.evictAll()
    }

    @JvmStatic
    @Synchronized
    fun color(st: Library.Station): StationColor {
        val key = "${st.name}@${System.identityHashCode(st.pack)}"
        colors[key]?.let { return it }
        val src = get(st, 256)
        val small = Bitmap.createScaledBitmap(src, 48, 48, true)
        val pixels = IntArray(48 * 48)
        small.getPixels(pixels, 0, 48, 0, 0, 48, 48)
        if (small != src) small.recycle()
        val c = StationColor.of(pixels)
        colors[key] = c
        return c
    }

    private fun scoreCover(group: String, size: Int): Bitmap {
        val hue = when (group) {
            "openworld" -> 165f
            "mission" -> 225f
            "compound" -> 12f
            "places" -> 48f
            "menu" -> 330f
            "branches" -> 200f
            else -> 285f
        }
        val bmp = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888)
        val c = Canvas(bmp)
        val p = Paint(Paint.ANTI_ALIAS_FLAG)
        p.shader = LinearGradient(
            0f, 0f, 0f, size.toFloat(),
            StationColor.hsl(hue, 0.60f, 0.24f),
            StationColor.hsl((hue + 35f) % 360f, 0.68f, 0.48f),
            Shader.TileMode.CLAMP
        )
        c.drawRect(0f, 0f, size.toFloat(), size.toFloat(), p)
        p.shader = null
        p.color = Color.WHITE
        val bars = floatArrayOf(0.22f, 0.44f, 0.64f, 0.36f, 0.52f, 0.28f)
        val width = size * 0.07f
        val gap = size * 0.045f
        var x = (size - bars.size * width - (bars.size - 1) * gap) / 2f
        for (h in bars) {
            val half = size * h / 2f
            c.drawRoundRect(x, size / 2f - half, x + width, size / 2f + half, width / 2f, width / 2f, p)
            x += width + gap
        }
        return bmp
    }

    private fun initials(name: String, size: Int): Bitmap {
        val bmp = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888)
        val c = Canvas(bmp)
        val crc = CRC32().apply { update(name.toByteArray()) }
        val hue = (crc.value % 360L).toFloat()
        val p = Paint(Paint.ANTI_ALIAS_FLAG)
        p.shader = LinearGradient(
            0f, 0f, 0f, size.toFloat(),
            StationColor.hsl(hue, 0.55f, 0.30f),
            StationColor.hsl((hue + 50f) % 360f, 0.65f, 0.52f),
            Shader.TileMode.CLAMP
        )
        c.drawRect(0f, 0f, size.toFloat(), size.toFloat(), p)
        p.shader = null
        val sb = StringBuilder()
        for (w in name.replace("-", " ").replace("(", " ").split(" ")) {
            if (w.isNotEmpty() && w[0].isLetterOrDigit() && sb.length < 3) {
                sb.append(w[0].uppercaseChar())
            }
        }
        p.color = Color.WHITE
        p.textAlign = Paint.Align.CENTER
        p.typeface = Ui.displayFont ?: Typeface.DEFAULT
        p.isFakeBoldText = true
        p.textSize = size / 2.7f
        c.drawText(sb.toString(), size / 2f, size / 2f + size / 8f, p)
        return bmp
    }
}
