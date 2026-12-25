package org.awctool.radio

import org.json.JSONArray
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.nio.ShortBuffer
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlin.math.sin
import kotlin.math.tanh

/**
 * Timeline recipe for a live-mixed interactive score piece (matching Awc.Audio).
 * Stores decoded stereo stem PCM off-heap in direct native ByteBuffers (16-bit or 32-bit float)
 * to avoid ART Java heap OOMs on multi-stem pieces, outputs 32-bit float stereo with
 * stereo-linked 0.95 tanh safety limiting, supports live Mute / Solo, and (SCORE_MIX >= 9)
 * applies optional clipHash metadata, T112/T17 volume/cutoff curves, T114 RBJ biquad filters,
 * and equal-power branch crossfades.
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
                val clipHash = if (c.length() >= 9 && !c.isNull(8)) c.optLong(8, 0L) else 0L
                val curves = if (c.length() >= 10 && !c.isNull(9)) parseCurves(c.optJSONArray(9)) else emptyList()
                val filters = if (c.length() >= 11 && !c.isNull(10)) parseFilters(c.optJSONArray(10)) else emptyList()
                var xfadeIn = 0
                var xfadeOut = 0
                if (c.length() >= 12 && !c.isNull(11)) {
                    val xf = c.optJSONArray(11)
                    if (xf != null && xf.length() >= 2) {
                        xfadeIn = xf.optInt(0, 0).coerceAtLeast(0)
                        xfadeOut = xf.optInt(1, 0).coerceAtLeast(0)
                    }
                }
                list.add(
                    Clip(
                        stem = c.getString(0),
                        startFrame = c.getLong(1),
                        durFrames = c.getLong(2),
                        loop = c.getInt(3) != 0,
                        gain = c.getDouble(4).toFloat(),
                        fadeInFrames = c.getInt(5),
                        stemFrames = c.getInt(6),
                        stemName = stemName,
                        clipHash = clipHash,
                        curves = curves,
                        filters = filters,
                        xfadeInFrames = xfadeIn,
                        xfadeOutFrames = xfadeOut
                    )
                )
            }
            return ScoreMix(durationSec, list)
        }

        private fun parseCurves(arr: JSONArray?): List<CurveBinding> {
            if (arr == null || arr.length() == 0) return emptyList()
            val out = ArrayList<CurveBinding>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val ptsArr = o.optJSONArray("pts") ?: continue
                if (ptsArr.length() == 0) continue
                val ptT = FloatArray(ptsArr.length())
                val ptV = FloatArray(ptsArr.length())
                for (k in 0 until ptsArr.length()) {
                    val p = ptsArr.optJSONArray(k) ?: continue
                    if (p.length() >= 2) {
                        ptT[k] = p.optDouble(0, 0.0).toFloat()
                        ptV[k] = p.optDouble(1, 0.0).toFloat()
                    }
                }
                val midArr = o.optJSONArray("mid")
                val midT = FloatArray(midArr?.length() ?: 0)
                val midV = FloatArray(midArr?.length() ?: 0)
                if (midArr != null) {
                    for (k in 0 until midArr.length()) {
                        val m = midArr.optJSONArray(k) ?: continue
                        if (m.length() >= 2) {
                            midT[k] = m.optDouble(0, 0.0).toFloat()
                            midV[k] = m.optDouble(1, 0.0).toFloat()
                        }
                    }
                }
                out.add(
                    CurveBinding(
                        mode = o.optInt("m", 0),
                        paramKind = o.optInt("p", 0),
                        flags = o.optInt("f", 0),
                        offsetSec = o.optDouble("o", 0.0).toFloat(),
                        loopStartSec = o.optDouble("l", 0.0).toFloat(),
                        startSec = o.optDouble("t0", ptT[0].toDouble()).toFloat(),
                        endSec = o.optDouble("t1", ptT[ptT.size - 1].toDouble()).toFloat(),
                        ptT = ptT,
                        ptV = ptV,
                        midT = midT,
                        midV = midV
                    )
                )
            }
            return out
        }

        private fun parseFilters(arr: JSONArray?): List<FilterSpec> {
            if (arr == null || arr.length() == 0) return emptyList()
            val out = ArrayList<FilterSpec>(arr.length())
            for (i in 0 until arr.length()) {
                val f = arr.optJSONArray(i) ?: continue
                if (f.length() < 3) continue
                val mode = f.optInt(0, -1)
                if (mode != 0 && mode != 1) continue
                out.add(FilterSpec(mode, f.optDouble(1, 1000.0).toFloat(), f.optDouble(2, 0.71).toFloat()))
            }
            return out
        }
    }

    /** Parsed T112/T17 automation curve binding (volume dB, LPF cutoff, or HPF cutoff). */
    class CurveBinding(
        val mode: Int,
        val paramKind: Int,
        val flags: Int,
        val offsetSec: Float,
        val loopStartSec: Float,
        val startSec: Float,
        val endSec: Float,
        val ptT: FloatArray,
        val ptV: FloatArray,
        val midT: FloatArray,
        val midV: FloatArray
    ) {
        val isVolumeDb: Boolean get() = mode == 1 && paramKind == 2
        val isLpfCutoff: Boolean get() = mode == 5 && paramKind == 2
        val isHpfCutoff: Boolean get() = mode == 7 && paramKind == 2
        private val loops: Boolean get() = (flags and 3) != 0

        fun evaluateRaw(elapsedSec: Double): Float {
            var t = elapsedSec + offsetSec
            val span = (endSec - startSec).toDouble()
            if (loops && span > 1e-6) {
                val ls = if (loopStartSec > 0f) loopStartSec.toDouble() else 0.0
                val loopLen = span - ls
                if (loopLen > 1e-6) {
                    if (ls > 0.0 && t > ls) {
                        t = ((t - ls) % loopLen) + ls
                    } else if (ls <= 0.0) {
                        t %= loopLen
                    }
                    if (t < 0.0) t += loopLen
                }
            } else if (t > endSec) {
                t = endSec.toDouble()
            }
            return evalCurve(t.toFloat())
        }

        private fun evalCurve(timeSec: Float): Float {
            val n = ptT.size
            if (n == 0) return 0f
            if (timeSec <= ptT[0]) return ptV[0]
            if (timeSec >= ptT[n - 1]) return ptV[n - 1]
            if (n == 1) return ptV[0]
            var seg = 0
            for (i in 0 until n - 1) {
                seg = i
                if (ptT[i + 1] > timeSec) break
            }
            val t0 = ptT[seg]; val v0 = ptV[seg]
            val t1 = ptT[seg + 1]; val v1 = ptV[seg + 1]
            if (t1 == t0) return v0
            val u = (timeSec - t0) / max(1e-6f, t1 - t0)
            if (seg >= midT.size) return v0 + (v1 - v0) * u
            val tm = midT[seg]; val vm = midV[seg]
            val ta = t0 + (tm - t0) * u
            val tb = tm + (t1 - tm) * u
            val w = ((timeSec - ta) / max(1e-6f, tb - ta)).coerceIn(0f, 1f)
            val va = v0 + (vm - v0) * u
            val vb = vm + (v1 - vm) * u
            return va + (vb - va) * w
        }

        fun evaluateDb(elapsedSec: Double): Float {
            val x = (0.5f * evaluateRaw(elapsedSec) + 0.5f).coerceIn(0f, 1f)
            val y = if (70f * x + 29f >= 0f) exp((11.6267f * x - 11.6267f).toDouble()).toFloat() else 0f
            val lin = y.toDouble().pow(0.575).toFloat() * min(1f, 11.6667f * x)
            return if (lin >= 1e-5f) (20.0 * log10(lin.toDouble())).toFloat() else -100f
        }

        fun evaluateCutoffHz(elapsedSec: Double): Float {
            val x = (0.5f * evaluateRaw(elapsedSec) + 0.5f).coerceIn(0f, 1f)
            if (x <= 0f) return 0f
            return (20000.0 * exp((11.513367f * x - 11.513367f).toDouble())).toFloat()
        }
    }

    /** Parsed T114 filter descriptor (mode 0 = low-pass, mode 1 = high-pass). */
    data class FilterSpec(val mode: Int, val cutoffHz: Float, val resonanceQ: Float)

    /** RBJ stereo biquad filter matching Awc.Audio.StereoBiquadFilter. */
    private class StereoBiquad(val mode: Int, cutoffHz: Float, q: Float) {
        private val resQ = max(0.1f, q)
        private var b0 = 1f; private var b1 = 0f; private var b2 = 0f
        private var a1 = 0f; private var a2 = 0f
        private var x1L = 0f; private var x2L = 0f; private var y1L = 0f; private var y2L = 0f
        private var x1R = 0f; private var x2R = 0f; private var y1R = 0f; private var y2R = 0f

        init { setCutoff(cutoffHz) }

        fun setCutoff(cutoffHz: Float) {
            val fc = cutoffHz.coerceIn(20f, RATE * 0.45f)
            val w0 = (2.0 * PI * fc / RATE).toFloat()
            val cosW = cos(w0.toDouble()).toFloat()
            val alpha = (sin(w0.toDouble()) / (2.0 * resQ)).toFloat()
            val a0 = 1f + alpha
            if (mode == 1) {
                b0 = (1f + cosW) * 0.5f / a0
                b1 = -(1f + cosW) / a0
                b2 = (1f + cosW) * 0.5f / a0
            } else {
                b0 = (1f - cosW) * 0.5f / a0
                b1 = (1f - cosW) / a0
                b2 = (1f - cosW) * 0.5f / a0
            }
            a1 = (-2f * cosW) / a0
            a2 = (1f - alpha) / a0
        }

        fun reset() {
            x1L = 0f; x2L = 0f; y1L = 0f; y2L = 0f
            x1R = 0f; x2R = 0f; y1R = 0f; y2R = 0f
        }

        fun processL(x: Float): Float {
            val y = b0 * x + b1 * x1L + b2 * x2L - a1 * y1L - a2 * y2L
            x2L = x1L; x1L = x; y2L = y1L; y1L = y
            return y
        }

        fun processR(x: Float): Float {
            val y = b0 * x + b1 * x1R + b2 * x2R - a1 * y1R - a2 * y2R
            x2R = x1R; x1R = x; y2R = y1R; y1R = y
            return y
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
        @JvmField val stemName: String = "",
        @JvmField val clipHash: Long = 0L,
        @JvmField val curves: List<CurveBinding> = emptyList(),
        @JvmField val filters: List<FilterSpec> = emptyList(),
        @JvmField val xfadeInFrames: Int = 0,
        @JvmField val xfadeOutFrames: Int = 0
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
    private val clipFilters = arrayOfNulls<List<StereoBiquad>>(clips.size)
    private val lastClipPos = LongArray(clips.size) { -1L }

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
            val xfIn = min(c.xfadeInFrames, clipLen.toInt())
            val xfOut = min(c.xfadeOutFrames, clipLen.toInt())
            val hasVolCurves = c.curves.any { it.isVolumeDb }
            val hasCutoffCurves = c.curves.any { it.isLpfCutoff || it.isHpfCutoff }
            val biquads = if (c.filters.isNotEmpty()) {
                val arr = clipFilters[ci] ?: c.filters.map { StereoBiquad(it.mode, it.cutoffHz, it.resonanceQ) }.also { clipFilters[ci] = it }
                if (f0 == c.startFrame || f0 != lastClipPos[ci]) {
                    for (bq in arr) bq.reset()
                }
                arr
            } else null

            val baseGain = if (p32 != null) c.gain else (c.gain * INV_32768)
            var f = f0
            var curveGain = 1.0f
            while (f < f1) {
                val rel = f - c.startFrame
                val srcFrame = if (c.loop) {
                    (rel % pcmFrames).toInt()
                } else {
                    if (rel >= pcmFrames) break
                    rel.toInt()
                }

                if ((rel and 31L) == 0L || f == f0) {
                    val elapsedSec = rel.toDouble() / RATE.toDouble()
                    if (hasVolCurves) {
                        var totalDb = 0f
                        for (cv in c.curves) {
                            if (cv.isVolumeDb) totalDb += cv.evaluateDb(elapsedSec)
                        }
                        curveGain = 10.0.pow(totalDb / 20.0).toFloat()
                    }
                    if (hasCutoffCurves && biquads != null) {
                        var lpfHz: Float? = null
                        var hpfHz: Float? = null
                        for (cv in c.curves) {
                            if (cv.isLpfCutoff) {
                                val hz = cv.evaluateCutoffHz(elapsedSec)
                                lpfHz = if (lpfHz == null) hz else min(lpfHz, hz)
                            } else if (cv.isHpfCutoff) {
                                val hz = cv.evaluateCutoffHz(elapsedSec)
                                hpfHz = if (hpfHz == null) hz else max(hpfHz, hz)
                            }
                        }
                        for (bq in biquads) {
                            if (bq.mode == 0 && lpfHz != null) bq.setCutoff(lpfHz)
                            else if (bq.mode == 1 && hpfHz != null) bq.setCutoff(hpfHz)
                        }
                    }
                }

                var g = baseGain * curveGain
                if (fadeIn > 0 && rel < fadeIn) {
                    g *= (rel + 1).toFloat() / fadeIn.toFloat()
                }
                if (fadeOut > 0 && rel >= clipLen - fadeOut) {
                    val left = clipLen - rel
                    g *= left.toFloat() / fadeOut.toFloat()
                }
                if (xfIn > 0 && rel < xfIn) {
                    val t = (rel + 0.5) / xfIn.toDouble()
                    g *= sin(t * (PI * 0.5)).toFloat()
                }
                if (xfOut > 0 && rel >= clipLen - xfOut) {
                    val t = (clipLen - rel - 0.5).coerceAtLeast(0.0) / xfOut.toDouble()
                    g *= sin(t * (PI * 0.5)).toFloat()
                }

                val outIdx = ((f - posFrame) * 2).toInt()
                val srcIdx = srcFrame * 2
                var sL: Float
                var sR: Float
                if (p32 != null) {
                    sL = p32.get(srcIdx) * g
                    sR = p32.get(srcIdx + 1) * g
                } else {
                    sL = p16!!.get(srcIdx) * g
                    sR = p16.get(srcIdx + 1) * g
                }
                if (biquads != null) {
                    for (bq in biquads) {
                        sL = bq.processL(sL)
                        sR = bq.processR(sR)
                    }
                }
                outFloat[outIdx] += sL
                outFloat[outIdx + 1] += sR
                f++
            }
            lastClipPos[ci] = f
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
