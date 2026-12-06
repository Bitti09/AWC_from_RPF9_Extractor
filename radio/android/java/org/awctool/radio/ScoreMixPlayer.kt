package org.awctool.radio

import android.content.Context
import android.media.AudioFormat
import android.media.AudioTrack
import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaDataSource
import android.media.MediaExtractor
import android.media.MediaFormat
import android.os.Process
import java.io.File
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.channels.FileChannel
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

        /** Cached in-process Opus decoder name (Android 16/17 ApexCodec), or null on older devices. */
        private val inprocOpusDecoder: String? by lazy {
            try {
                MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.firstOrNull { info ->
                    !info.isEncoder &&
                        info.name.contains("inproc", ignoreCase = true) &&
                        info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_AUDIO_OPUS, ignoreCase = true) }
                }?.name
            } catch (_: RuntimeException) {
                null
            }
        }

        private fun createDecoder(mime: String): MediaCodec {
            if (mime.equals(MediaFormat.MIMETYPE_AUDIO_OPUS, ignoreCase = true)) {
                inprocOpusDecoder?.let { name ->
                    try {
                        return MediaCodec.createByCodecName(name)
                    } catch (_: Exception) {
                    }
                }
            }
            return MediaCodec.createDecoderByType(mime)
        }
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
            val wanted = mix.uniqueStems().entries.toList()
            val decoded = ConcurrentHashMap<String, ScoreMix.Stem>(wanted.size * 2)
            val workers = max(1, min(4, min(wanted.size, Runtime.getRuntime().availableProcessors())))
            val nextIdx = AtomicInteger(0)

            val workerLoop = Runnable {
                val decoder = ReusableOpusDecoder()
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

    /**
     * Allocate a stem PCM buffer via an immediately-unlinked mmap'd file in cacheDir.
     * Unlike ByteBuffer.allocateDirect() (which ART counts against the 512 MB Java heap limit),
     * FileChannel.map() uses OS virtual memory with 0 bytes on the ART heap, 0 leaked fds, and
     * automatic kernel cleanup on process exit.
     */
    private fun allocStemBuffer(bytes: Int): ByteBuffer {
        val ctx = cacheCtx
        if (ctx != null && bytes > 0) {
            try {
                val tmpDir = File(ctx.cacheDir, "stem_tmp").apply { mkdirs() }
                val f = File.createTempFile("stem_", ".pcm", tmpDir)
                RandomAccessFile(f, "rw").use { raf ->
                    f.delete() // unlink immediately; kernel keeps pages until mmap is unmapped
                    raf.setLength(bytes.toLong())
                    return raf.channel
                        .map(FileChannel.MapMode.READ_WRITE, 0L, bytes.toLong())
                        .order(ByteOrder.LITTLE_ENDIAN)
                }
            } catch (e: Exception) {
                AppLog.d("ScoreMixPlayer mmap fallback to direct buffer ($bytes B): $e")
            }
        }
        return ByteBuffer.allocateDirect(bytes).order(ByteOrder.LITTLE_ENDIAN)
    }

    private fun growDirect(old: ByteBuffer, minCapBytes: Int): ByteBuffer {
        val newCap = max(old.capacity() * 2, minCapBytes)
        val next = allocStemBuffer(newCap)
        val pos = old.position()
        old.flip()
        next.put(old)
        next.position(pos)
        return next
    }

    /**
     * Per-worker reusable MediaCodec decoder. Keeps a single codec instance alive across all stems
     * of the same (mime, sampleRate, channels) format, flushing and queueing OpusHead CSD between clips
     * to avoid 30+ codec allocations and MediaResourceManager reclamation.
     */
    private inner class ReusableOpusDecoder {
        private var codec: MediaCodec? = null
        private var configuredMime: String? = null
        private var configuredRate: Int = 0
        private var configuredChannels: Int = 0
        private var pcmEncoding: Int = AudioFormat.ENCODING_PCM_16BIT

        private fun prepareCodec(ex: MediaExtractor, fmt: MediaFormat, mime: String, rate: Int, ch: Int): MediaCodec {
            val existing = codec
            if (existing != null && mime == configuredMime && rate == configuredRate && ch == configuredChannels) {
                try {
                    existing.flush()
                    // Re-submit CSD buffers (OpusHead, pre-skip, seek pre-roll) after flush
                    for (csdKey in arrayOf("csd-0", "csd-1", "csd-2")) {
                        val csd = fmt.getByteBuffer(csdKey) ?: continue
                        val inIdx = existing.dequeueInputBuffer(10000)
                        if (inIdx >= 0) {
                            val inBuf = existing.getInputBuffer(inIdx)
                            if (inBuf != null) {
                                inBuf.clear()
                                val dup = csd.duplicate()
                                dup.rewind()
                                val len = dup.remaining()
                                inBuf.put(dup)
                                existing.queueInputBuffer(inIdx, 0, len, 0, MediaCodec.BUFFER_FLAG_CODEC_CONFIG)
                            }
                        }
                    }
                    return existing
                } catch (_: RuntimeException) {
                    release()
                }
            } else {
                release()
            }

            var c = createDecoder(mime)
            if (floatDecode) {
                fmt.setInteger(MediaFormat.KEY_PCM_ENCODING, AudioFormat.ENCODING_PCM_FLOAT)
                try {
                    c.configure(fmt, null, null, 0)
                } catch (_: RuntimeException) {
                    c.release()
                    c = createDecoder(mime)
                    val freshFmt = ex.getTrackFormat(0)
                    c.configure(freshFmt, null, null, 0)
                }
            } else {
                c.configure(fmt, null, null, 0)
            }
            c.start()
            pcmEncoding = AudioFormat.ENCODING_PCM_16BIT
            try {
                val initOut = c.outputFormat
                if (initOut.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                    pcmEncoding = initOut.getInteger(MediaFormat.KEY_PCM_ENCODING)
                }
            } catch (_: RuntimeException) {
            }
            codec = c
            configuredMime = mime
            configuredRate = rate
            configuredChannels = ch
            android.util.Log.d("AWCRadio", "ScoreMixPlayer decoder=${c.name} pcmEncoding=$pcmEncoding floatReq=$floatDecode")
            return c
        }

        fun decode(opusBytes: ByteArray, expectedFrames: Int): ScoreMix.Stem {
            val ex = MediaExtractor()
            try {
                ex.setDataSource(ByteArraySource(opusBytes))
                if (ex.trackCount <= 0) return ScoreMix.Stem.EMPTY
                ex.selectTrack(0)
                val fmt = ex.getTrackFormat(0)
                val mime = fmt.getString(MediaFormat.KEY_MIME) ?: return ScoreMix.Stem.EMPTY
                val rate = if (fmt.containsKey(MediaFormat.KEY_SAMPLE_RATE)) {
                    fmt.getInteger(MediaFormat.KEY_SAMPLE_RATE)
                } else ScoreMix.RATE
                var channels = if (fmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                    fmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT)
                } else 2

                val c = prepareCodec(ex, fmt, mime, rate, channels)
                val isFloat = { pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT }
                var bps = if (isFloat()) 4 else 2
                // Add small headroom (+4096 stereo samples) so exact-length stems never trigger growDirect
                val initSamples = max(if (expectedFrames > 0) (expectedFrames + 2048) * 2 else 96000, 16384)
                var direct = allocStemBuffer(initSamples * bps)
                var outSamples = 0

                val info = MediaCodec.BufferInfo()
                var inputDone = false
                var outputDone = false
                var staleAfterEos = 0
                var idleLoops = 0

                while (!outputDone && !released) {
                    var progressed = false
                    if (!inputDone) {
                        val inIdx = c.dequeueInputBuffer(10000)
                        if (inIdx >= 0) {
                            progressed = true
                            val inBuf = c.getInputBuffer(inIdx)
                            val n = if (inBuf != null) ex.readSampleData(inBuf, 0) else -1
                            if (n < 0) {
                                c.queueInputBuffer(inIdx, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                                inputDone = true
                            } else {
                                val pts = ex.sampleTime
                                c.queueInputBuffer(inIdx, 0, n, if (pts < 0) 0 else pts, 0)
                                ex.advance()
                            }
                        }
                    }
                    val outIdx = c.dequeueOutputBuffer(info, 10000)
                    if (outIdx >= 0) {
                        progressed = true
                        staleAfterEos = 0
                        if (info.size > 0) {
                            val ob = c.getOutputBuffer(outIdx)
                            if (ob != null) {
                                ob.position(info.offset)
                                ob.limit(info.offset + info.size)
                                ob.order(ByteOrder.LITTLE_ENDIAN)
                                val floatNow = isFloat()
                                bps = if (floatNow) 4 else 2
                                val rawSamples = info.size / bps
                                val stereoSamples = if (channels == 1) rawSamples * 2 else rawSamples
                                val needBytes = (outSamples + stereoSamples) * bps
                                if (needBytes > direct.capacity()) {
                                    direct = growDirect(direct, needBytes)
                                }
                                if (channels == 1) {
                                    if (floatNow) {
                                        for (i in 0 until rawSamples) {
                                            val s = ob.float
                                            direct.putFloat(s)
                                            direct.putFloat(s)
                                        }
                                    } else {
                                        for (i in 0 until rawSamples) {
                                            val s = ob.short
                                            direct.putShort(s)
                                            direct.putShort(s)
                                        }
                                    }
                                } else {
                                    direct.put(ob)
                                }
                                outSamples += stereoSamples
                            }
                        }
                        c.releaseOutputBuffer(outIdx, false)
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            outputDone = true
                        }
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        progressed = true
                        val ofmt = c.outputFormat
                        if (ofmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                            channels = ofmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT)
                        }
                        if (ofmt.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                            val newEnc = ofmt.getInteger(MediaFormat.KEY_PCM_ENCODING)
                            if (newEnc != pcmEncoding && outSamples == 0) {
                                pcmEncoding = newEnc
                                bps = if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT) 4 else 2
                                val wantBytes = initSamples * bps
                                if (direct.capacity() < wantBytes) {
                                    direct = allocStemBuffer(wantBytes)
                                }
                            } else {
                                pcmEncoding = newEnc
                            }
                        }
                    } else if (inputDone) {
                        if (++staleAfterEos > 40) break
                    }
                    if (progressed) idleLoops = 0
                    else if (++idleLoops > 200) break
                }

                if (released || outSamples == 0) return ScoreMix.Stem.EMPTY
                val floatOut = isFloat()
                bps = if (floatOut) 4 else 2
                val wantSamples = if (expectedFrames > 0) expectedFrames * 2 else outSamples
                val wantBytes = wantSamples * bps
                if (wantBytes > direct.capacity()) {
                    direct = growDirect(direct, wantBytes)
                }
                if (direct.position() < wantBytes) {
                    while (direct.position() < wantBytes) direct.put(0)
                }
                return ScoreMix.Stem(direct, floatOut, wantSamples)
            } catch (e: RuntimeException) {
                // Force fresh codec on next stem if this one threw
                release()
                throw e
            } finally {
                try { ex.release() } catch (_: RuntimeException) {}
            }
        }

        fun release() {
            val c = codec
            codec = null
            configuredMime = null
            configuredRate = 0
            configuredChannels = 0
            if (c != null) {
                try { c.stop() } catch (_: RuntimeException) {}
                try { c.release() } catch (_: RuntimeException) {}
            }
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

                mix.mixChunkFloat(pos, count, s, outFloat, mutedStems, soloStem)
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
        cacheKey?.let { MixCache.cancelPending(it) }
    }
}
