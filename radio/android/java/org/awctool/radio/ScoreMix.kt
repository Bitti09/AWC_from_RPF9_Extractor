package org.awctool.radio

import org.json.JSONArray
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.nio.ShortBuffer
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlin.math.tanh

/**
 * Timeline recipe for a live-mixed interactive score piece (matching awc_score.py).
 * Stores decoded stereo stem PCM off-heap in direct native ByteBuffers (16-bit or 32-bit float)
 * to avoid ART Java heap OOMs on multi-stem pieces, outputs 32-bit float stereo with
 * stereo-linked 0.95 tanh safety limiting, and supports live Mute / Solo (SCORE_MIX >= 8).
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

    /**
     * Off-heap decoded stereo stem PCM backed by a direct native ByteBuffer.
     * Bypasses the 256 MB ART Java heap ceiling on complex multi-stem score pieces.
     */
    class Stem {
        @Suppress("unused")
        private val raw: ByteBuffer? // keep direct backing buffer strongly referenced
        val pcm16: ShortBuffer?
        val pcm32: FloatBuffer?
        val frames: Int

        constructor(directBuf: ByteBuffer?, isFloat: Boolean, sampleCount: Int) {
            this.raw = directBuf
            if (directBuf == null || sampleCount <= 0) {
                this.pcm16 = null
                this.pcm32 = null
                this.frames = 0
            } else {
                val dup = directBuf.duplicate().order(ByteOrder.LITTLE_ENDIAN)
                dup.position(0)
                if (isFloat) {
                    dup.limit(min(dup.capacity(), sampleCount * 4))
                    this.pcm16 = null
                    this.pcm32 = dup.asFloatBuffer()
                    this.frames = this.pcm32.limit() / 2
                } else {
                    dup.limit(min(dup.capacity(), sampleCount * 2))
                    this.pcm16 = dup.asShortBuffer()
                    this.pcm32 = null
                    this.frames = this.pcm16.limit() / 2
                }
            }
        }

        companion object {
            val EMPTY = Stem(null, false, 0)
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
        fun layerKey(): String = stemName.ifEmpty { stem }
    }

    data class LayerInfo(
        val key: String,
        val label: String,
        val clips: List<Clip>,
        val firstFrame: Long,
        val lastFrame: Long
    ) {
        fun isActiveAt(frame: Long): Boolean = clips.any { frame >= it.startFrame && frame < it.endFrame() }
    }

    data class StemInfo(
        val stemPath: String,
        val label: String,
        val durationSec: Double,
        val clipCount: Int,
        val loops: Boolean,
        val firstSec: Double
    )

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

    private val cachedLayers: List<LayerInfo> by lazy {
        val grouped = LinkedHashMap<String, MutableList<Clip>>()
        for (c in clips) {
            grouped.getOrPut(c.layerKey()) { ArrayList() }.add(c)
        }
        val out = ArrayList<LayerInfo>(grouped.size)
        var idx = 0
        for ((key, list) in grouped) {
            idx++
            val label = list.firstOrNull()?.stemName?.ifEmpty { null } ?: "Layer $idx"
            var first = Long.MAX_VALUE
            var last = 0L
            for (c in list) {
                if (c.startFrame < first) first = c.startFrame
                val end = c.endFrame()
                if (end > last) last = end
            }
            out.add(LayerInfo(key, label, list, if (first == Long.MAX_VALUE) 0L else first, last))
        }
        out
    }

    /** Ordered list of playable layers (grouped by stemName, falling back to unique stem path). */
    fun layers(): List<LayerInfo> = cachedLayers

    private val cachedStems: List<StemInfo> by lazy {
        val grouped = LinkedHashMap<String, MutableList<Clip>>()
        for (c in clips) {
            grouped.getOrPut(c.stem) { ArrayList() }.add(c)
        }
        val nameTotals = HashMap<String, Int>()
        for ((_, list) in grouped) {
            val n = list.firstOrNull { it.stemName.isNotEmpty() }?.stemName ?: ""
            if (n.isNotEmpty()) nameTotals[n] = (nameTotals[n] ?: 0) + 1
        }
        val nameSeen = HashMap<String, Int>()
        val out = ArrayList<StemInfo>(grouped.size)
        var idx = 0
        for ((path, list) in grouped) {
            idx++
            val baseName = list.firstOrNull { it.stemName.isNotEmpty() }?.stemName ?: ""
            val label = if (baseName.isNotEmpty()) {
                val n = (nameSeen[baseName] ?: 0) + 1
                nameSeen[baseName] = n
                if ((nameTotals[baseName] ?: 0) > 1) "$baseName #$n" else baseName
            } else {
                "Stem $idx"
            }
            var maxFrames = 0
            var firstFrame = Long.MAX_VALUE
            var anyLoop = false
            for (c in list) {
                if (c.stemFrames > maxFrames) maxFrames = c.stemFrames
                if (c.startFrame < firstFrame) firstFrame = c.startFrame
                if (c.loop) anyLoop = true
            }
            out.add(
                StemInfo(
                    stemPath = path,
                    label = label,
                    durationSec = maxFrames / RATE.toDouble(),
                    clipCount = list.size,
                    loops = anyLoop,
                    firstSec = (if (firstFrame == Long.MAX_VALUE) 0L else firstFrame) / RATE.toDouble()
                )
            )
        }
        out
    }

    /** Ordered list of unique raw audio stems used by this score mix. */
    fun stemInfos(): List<StemInfo> = cachedStems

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
        soloStems: Set<String> = emptySet()
    ) {
        val samples = count * 2
        for (i in 0 until samples) outFloat[i] = 0f

        val chunkEnd = posFrame + count
        for (ci in clips.indices) {
            val c = clips[ci]
            val lk = c.layerKey()
            if (soloStems.isNotEmpty() && lk !in soloStems) continue
            if (mutedStems.isNotEmpty() && lk in mutedStems) continue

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
                    outFloat[outIdx] += p32.get(srcIdx) * g
                    outFloat[outIdx + 1] += p32.get(srcIdx + 1) * g
                } else if (p16 != null) {
                    outFloat[outIdx] += p16.get(srcIdx) * g
                    outFloat[outIdx + 1] += p16.get(srcIdx + 1) * g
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
