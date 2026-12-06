package org.awctool.radio

import android.content.Context
import android.media.AudioFormat
import android.media.AudioTrack
import android.media.MediaCodec
import android.media.MediaDataSource
import android.media.MediaExtractor
import android.media.MediaFormat
import android.os.Process
import java.nio.ByteOrder
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToLong

/**
 * Real-time on-device 32-bit float stem mixer for interactive score pieces (implements Episodes.Player).
 * - Parallel 4-thread MediaExtractor + MediaCodec Opus decoding (16-bit or optional 32-bit float)
 * - 32-bit float AudioTrack (ENCODING_PCM_FLOAT) with AudioConfig pure-stereo & Bit-Perfect USB DAC
 * - Hardware-ramped AudioTrack.setVolume() and Process.THREAD_PRIORITY_AUDIO render thread
 * - Supports live per-stem Mute / Solo (for SCORE_MIX >= 8 stem names)
 */
internal class ScoreMixPlayer(
    private val pack: Pack,
    private val mix: ScoreMix,
    private val usage: Int,
    cacheCtx: Context?,
    private val cacheKey: String?,
    private val floatDecode: Boolean
) : Episodes.Player {

    companion object {
        private const val CHUNK_FRAMES = 2048
    }

    private val cacheCtx: Context? = cacheCtx?.applicationContext
    @Volatile private var prepared = false
    @Volatile private var failed = false
    @Volatile private var finished = false
    @Volatile private var released = false
    @Volatile private var playing = false
    @Volatile private var volume = 1f
    @Volatile private var curFrame = 0L
    @Volatile private var pendingSeek = -1L
    @Volatile var mutedStems: Set<String> = emptySet()
    @Volatile var soloStem: String? = null

    private val decodedCount = AtomicInteger(0)
    private val totalStems = mix.uniqueStems().size

    private val stateLock = Any()
    private var stems: Map<String, ScoreMix.Stem>? = null
    private var track: AudioTrack? = null
    private var renderThread: Thread? = null

    init {
        Thread(::prepareStems, "ScoreMixPrep").apply {
            isDaemon = true
            start()
        }
    }

    override fun loadingDone(): Int = if (prepared) 0 else decodedCount.get()
    override fun loadingTotal(): Int = if (prepared) 0 else totalStems

    private fun prepareStems() {
        var pool: ExecutorService? = null
        try {
            val wanted = mix.uniqueStems()
            val decoded = ConcurrentHashMap<String, ScoreMix.Stem>(wanted.size * 2)
            val workers = max(1, min(4, min(wanted.size, Runtime.getRuntime().availableProcessors())))
            if (workers == 1) {
                for ((key, exp) in wanted) {
                    if (released) return
                    decodeOne(key, exp, decoded)
                }
            } else {
                pool = Executors.newFixedThreadPool(workers)
                val futures = ArrayList<Future<*>>(wanted.size)
                for ((key, exp) in wanted) {
                    futures.add(pool.submit {
                        if (!released) decodeOne(key, exp, decoded)
                    })
                }
                for (f in futures) {
                    if (released) return
                    f.get()
                }
            }
            if (released) return
            if (decoded.isEmpty()) {
                AppLog.d("ScoreMixPlayer: no stems decoded")
                failed = true
                return
            }
            cacheCtx?.let { AudioConfig.syncBitPerfectUsb(it, usage) }
            val minBuf = AudioTrack.getMinBufferSize(
                ScoreMix.RATE,
                AudioFormat.CHANNEL_OUT_STEREO,
                AudioFormat.ENCODING_PCM_FLOAT
            )
            val bufBytes = max(minBuf * 2, CHUNK_FRAMES * 8 * 4)
            val at = AudioTrack.Builder()
                .setAudioAttributes(AudioConfig.platformAttributes(cacheCtx, usage))
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setSampleRate(ScoreMix.RATE)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                        .setEncoding(AudioFormat.ENCODING_PCM_FLOAT)
                        .build()
                )
                .setBufferSizeInBytes(bufBytes)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .build()
            at.setVolume(volume)
            synchronized(stateLock) {
                if (released) {
                    at.release()
                    return
                }
                stems = decoded
                track = at
                prepared = true
            }
            if (cacheCtx != null && cacheKey != null) {
                MixCache.encodeAsync(cacheCtx, cacheKey, mix, decoded)
            }
        } catch (e: Exception) {
            AppLog.d("ScoreMixPlayer prepare failed: $e")
            failed = true
            release()
        } finally {
            pool?.shutdownNow()
        }
    }

    private fun decodeOne(stemKey: String, expectedFrames: Int, decoded: MutableMap<String, ScoreMix.Stem>) {
        try {
            val opus = pack.read(stemKey)
            if (released) return
            val stem = decodeOpusBytes(opus, expectedFrames)
            if (!released && stem.frames > 0) {
                decoded[stemKey] = stem
            }
        } catch (e: Exception) {
            AppLog.d("ScoreMixPlayer stem decode failed ($stemKey): $e")
        } finally {
            decodedCount.incrementAndGet()
        }
    }

    private class ByteArraySource(private val data: ByteArray) : MediaDataSource() {
        override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
            if (position >= data.size) return -1
            val avail = min(size.toLong(), data.size - position).toInt()
            System.arraycopy(data, position.toInt(), buffer, offset, avail)
            return avail
        }

        override fun getSize(): Long = data.size.toLong()
        override fun close() {}
    }

    private fun decodeOpusBytes(opusBytes: ByteArray, expectedFrames: Int): ScoreMix.Stem {
        val ex = MediaExtractor()
        var codec: MediaCodec? = null
        try {
            ex.setDataSource(ByteArraySource(opusBytes))
            if (ex.trackCount <= 0) return ScoreMix.Stem(ShortArray(0))
            ex.selectTrack(0)
            var fmt = ex.getTrackFormat(0)
            val mime = fmt.getString(MediaFormat.KEY_MIME) ?: return ScoreMix.Stem(ShortArray(0))
            var channels = if (fmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                fmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT)
            } else 2
            codec = MediaCodec.createDecoderByType(mime)
            if (floatDecode) {
                fmt.setInteger(MediaFormat.KEY_PCM_ENCODING, AudioFormat.ENCODING_PCM_FLOAT)
                try {
                    codec.configure(fmt, null, null, 0)
                } catch (_: RuntimeException) {
                    codec.release()
                    codec = MediaCodec.createDecoderByType(mime)
                    fmt = ex.getTrackFormat(0)
                    codec.configure(fmt, null, null, 0)
                }
            } else {
                codec.configure(fmt, null, null, 0)
            }
            codec.start()

            var pcmEncoding = AudioFormat.ENCODING_PCM_16BIT
            try {
                val initOut = codec.outputFormat
                if (initOut.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                    pcmEncoding = initOut.getInteger(MediaFormat.KEY_PCM_ENCODING)
                }
            } catch (_: RuntimeException) {
            }

            val initCap = max(if (expectedFrames > 0) expectedFrames * 2 else 96000, 16384)
            var out16: ShortArray? = if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT) null else ShortArray(initCap)
            var out32: FloatArray? = if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT) FloatArray(initCap) else null
            var outLen = 0

            val info = MediaCodec.BufferInfo()
            var inputDone = false
            var outputDone = false
            var staleAfterEos = 0
            var idleLoops = 0

            while (!outputDone && !released) {
                var progressed = false
                if (!inputDone) {
                    val inIdx = codec.dequeueInputBuffer(10000)
                    if (inIdx >= 0) {
                        progressed = true
                        val inBuf = codec.getInputBuffer(inIdx)
                        val n = if (inBuf != null) ex.readSampleData(inBuf, 0) else -1
                        if (n < 0) {
                            codec.queueInputBuffer(inIdx, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                            inputDone = true
                        } else {
                            val pts = ex.sampleTime
                            codec.queueInputBuffer(inIdx, 0, n, if (pts < 0) 0 else pts, 0)
                            ex.advance()
                        }
                    }
                }
                val outIdx = codec.dequeueOutputBuffer(info, 10000)
                if (outIdx >= 0) {
                    progressed = true
                    staleAfterEos = 0
                    if (info.size > 0) {
                        val ob = codec.getOutputBuffer(outIdx)
                        if (ob != null) {
                            ob.position(info.offset)
                            ob.limit(info.offset + info.size)
                            ob.order(ByteOrder.LITTLE_ENDIAN)
                            if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT) {
                                var buf = out32 ?: FloatArray(initCap).also { out32 = it }
                                val rawSamples = info.size / 4
                                val stereoSamples = if (channels == 1) rawSamples * 2 else rawSamples
                                if (outLen + stereoSamples > buf.size) {
                                    buf = buf.copyOf(max(buf.size * 2, outLen + stereoSamples))
                                    out32 = buf
                                }
                                if (channels == 1) {
                                    for (i in 0 until rawSamples) {
                                        val s = ob.float
                                        buf[outLen++] = s
                                        buf[outLen++] = s
                                    }
                                } else {
                                    ob.asFloatBuffer().get(buf, outLen, rawSamples)
                                    outLen += rawSamples
                                }
                            } else {
                                var buf = out16 ?: ShortArray(initCap).also { out16 = it }
                                val rawSamples = info.size / 2
                                val stereoSamples = if (channels == 1) rawSamples * 2 else rawSamples
                                if (outLen + stereoSamples > buf.size) {
                                    buf = buf.copyOf(max(buf.size * 2, outLen + stereoSamples))
                                    out16 = buf
                                }
                                if (channels == 1) {
                                    for (i in 0 until rawSamples) {
                                        val s = ob.short
                                        buf[outLen++] = s
                                        buf[outLen++] = s
                                    }
                                } else {
                                    ob.asShortBuffer().get(buf, outLen, rawSamples)
                                    outLen += rawSamples
                                }
                            }
                        }
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                    if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                        outputDone = true
                    }
                } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    progressed = true
                    val ofmt = codec.outputFormat
                    if (ofmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                        channels = ofmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT)
                    }
                    if (ofmt.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                        pcmEncoding = ofmt.getInteger(MediaFormat.KEY_PCM_ENCODING)
                    }
                } else if (inputDone) {
                    if (++staleAfterEos > 40) break
                }
                if (progressed) idleLoops = 0
                else if (++idleLoops > 200) break
            }

            val wantSamples = if (expectedFrames > 0) expectedFrames * 2 else outLen
            if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT && out32 != null) {
                val res = if (outLen != wantSamples) out32.copyOf(wantSamples) else out32
                return ScoreMix.Stem(res)
            }
            val arr = out16 ?: return ScoreMix.Stem(ShortArray(0))
            val res = if (outLen != wantSamples) arr.copyOf(wantSamples) else arr
            return ScoreMix.Stem(res)
        } finally {
            if (codec != null) {
                try { codec.stop() } catch (_: RuntimeException) {}
                try { codec.release() } catch (_: RuntimeException) {}
            }
            try { ex.release() } catch (_: RuntimeException) {}
        }
    }

    private fun renderLoop() {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
        } catch (_: RuntimeException) {
        }
        val outFloat = FloatArray(CHUNK_FRAMES * 2)
        try {
            while (!released) {
                val sk = pendingSeek
                if (sk >= 0) {
                    pendingSeek = -1
                    curFrame = sk.coerceIn(0L, mix.totalFrames)
                    finished = false
                    val at = track
                    if (at != null) {
                        try {
                            at.pause()
                            at.flush()
                            if (playing) at.play()
                        } catch (_: RuntimeException) {
                        }
                    }
                }

                if (!playing || finished) {
                    try { Thread.sleep(20) } catch (_: InterruptedException) {}
                    continue
                }

                val pos = curFrame
                if (pos >= mix.totalFrames) {
                    finished = true
                    playing = false
                    continue
                }

                val count = min(CHUNK_FRAMES.toLong(), mix.totalFrames - pos).toInt()
                val s = stems
                val at = track
                if (s == null || at == null || released) break

                mix.mixChunkFloat(pos, count, s, outFloat, mutedStems, soloStem)
                val written = at.write(outFloat, 0, count * 2, AudioTrack.WRITE_BLOCKING)
                if (written < 0) {
                    AppLog.d("ScoreMixPlayer AudioTrack.write error $written")
                    failed = true
                    break
                }
                if (pendingSeek < 0) {
                    curFrame = pos + count
                }
            }
        } catch (e: Exception) {
            if (!released) {
                AppLog.d("ScoreMixPlayer render error: $e")
                failed = true
            }
        }
    }

    override fun isPrepared(): Boolean = prepared && !failed && !released
    override fun isFailed(): Boolean = failed
    override fun isFinished(): Boolean = finished

    override fun startAt(posSec: Double, volume: Float) {
        synchronized(stateLock) {
            val at = track ?: return
            if (released) return
            this.volume = volume
            this.curFrame = (posSec * ScoreMix.RATE).roundToLong().coerceIn(0L, mix.totalFrames)
            this.pendingSeek = -1L
            this.finished = false
            this.playing = true
            try {
                at.setVolume(volume)
                at.play()
            } catch (_: RuntimeException) {
                failed = true
                return
            }
            if (renderThread == null) {
                renderThread = Thread(::renderLoop, "ScoreMixRender").apply {
                    isDaemon = true
                    start()
                }
            }
        }
    }

    override fun seekTo(posSec: Double) {
        val target = (posSec * ScoreMix.RATE).roundToLong().coerceIn(0L, mix.totalFrames)
        curFrame = target
        pendingSeek = target
        finished = false
    }

    override fun pause() {
        synchronized(stateLock) {
            playing = false
            val at = track
            if (at != null && !released) {
                try { at.pause() } catch (_: RuntimeException) {}
            }
        }
    }

    override fun resume() {
        synchronized(stateLock) {
            val at = track ?: return
            if (released) return
            playing = true
            try {
                at.setVolume(volume)
                at.play()
            } catch (_: RuntimeException) {
                failed = true
            }
            if (renderThread == null) {
                renderThread = Thread(::renderLoop, "ScoreMixRender").apply {
                    isDaemon = true
                    start()
                }
            }
        }
    }

    override fun position(): Double = curFrame / ScoreMix.RATE.toDouble()

    override fun setVolume(volume: Float) {
        this.volume = volume
        synchronized(stateLock) {
            val at = track
            if (at != null && !released) {
                try { at.setVolume(volume) } catch (_: RuntimeException) {}
            }
        }
    }

    override fun release() {
        synchronized(stateLock) {
            released = true
            playing = false
            val at = track
            if (at != null) {
                try { at.stop() } catch (_: RuntimeException) {}
                try { at.release() } catch (_: RuntimeException) {}
                track = null
            }
            stems = null
        }
    }
}
