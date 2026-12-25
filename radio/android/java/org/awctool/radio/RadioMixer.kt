package org.awctool.radio

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Process
import java.nio.ByteBuffer
import java.util.concurrent.LinkedBlockingQueue
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToLong
import kotlin.math.tanh

/**
 * On-device live-radio mixer: every scheduled item (song, DJ voice line, looping bed) is decoded
 * from its Ogg Opus pack entry into an off-heap PCM buffer and mixed into ONE 48 kHz stereo
 * 32-bit float AudioTrack by a single render thread — sample-accurate item starts
 * ([Engine.Player.startAtAbs]), per-source gain ramps for crossfades and DJ ducking, looping
 * beds as read-pointer modulo, and a stereo-linked 0.95 tanh safety limiter so overlapping
 * sources can never hard-clip in AudioFlinger. AudioConfig pure-stereo / bit-perfect-USB handling
 * applies as in [ScoreMixPlayer].
 *
 * [Engine] keeps owning the schedule: [open] returns lightweight [Engine.Player] handles whose
 * start/volume/loop/release calls drive the sources. The handle timeline is the mixer's write
 * frame counter; starts are scheduled relative to it at schedule time, so no re-anchoring drift
 * can move already-scheduled items. When no source is live the track pauses and the render
 * thread parks; [release] tears everything down (RadioService calls it when replacing the engine).
 */
