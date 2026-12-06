package org.awctool.radio

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt

/** Dominant readable colour extracted from a station's logo (pure Kotlin, no Android imports). */
internal class StationColor private constructor(hue: Float, saturation: Float) {

    @JvmField val tint: Int = readableUnderWhite(hue, min(0.62f, saturation))
    @JvmField val light: Int = hsl(hue, if (saturation < 0.3f) saturation else max(0.75f, saturation), 0.72f)

    companion object {
        const val PLAIN_HUE = 250
        private const val BUCKETS = 24

        @JvmStatic
        fun plain(): StationColor = StationColor(PLAIN_HUE.toFloat(), 0.36f)

        @JvmStatic
        fun of(pixels: IntArray): StationColor {
            val weight = DoubleArray(BUCKETS)
            val r = DoubleArray(BUCKETS)
            val g = DoubleArray(BUCKETS)
            val b = DoubleArray(BUCKETS)
            var seen = 0
            for (p in pixels) {
                if ((p ushr 24) < 200) continue
                seen++
                val c = toHsl(p)
                val chroma = (c[1] * (1f - abs(2f * c[2] - 1f))).toDouble()
                if (chroma < 0.22) continue
                val k = ((c[0] / 360f * BUCKETS).toInt()) % BUCKETS
                var w = chroma * chroma
                if (c[0] in 22f..<70f) w *= 0.55
                weight[k] += w
                r[k] += w * ((p shr 16) and 255)
                g[k] += w * ((p shr 8) and 255)
                b[k] += w * (p and 255)
            }
            var best = -1
            var bestSum = 0.0
            var total = 0.0
            for (k in 0 until BUCKETS) {
                val sum = weight[k] + 0.6 * (weight[(k + 1) % BUCKETS] + weight[(k + BUCKETS - 1) % BUCKETS])
                total += weight[k]
                if (weight[k] > 0 && sum > bestSum) {
                    best = k
                    bestSum = sum
                }
            }
            if (best < 0 || total < 0.012 * seen) return plain()
            val mean = (0xFF shl 24) or
                ((r[best] / weight[best]).toInt() shl 16) or
                ((g[best] / weight[best]).toInt() shl 8) or
                (b[best] / weight[best]).toInt()
            val c = toHsl(mean)
            return StationColor(c[0], c[1])
        }

        private fun readableUnderWhite(hue: Float, saturation: Float): Int {
            var l = 0.30f
            while (l > 0.08f) {
                val c = hsl(hue, saturation, l)
                if (contrast(-0x1, c) >= 8.0) return c
                l -= 0.01f
            }
            return hsl(hue, saturation, 0.08f)
        }

        @JvmStatic
        fun contrast(a: Int, b: Int): Double {
            val x = luminance(a)
            val y = luminance(b)
            return (max(x, y) + 0.05) / (min(x, y) + 0.05)
        }

        private fun luminance(c: Int): Double =
            0.2126 * linear((c shr 16) and 255) +
                0.7152 * linear((c shr 8) and 255) +
                0.0722 * linear(c and 255)

        private fun linear(v: Int): Double {
            val s = v / 255.0
            return if (s <= 0.04045) s / 12.92 else ((s + 0.055) / 1.055).pow(2.4)
        }

        @JvmStatic
        fun toHsl(color: Int): FloatArray {
            val r = ((color shr 16) and 255) / 255f
            val g = ((color shr 8) and 255) / 255f
            val b = (color and 255) / 255f
            val mx = max(r, max(g, b))
            val mn = min(r, min(g, b))
            val d = mx - mn
            val l = (mx + mn) / 2f
            var h = 0f
            var s = 0f
            if (d > 0f) {
                s = d / (1f - abs(2f * l - 1f))
                h = when (mx) {
                    r -> 60f * (((g - b) / d) % 6f)
                    g -> 60f * ((b - r) / d + 2f)
                    else -> 60f * ((r - g) / d + 4f)
                }
                if (h < 0f) h += 360f
            }
            return floatArrayOf(h, min(1f, s), l)
        }

        @JvmStatic
        fun hsl(h: Float, s: Float, l: Float): Int {
            val c = (1f - abs(2f * l - 1f)) * s
            val x = c * (1f - abs((h / 60f) % 2f - 1f))
            val m = l - c / 2f
            val (r, g, b) = when {
                h < 60f -> Triple(c, x, 0f)
                h < 120f -> Triple(x, c, 0f)
                h < 180f -> Triple(0f, c, x)
                h < 240f -> Triple(0f, x, c)
                h < 300f -> Triple(x, 0f, c)
                else -> Triple(c, 0f, x)
            }
            return (0xFF shl 24) or
                (((r + m) * 255f).roundToInt() shl 16) or
                (((g + m) * 255f).roundToInt() shl 8) or
                ((b + m) * 255f).roundToInt()
        }
    }
}
