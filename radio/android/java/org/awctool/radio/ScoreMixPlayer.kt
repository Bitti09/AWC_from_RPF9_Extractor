package org.awctool.radio

import android.content.Context
import android.media.AudioFormat
import android.media.AudioTrack
import android.media.MediaCodec
import android.media.MediaExtractor
import android.media.MediaFormat
import android.os.Process
import java.io.File
import java.nio.ByteBuffer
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
 * - Parallel 4-thread MediaExtractor + reusable per-worker MediaCodec Opus decoders (16-bit or 32-bit float)
 * - Off-heap direct ByteBuffer stem PCM storage (avoids 256 MB ART heap OOMs)
 * - 32-bit float AudioTrack (ENCODING_PCM_FLOAT) with AudioConfig pure-stereo & Bit-Perfect USB DAC
 * - Thread-safe AudioTrack teardown inside the render thread's finally block (no STATE_UNINITIALIZED write race)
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
    @Volatile var soloStems: Set<String> = emptySet()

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
            val wanted = mix.uniqueStems().entries.toList()
            val decoded = ConcurrentHashMap<String, ScoreMix.Stem>(wanted.size * 2)
            val workers = max(1, min(4, min(wanted.size, Runtime.getRuntime().availableProcessors())))
            val nextIdx = AtomicInteger(0)

            val workerLoop = Runnable {
                val decoder = ReusableOpusDecoder(cacheCtx, floatDecode)
                try {
                    while (!released) {
                        val idx = nextIdx.getAndIncrement()
                        if (idx >= wanted.size) break
                        val (key, exp) = wanted[idx]
                        decodeOne(decoder, key, exp, decoded)
                    }
                } finally {
                    decoder.release()
                }
            }

            if (workers == 1) {
                workerLoop.run()
            } else {
                pool = Executors.newFixedThreadPool(workers)
                val futures = ArrayList<Future<*>>(workers)
                for (w in 0 until workers) {
                    futures.add(pool.submit(workerLoop))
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
            cacheCtx?.let { ctx ->
                AudioConfig.preferredUsbOutput(ctx)?.let { usb ->
                    at.setPreferredDevice(usb)
                }
            }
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

    private fun decodeOne(
        decoder: ReusableOpusDecoder,
        stemKey: String,
        expectedFrames: Int,
        decoded: MutableMap<String, ScoreMix.Stem>
    ) {
        try {
            val opus = pack.read(stemKey)
            if (released) return
            val stem = decoder.decode(opus, expectedFrames)
            if (!released && stem.frames > 0) {
                decoded[stemKey] = stem
            }
        } catch (e: Exception) {
            AppLog.d("ScoreMixPlayer stem decode failed ($stemKey): $e")
        } finally {
            decodedCount.incrementAndGet()
        }
    }


    private fun renderLoop(at: AudioTrack) {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
        } catch (_: RuntimeException) {
        }
        val outFloat = FloatArray(CHUNK_FRAMES * 2)
        try {
            while (!released) {
                if (at.state != AudioTrack.STATE_INITIALIZED) break
                val sk = pendingSeek
                if (sk >= 0) {
                    pendingSeek = -1
                    curFrame = sk.coerceIn(0L, mix.totalFrames)
                    finished = false
                    try {
                        at.pause()
                        at.flush()
                        if (playing && !released) at.play()
                    } catch (_: RuntimeException) {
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
                if (s == null || released || at.state != AudioTrack.STATE_INITIALIZED) break

                mix.mixChunkFloat(pos, count, s, outFloat, mutedStems, soloStems)
                if (released || at.state != AudioTrack.STATE_INITIALIZED) break
                val written = at.write(outFloat, 0, count * 2, AudioTrack.WRITE_BLOCKING)
                if (written < 0) {
                    if (!released) {
                        AppLog.d("ScoreMixPlayer AudioTrack.write error $written")
                        failed = true
                    }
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
        } finally {
            // AudioTrack stop/release happens strictly on the render thread after exiting write()
            try { at.pause() } catch (_: RuntimeException) {}
            try { at.flush() } catch (_: RuntimeException) {}
            try { at.stop() } catch (_: RuntimeException) {}
            try { at.release() } catch (_: RuntimeException) {}
            synchronized(stateLock) {
                if (track === at) track = null
                if (released) stems = null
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
                renderThread = Thread({ renderLoop(at) }, "ScoreMixRender").apply {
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
                renderThread = Thread({ renderLoop(at) }, "ScoreMixRender").apply {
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
        val threadToJoin: Thread?
        synchronized(stateLock) {
            released = true
            playing = false
            val at = track
            threadToJoin = renderThread
            if (at != null) {
                if (threadToJoin == null) {
                    // Render thread never started; safe to release directly here
                    try { at.stop() } catch (_: RuntimeException) {}
                    try { at.release() } catch (_: RuntimeException) {}
                    track = null
                    stems = null
                } else {
                    // Pause + flush unblocks WRITE_BLOCKING without uninitializing AudioTrack;
                    // renderLoop's finally block handles stop() and release() safely.
                    try { at.pause() } catch (_: RuntimeException) {}
                    try { at.flush() } catch (_: RuntimeException) {}
                    threadToJoin.interrupt()
                }
            } else {
                stems = null
            }
        }
        if (threadToJoin != null && Thread.currentThread() !== threadToJoin) {
            try { threadToJoin.join(250) } catch (_: InterruptedException) {}
        }
    }
}