internal class RadioMixer(
    context: Context,
    private val usage: Int,
    private val packOf: (Schedule.Track) -> Pack?,
    private val clock: () -> Double
) {
    companion object {
        const val RATE = 48000
        private const val CHUNK_FRAMES = 2048
        private const val GAIN_TAU_SEC = 0.05   // smoothing time constant between volume targets
        private const val LIMIT = 0.95f          // -0.45 dBFS stereo-linked safety limiter ceiling
        private const val HEADROOM = 1f - LIMIT
        private const val DECODE_WORKERS = 3
    }

    private val appCtx: Context = context.applicationContext
    private val lock = Object()
    private val sources = ArrayList<Source>()
    private val pendingDecodes = LinkedBlockingQueue<Source>()

    private var track: AudioTrack? = null
    private var renderThread: Thread? = null
    @Volatile private var writeFrame = 0L
    @Volatile private var released = false
    @Volatile private var mixerFailed = false

    private inner class Source(val key: String) {
        var stem: ScoreMix.Stem? = null
        @Volatile var expectedFrames = 0
        @Volatile var decoded = false
        @Volatile var failed = false
        @Volatile var loop = false
        @Volatile var started = false
        @Volatile var ended = false
        @Volatile var dead = false
        @Volatile var startFrame = Long.MAX_VALUE
        @Volatile var startOffsetFrames = 0L
        @Volatile var gain = 0f
        @Volatile var gainTarget = 0f
    }

    init {
        val floatPref = AudioConfig.floatDecode(appCtx)
        for (w in 0 until DECODE_WORKERS) {
            Thread({
                val decoder = ReusableOpusDecoder(appCtx, floatPref)
                try {
                    while (!released) {
                        val src = pendingDecodes.take() ?: continue
                        if (src.dead || released) continue
                        try {
                            val t = trackOf(src) ?: throw IllegalStateException("no track for ${src.key}")
                            val pack = packOf(t) ?: throw IllegalStateException("no pack for ${src.key}")
                            val opus = pack.read("t/" + src.key)
                            val stem = decoder.decode(opus, src.expectedFrames)
                            if (released || src.dead) continue
                            if (stem.frames > 0) {
                                src.stem = stem
                                src.decoded = true
                            } else {
                                src.failed = true
                            }
                        } catch (e: Exception) {
                            AppLog.d("RadioMixer decode failed (${src.key}): $e")
                            src.failed = true
                        }
                    }
                } catch (_: InterruptedException) {
                } finally {
                    decoder.release()
                }
            }, "RadioMixerDecode$w").apply {
                isDaemon = true
                priority = Thread.NORM_PRIORITY - 1
                start()
            }
        }
    }

    // The schedule track a Source was opened for (keeps the decode worker self-sufficient).
    private val sourceTracks = HashMap<Source, Schedule.Track>()

    private fun trackOf(src: Source): Schedule.Track? =
        synchronized(lock) { sourceTracks[src] }

    /**
     * Opens a schedule track as a mixer source: the Ogg Opus entry decodes on a worker while the
     * engine preloads; [Engine.Player.startAtAbs] then schedules sample-accurate playback.
     * Returns null when the track has no pack entry, letting the caller fall back to Media3.
     */
    fun open(track: Schedule.Track): Engine.Player? {
        if (released || mixerFailed) return null
        val pack = packOf(track) ?: return null
        if (pack.entry("t/" + track.key) == null) return null
        val src = Source(track.key)
        src.expectedFrames = (track.sec * RATE).roundToLong().coerceAtLeast(0L).toInt()
        synchronized(lock) {
            sources.add(src)
            sourceTracks[src] = track
        }
        pendingDecodes.put(src)
        return Handle(src)
    }

    /** Releases the mixer: all sources die, the AudioTrack is torn down, workers exit. */
    fun release() {
        if (released) return
        released = true
        synchronized(lock) {
            for (s in sources) s.dead = true
            sources.clear()
            sourceTracks.clear()
            lock.notifyAll()
        }
        val t = renderThread
        renderThread = null
        if (t != null && Thread.currentThread() !== t) {
            try { t.join(250) } catch (_: InterruptedException) {}
        }
        val at = track
        track = null
        if (at != null) {
            try { at.pause() } catch (_: RuntimeException) {}
            try { at.flush() } catch (_: RuntimeException) {}
            try { at.stop() } catch (_: RuntimeException) {}
            try { at.release() } catch (_: RuntimeException) {}
        }
    }

    private fun ensureTrack(): AudioTrack? {
        synchronized(lock) {
            if (released) return null
            track?.let { return it }
            if (mixerFailed) return null
            try {
                val minBuf = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_FLOAT)
                val bufBytes = max(minBuf * 2, CHUNK_FRAMES * 8 * 4)
                val at = AudioTrack.Builder()
                    .setAudioAttributes(AudioConfig.platformAttributes(appCtx, usage))
                    .setAudioFormat(
                        AudioFormat.Builder()
                            .setSampleRate(RATE)
                            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                            .setEncoding(AudioFormat.ENCODING_PCM_FLOAT)
                            .build()
                    )
                    .setBufferSizeInBytes(bufBytes)
                    .setTransferMode(AudioTrack.MODE_STREAM)
                    .build()
                AudioConfig.preferredUsbOutput(appCtx)?.let { usb ->
                    try { at.preferredDevice = usb } catch (_: RuntimeException) {}
                }
                track = at
                renderThread = Thread({ renderLoop(at) }, "RadioMixerRender").apply {
                    isDaemon = true
                    start()
                }
                return at
            } catch (e: Exception) {
                AppLog.d("RadioMixer track init failed: $e")
                mixerFailed = true
                return null
            }
        }
    }

    private fun renderLoop(at: AudioTrack) {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO)
        } catch (_: RuntimeException) {
        }
        val out = FloatArray(CHUNK_FRAMES * 2)
        try {
            while (!released) {
                val live: List<Source>
                synchronized(lock) {
                    while (sources.isEmpty() && !released) lock.wait()
                    live = sources.filter { !it.dead }.toList()
                }
                if (released) break
                if (at.state != AudioTrack.STATE_INITIALIZED) break

                if (live.isEmpty()) {
                    // Nothing scheduled: stop writing so the track drains, then park until the
                    // engine schedules the next source.
                    try { at.pause() } catch (_: RuntimeException) {}
                    synchronized(lock) {
                        sources.removeAll { it.dead || it.ended }
                        if (sources.isEmpty() && !released) lock.wait()
                    }
                    continue
                }

                synchronized(lock) { sources.removeAll { it.dead } }
                if (at.playState != AudioTrack.PLAYSTATE_PLAYING) {
                    try { at.play() } catch (_: RuntimeException) {
                        try { Thread.sleep(20) } catch (_: InterruptedException) {}
                        continue
                    }
                }

                renderChunk(out, live)
                val written = at.write(out, 0, CHUNK_FRAMES * 2, AudioTrack.WRITE_BLOCKING)
                if (written < 0) {
                    if (!released) AppLog.d("RadioMixer AudioTrack.write error $written")
                    break
                }
                writeFrame += CHUNK_FRAMES
            }
        } catch (e: Exception) {
            if (!released) {
                AppLog.d("RadioMixer render error: $e")
                mixerFailed = true
                // Fail the live sources so the engine's retry path re-opens them (as Media3
                // players, since open() now refuses) instead of leaving the radio silent.
                synchronized(lock) {
                    for (s in sources) {
                        if (!s.dead) s.failed = true
                    }
                }
            }
        } finally {
            try { at.pause() } catch (_: RuntimeException) {}
            try { at.flush() } catch (_: RuntimeException) {}
            try { at.stop() } catch (_: RuntimeException) {}
            try { at.release() } catch (_: RuntimeException) {}
            synchronized(lock) { if (track === at) track = null }
        }
    }

    /** Mixes one [CHUNK_FRAMES] chunk of every live source into [out] with gain ramps + limiter. */
    private fun renderChunk(out: FloatArray, live: List<Source>) {
        java.util.Arrays.fill(out, 0f)
        val chunkStart = writeFrame
        val chunkEnd = chunkStart + CHUNK_FRAMES
        val chunkSec = CHUNK_FRAMES / RATE.toDouble()

        for (src in live) {
            if (src.dead || src.failed || !src.decoded || src.ended) continue
            val stem = src.stem ?: continue
            if (!src.started || src.startFrame >= chunkEnd) continue

            val frames = stem.frames.toLong()
            val p16 = stem.pcm16
            val p32 = stem.pcm32
            if ((p16 == null && p32 == null) || frames <= 0) continue

            // Source gain: exponential approach to the target over the chunk (sample-lerped below).
            val g0 = src.gain
            val target = src.gainTarget
            val alpha = 1.0 - Math.exp(-chunkSec / GAIN_TAU_SEC)
            val g1 = g0 + ((target - g0).toDouble() * alpha).toFloat()

            val from = max(chunkStart, src.startFrame)
            val overlap = (chunkEnd - from).toInt().coerceAtLeast(0)
            var f = from
            var i = 0
            while (f < chunkEnd) {
                var pos = src.startOffsetFrames + (f - src.startFrame)
                if (pos >= frames) {
                    if (src.loop) {
                        pos %= frames
                    } else {
                        src.ended = true
                        break
                    }
                }

                val g = if (overlap > 0) g0 + (g1 - g0) * ((i + 1).toFloat() / overlap) else g1
                val outIdx = ((f - chunkStart) * 2).toInt()
                val srcIdx = pos.toInt() * 2
                if (p32 != null) {
                    out[outIdx] += p32.get(srcIdx) * g
                    out[outIdx + 1] += p32.get(srcIdx + 1) * g
                } else if (p16 != null) {
                    out[outIdx] += p16.get(srcIdx) * (g / 32768f)
                    out[outIdx + 1] += p16.get(srcIdx + 1) * (g / 32768f)
                }

                f++
                i++
            }
            src.gain = g1
        }

        // Stereo-linked smooth 0.95 safety limiter (preserves L/R imaging, never hard-clips).
        var li = 0
        val samples = CHUNK_FRAMES * 2
        while (li < samples) {
            val l = out[li]
            val r = out[li + 1]
            val peak = max(abs(l), abs(r))
            if (peak > LIMIT) {
                val excess = (peak - LIMIT) / HEADROOM
                val limited = LIMIT + HEADROOM * tanh(excess.toDouble()).toFloat()
                val scale = limited / peak
                out[li] = l * scale
                out[li + 1] = r * scale
            }
            li += 2
        }
    }

    private inner class Handle(private val src: Source) : Engine.Player {
        override fun isPrepared(): Boolean = src.decoded && !src.failed
        override fun isFailed(): Boolean = src.failed
        override fun isFinished(): Boolean = src.ended

        override fun startAt(posSec: Double, volume: Float) = startAtAbs(-1.0, posSec, volume)

        override fun startAtAbs(startUtcSec: Double, offsetSec: Double, volume: Float) {
            synchronized(lock) {
                if (released || src.dead) return
                val delta = if (startUtcSec > 0) ((startUtcSec - clock()) * RATE).roundToLong() else 0L
                src.startFrame = writeFrame + max(0L, delta)
                val maxOffset = (max(1L, (src.expectedFrames.toLong() - 1)))
                src.startOffsetFrames = (offsetSec * RATE).roundToLong().coerceIn(0L, maxOffset)
                src.gain = volume
                src.gainTarget = volume
                src.started = true
                src.ended = false
                lock.notifyAll()
            }
            if (ensureTrack() == null) {
                src.failed = true
            }
        }

        override fun setVolume(volume: Float) {
            src.gainTarget = volume.coerceIn(0f, 4f)
        }

        override fun loop() {
            src.loop = true
        }

        override fun release() {
            src.dead = true
        }
    }
}
