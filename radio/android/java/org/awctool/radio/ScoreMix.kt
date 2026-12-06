package org.awctool.radio

import org.json.JSONArray
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlin.math.tanh

/**
 * Timeline recipe for a live-mixed interactive score piece (matching awc_score.py).
 * Supports both 16-bit and 32-bit float decoded stems, outputs 32-bit float stereo with
 * stereo-linked 0.95 tanh safety limiting, and parses optional stem layer names (SCORE_MIX >= 8)
 * with live Mute / Solo support.
 */
class ScoreMix(durationSec: Double, val clips: List<Clip>) {

    companion object {
        const val RATE = 48000
        private const val DECLICK_FRAMES = 240      // 5 ms de-click fade-out when cut mid-waveform
        private const val CUT_TOLERANCE = 480       // 10 ms tolerance matching awc_score._clip_pcm
        private const val LIMIT = 0.95f             // -0.45 dBFS stereo-linked safety limiter ceiling
        private const val HEADROOM = 1.0f - LIMIT
        private const val INV_32768 = 1.0f / 32768.0f

        @JvmStatic
        @Throws(Exception::class)
        fun parse(durationSec: Double, arr: JSONArray): ScoreMix {
            val list = ArrayList<Clip>(arr.length())
            for (i in 0 until arr.length()) {
                val c = arr.getJSONArray(i)
                val stemName = if (c.length() >= 8) c.optString(7, "") else ""
                list.add(
                    Clip(
                        stem = c.getString(0),
                        startFrame = c.getLong(1),
                        durFrames = c.getLong(2),
                        loop = c.getInt(3) != 0,
                        gain = c.getDouble(4).toFloat(),
                        fadeInFrames = c.getInt(5),
                        stemFrames = c.getInt(6),
                        stemName = stemName
                    )
                )
            }
            return ScoreMix(durationSec, list)
        }
    }

    /** Decoded stereo stem PCM: either 16-bit signed (default, half RAM) or 32-bit float. */
    class Stem {
        @JvmField val pcm16: ShortArray?
        @JvmField val pcm32: FloatArray?
        @JvmField val frames: Int

        constructor(pcm16: ShortArray?) {
            this.pcm16 = pcm16
            this.pcm32 = null
            this.frames = if (pcm16 != null) pcm16.size / 2 else 0
        }

        constructor(pcm32: FloatArray?) {
            this.pcm16 = null
            this.pcm32 = pcm32
            this.frames = if (pcm32 != null) pcm32.size / 2 else 0
        }
    }

    data class Clip(
        @JvmField val stem: String,
        @JvmField val startFrame: Long,
        @JvmField val durFrames: Long,
        @JvmField val loop: Boolean,
        @JvmField val gain: Float,
        @JvmField val fadeInFrames: Int,
        @JvmField val stemFrames: Int,
        @JvmField val stemName: String = ""
    ) {
        fun endFrame(): Long = startFrame + if (loop) durFrames else min(durFrames, stemFrames.toLong())
    }

    @JvmField val totalFrames: Long

    init {
        var maxEnd = (durationSec * RATE).roundToLong()
        for (c in clips) {
            val e = c.endFrame()
            if (e > maxEnd) maxEnd = e
        }
        totalFrames = maxEnd
    }

    /** Unique stem paths -> expected frame count (max seen across clips). */
    fun uniqueStems(): Map<String, Int> {
        val out = LinkedHashMap<String, Int>()
        for (c in clips) {
            val prev = out[c.stem]
            if (prev == null || c.stemFrames > prev) out[c.stem] = c.stemFrames
        }
        return out
    }

    /** Distinct non-empty stem layer names (e.g. DRUMS, BASS, MELODY) in timeline order. */
    fun uniqueStemNames(): List<String> {
        val seen = LinkedHashSet<String>()
        for (c in clips) {
            if (c.stemName.isNotEmpty()) seen.add(c.stemName)
        }
        return seen.toList()
    }

    /**
     * Render `count` stereo frames starting at `posFrame` into `outFloat` (interleaved 32-bit float
     * stereo in [-1.0, +1.0], length >= count * 2) with stereo-linked 0.95 tanh safety limiting.
     */
    @JvmOverloads
    fun mixChunkFloat(
        posFrame: Long,
        count: Int,
        stems: Map<String, Stem>,
        outFloat: FloatArray,
        mutedStems: Set<String> = emptySet(),
        soloStem: String? = null
    ) {
        val samples = count * 2
        for (i in 0 until samples) outFloat[i] = 0f

        val chunkEnd = posFrame + count
        for (ci in clips.indices) {
            val c = clips[ci]
            if (soloStem != null && c.stemName.isNotEmpty() && c.stemName != soloStem) continue
            if (mutedStems.isNotEmpty() && c.stemName.isNotEmpty() && c.stemName in mutedStems) continue

            val clipEnd = c.endFrame()
            if (clipEnd <= posFrame || c.startFrame >= chunkEnd) continue

            val stem = stems[c.stem] ?: continue
            if (stem.frames < 1) continue
            val pcmFrames = stem.frames
            val p16 = stem.pcm16
            val p32 = stem.pcm32

            val f0 = max(posFrame, c.startFrame)
            val f1 = min(chunkEnd, clipEnd)
            val clipLen = clipEnd - c.startFrame

            val fadeIn = min(c.fadeInFrames, (clipLen / 2).toInt())
            val cut = if (c.loop) {
                val rem = clipLen % pcmFrames
                min(rem, pcmFrames - rem) > CUT_TOLERANCE
            } else {
                (pcmFrames - clipLen) > CUT_TOLERANCE
            }
            val fadeOut = if (cut) min(DECLICK_FRAMES, clipLen.toInt()) else 0

            val baseGain = if (p32 != null) c.gain else (c.gain * INV_32768)
            var f = f0
            while (f < f1) {
                val rel = f - c.startFrame
                val srcFrame = if (c.loop) {
                    (rel % pcmFrames).toInt()
                } else {
                    if (rel >= pcmFrames) break
                    rel.toInt()
                }

                var g = baseGain
                if (fadeIn > 0 && rel < fadeIn) {
                    g *= (rel + 1).toFloat() / fadeIn.toFloat()
                }
                if (fadeOut > 0 && rel >= clipLen - fadeOut) {
                    val left = clipLen - rel
                    g *= left.toFloat() / fadeOut.toFloat()
                }

                val outIdx = ((f - posFrame) * 2).toInt()
                val srcIdx = srcFrame * 2
                if (p32 != null) {
                    outFloat[outIdx] += p32[srcIdx] * g
                    outFloat[outIdx + 1] += p32[srcIdx + 1] * g
                } else if (p16 != null) {
                    outFloat[outIdx] += p16[srcIdx] * g
                    outFloat[outIdx + 1] += p16[srcIdx + 1] * g
                }
                f++
            }
        }

        // Stereo-linked smooth 0.95 safety limiter (preserves L/R imaging, never hard-clips)
        var i = 0
        while (i < samples) {
            val l = outFloat[i]
            val r = outFloat[i + 1]
            val peak = max(abs(l), abs(r))
            if (peak > LIMIT) {
                val excess = (peak - LIMIT) / HEADROOM
                val limited = LIMIT + HEADROOM * tanh(excess.toDouble()).toFloat()
                val scale = limited / peak
                outFloat[i] = l * scale
                outFloat[i + 1] = r * scale
            }
            i += 2
        }
    }

    /** Render `count` stereo frames into 16-bit interleaved PCM `outPcm` (used by Opus/AAC MediaCodec). */
    fun mixChunkPcm16(
        posFrame: Long,
        count: Int,
        stems: Map<String, Stem>,
        mixBuf: FloatArray,
        outPcm: ShortArray
    ) {
        mixChunkFloat(posFrame, count, stems, mixBuf)
        val samples = count * 2
        for (i in 0 until samples) {
            val v = (mixBuf[i] * 32767.0f).coerceIn(-32768f, 32767f)
            outPcm[i] = v.roundToInt().toShort()
        }
    }
}
