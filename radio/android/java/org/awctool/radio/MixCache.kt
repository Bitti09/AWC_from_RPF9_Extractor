package org.awctool.radio

import android.content.Context
import android.media.AudioFormat
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaMuxer
import android.os.Build
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.atomic.AtomicBoolean

/**
 * On-device disk cache for live-mixed interactive score pieces inside getCacheDir()/score_mixes/.
 * Modes (controlled by AudioConfig.zeroReencodeCache):
 * - Zero-reencode mode (ON): uncompressed 32-bit IEEE float WAV (.wav, 48 kHz stereo) — 100% bit-identical
 *   to the live mix, zero MediaCodec encoding, played natively by Media3 DefaultAudioSink in 32-bit float.
 * - Compact mode (OFF, default):
 *   - Android 10+ (API 29+): 192 kbps Opus (complexity 10) in Ogg (.ogg), matching Windows awc_score.py
 *   - Android 7-9 (API 24-28) or fallback: 256 kbps AAC-LC (.m4a)
 */
internal object MixCache {
    private const val DIR_NAME = "score_mixes"
    private const val OPUS_BITRATE = 192_000
    private const val OPUS_COMPLEXITY = 10
    private const val AAC_BITRATE = 256_000
    private const val CHUNK_FRAMES = 2048
    private const val MAX_CACHE_BYTES = 512L * 1024 * 1024 // 512 MB LRU cap

    private val inFlight = ConcurrentHashMap.newKeySet<String>()
    private val queueLock = Any()
    private var activeKey: String? = null
    private var activeCancel: AtomicBoolean? = null
    private var activeFuture: Future<*>? = null
    private val encoder = Executors.newSingleThreadExecutor { r ->
        Thread(r, "ScoreMixCacheEnc").apply {
            isDaemon = true
            priority = Thread.NORM_PRIORITY - 1
        }
    }

    /** Cancel any in-flight or queued encode matching `key` (e.g. when user skips away mid-playback). */
    @JvmStatic
    fun cancelPending(key: String?) {
        if (key == null) return
        synchronized(queueLock) {
            if (activeKey == key) {
                activeCancel?.set(true)
                activeFuture?.cancel(false)
            }
        }
    }

    @JvmStatic
    fun inFlightCount(): Int = inFlight.size

    @JvmStatic
    fun dir(c: Context): File = File(c.cacheDir, DIR_NAME)

    @JvmStatic
    fun keyFor(pack: Pack?, trackKey: String): String {
        val sig = pack?.sig?.takeIf { it.isNotEmpty() }?.take(8) ?: "v1"
        val raw = "${sig}_$trackKey"
        return buildString(raw.length) {
            for (ch in raw) {
                append(if (ch in 'a'..'z' || ch in 'A'..'Z' || ch in '0'..'9' || ch == '_' || ch == '-') ch else '_')
            }
        }
    }

    private fun isCacheFile(name: String): Boolean =
        name.endsWith(".wav") || name.endsWith(".ogg") || name.endsWith(".m4a")

    private fun fileFor(c: Context, key: String, ext: String): File = File(dir(c), key + ext)

    @JvmStatic
    fun existing(c: Context, key: String): File? {
        for (ext in arrayOf(".wav", ".ogg", ".m4a")) {
            val f = fileFor(c, key, ext)
            if (f.isFile && f.length() > 2048) {
                f.setLastModified(System.currentTimeMillis())
                return f
            }
        }
        return null
    }

    /** Returns [count, totalBytes] of cached mixes. */
    @JvmStatic
    fun stats(c: Context): LongArray {
        val d = dir(c)
        if (!d.isDirectory) return longArrayOf(0, 0)
        val files = d.listFiles() ?: return longArrayOf(0, 0)
        var count = 0L
        var bytes = 0L
        for (f in files) {
            if (f.isFile && isCacheFile(f.name)) {
                count++
                bytes += f.length()
            }
        }
        return longArrayOf(count, bytes)
    }

    @JvmStatic
    fun clear(c: Context): Int {
        val d = dir(c)
        if (!d.isDirectory) return 0
        val files = d.listFiles() ?: return 0
        var n = 0
        for (f in files) {
            if (f.isFile && f.delete()) n++
        }
        return n
    }

    /** Delete cached mixes whose pack sig prefix no longer matches any loaded score pack. */
    @JvmStatic
    fun pruneStale(c: Context?, scores: List<Library.Station>?): Int {
        if (c == null || scores.isNullOrEmpty()) return 0
        val d = dir(c)
        if (!d.isDirectory) return 0
        val files = d.listFiles() ?: return 0
        if (files.isEmpty()) return 0
        val validPrefixes = HashSet<String>()
        for (s in scores) {
            val pk = s.pack ?: continue
            val sig = pk.sig.takeIf { it.isNotEmpty() }?.take(8) ?: "v1"
            validPrefixes.add("${sig}_")
        }
        if (validPrefixes.isEmpty()) return 0
        var removed = 0
        for (f in files) {
            if (!f.isFile) continue
            if (f.name.endsWith(".part") && f.delete()) {
                removed++
                continue
            }
            if (!isCacheFile(f.name)) continue
            if (validPrefixes.none { f.name.startsWith(it) } && f.delete()) removed++
        }
        if (removed > 0) AppLog.d("MixCache: pruned $removed stale cached mix(es)")
        return removed
    }

    @JvmStatic
    fun formatBytes(bytes: Long): String = when {
        bytes < 1024 -> "$bytes B"
        bytes < 1024 * 1024 -> String.format(Locale.US, "%.1f KB", bytes / 1024.0)
        bytes < 1024L * 1024 * 1024 -> String.format(Locale.US, "%.1f MB", bytes / (1024.0 * 1024.0))
        else -> String.format(Locale.US, "%.2f GB", bytes / (1024.0 * 1024.0 * 1024.0))
    }

    /** Queue a background cache write of `mix` using already-decoded `stems`. */
    @JvmStatic
    fun encodeAsync(c: Context?, key: String?, mix: ScoreMix?, stems: Map<String, ScoreMix.Stem>?) {
        if (c == null || key == null || mix == null || stems.isNullOrEmpty()) return
        if (existing(c, key) != null) return
        val cancel = AtomicBoolean(false)
        synchronized(queueLock) {
            // Cancel any previous track's in-flight encode so rapid skips never stack encodes or retain old stems
            if (activeKey != null && activeKey != key) {
                activeCancel?.set(true)
                activeFuture?.cancel(false)
            }
            if (!inFlight.add(key)) return
            activeKey = key
            activeCancel = cancel
        }
        val app = c.applicationContext
        val zeroReencode = AudioConfig.zeroReencodeCache(app)
        val floatInput = AudioConfig.floatDecode(app)
        val future = encoder.submit {
            val outDir = dir(app)
            outDir.mkdirs()
            var tmp: File? = null
            try {
                if (cancel.get() || existing(app, key) != null) return@submit
                var encoded = false
                var ext = ".m4a"
                if (zeroReencode) {
                    ext = ".wav"
                    tmp = File(outDir, "$key.wav.part")
                    AppLog.d("MixCache: writing 32-bit float WAV $key (${mix.totalFrames / ScoreMix.RATE}s)")
                    encoded = writeFloat32Wav(mix, stems, tmp, cancel) && tmp.isFile && tmp.length() > 2048
                } else {
                    if (Build.VERSION.SDK_INT >= 29) {
                        ext = ".ogg"
                        tmp = File(outDir, "$key.ogg.part")
                        try {
                            AppLog.d("MixCache: encoding Opus $key (${mix.totalFrames / ScoreMix.RATE}s)")
                            encoded = encodeToFile(mix, stems, tmp, opus = true, preferFloat = floatInput, cancel = cancel) && tmp.isFile && tmp.length() > 2048
                        } catch (e: Exception) {
                            AppLog.d("MixCache Opus encode failed, falling back to AAC ($key): $e")
                            tmp.delete()
                            encoded = false
                        }
                    }
                    if (!encoded && !cancel.get()) {
                        ext = ".m4a"
                        tmp = File(outDir, "$key.m4a.part")
                        AppLog.d("MixCache: encoding AAC $key (${mix.totalFrames / ScoreMix.RATE}s)")
                        encoded = encodeToFile(mix, stems, tmp, opus = false, preferFloat = floatInput, cancel = cancel) && tmp.isFile && tmp.length() > 2048
                    }
                }
                if (encoded && !cancel.get() && tmp != null) {
                    val dst = fileFor(app, key, ext)
                    if (dst.exists()) dst.delete()
                    if (!tmp.renameTo(dst)) {
                        AppLog.d("MixCache: rename failed for $key")
                        tmp.delete()
                    } else {
                        AppLog.d("MixCache: cached ${dst.name} (${formatBytes(dst.length())})")
                        enforceLruLimit(outDir, dst)
                    }
                } else {
                    if (cancel.get()) {
                        AppLog.d("MixCache: cancelled $key")
                    } else {
                        AppLog.d("MixCache: output too small for $key (${tmp?.length() ?: 0} B)")
                    }
                    tmp?.delete()
                }
            } catch (e: Exception) {
                AppLog.d("MixCache encode failed ($key): $e")
                tmp?.delete()
            } finally {
                if (tmp != null && tmp.exists()) tmp.delete()
                inFlight.remove(key)
                synchronized(queueLock) {
                    if (activeKey == key) {
                        activeKey = null
                        activeCancel = null
                        activeFuture = null
                    }
                }
            }
        }
        synchronized(queueLock) {
            if (activeKey == key) activeFuture = future
        }
    }

    private fun enforceLruLimit(outDir: File, keep: File?) {
        val files = outDir.listFiles()?.filter { it.isFile && isCacheFile(it.name) } ?: return
        var total = files.sumOf { it.length() }
        if (total <= MAX_CACHE_BYTES) return
        val sorted = files.sortedBy { it.lastModified() }
        var evicted = 0
        for (f in sorted) {
            if (total <= MAX_CACHE_BYTES) break
            if (keep != null && f.name == keep.name) continue
            val len = f.length()
            if (f.delete()) {
                total -= len
                evicted++
            }
        }
        if (evicted > 0) {
            AppLog.d("MixCache: LRU evicted $evicted old mix(es), now ${formatBytes(total)}")
        }
    }

    /**
     * Write an uncompressed 48 kHz stereo 32-bit IEEE float WAV (WAVE_FORMAT_IEEE_FLOAT = 3).
     * Zero re-encoding, 100% bit-identical to ScoreMix.mixChunkFloat().
     */
    private fun writeFloat32Wav(mix: ScoreMix, stems: Map<String, ScoreMix.Stem>, outFile: File, cancel: AtomicBoolean): Boolean {
        val dataBytes = mix.totalFrames * 8L // 2 channels * 4 bytes/sample
        if (dataBytes > 0x7FFF_0000L) throw IllegalStateException("WAV too large")
        val dataSize = dataBytes.toInt()
        val riffSize = 4 + (8 + 18) + (8 + 4) + (8 + dataSize)

        val header = ByteBuffer.allocate(58).order(ByteOrder.LITTLE_ENDIAN).apply {
            // RIFF header
            put('R'.code.toByte()); put('I'.code.toByte()); put('F'.code.toByte()); put('F'.code.toByte())
            putInt(riffSize)
            put('W'.code.toByte()); put('A'.code.toByte()); put('V'.code.toByte()); put('E'.code.toByte())
            // fmt chunk (18 bytes for IEEE float)
            put('f'.code.toByte()); put('m'.code.toByte()); put('t'.code.toByte()); put(' '.code.toByte())
            putInt(18)
            putShort(3)                          // WAVE_FORMAT_IEEE_FLOAT
            putShort(2)                          // stereo
            putInt(ScoreMix.RATE)                // 48000 Hz
            putInt(ScoreMix.RATE * 8)            // byte rate = 48000 * 2 * 4
            putShort(8)                          // block align = 2 * 4
            putShort(32)                         // bits per sample
            putShort(0)                          // cbSize = 0
            // fact chunk (required for non-PCM WAV)
            put('f'.code.toByte()); put('a'.code.toByte()); put('c'.code.toByte()); put('t'.code.toByte())
            putInt(4)
            putInt(mix.totalFrames.toInt())
            // data chunk header
            put('d'.code.toByte()); put('a'.code.toByte()); put('t'.code.toByte()); put('a'.code.toByte())
            putInt(dataSize)
        }

        val mixBuf = FloatArray(CHUNK_FRAMES * 2)
        val rawBytes = ByteArray(CHUNK_FRAMES * 8)
        val rawWrap = ByteBuffer.wrap(rawBytes).order(ByteOrder.LITTLE_ENDIAN)

        BufferedOutputStream(FileOutputStream(outFile), 65536).use { out ->
            out.write(header.array())
            var posFrame = 0L
            while (posFrame < mix.totalFrames) {
                if (cancel.get()) return false
                val count = minOf(CHUNK_FRAMES.toLong(), mix.totalFrames - posFrame).toInt()
                mix.mixChunkFloat(posFrame, count, stems, mixBuf)
                rawWrap.clear()
                rawWrap.asFloatBuffer().put(mixBuf, 0, count * 2)
                out.write(rawBytes, 0, count * 8)
                posFrame += count
            }
            out.flush()
        }
        return !cancel.get()
    }

    private fun encodeToFile(
        mix: ScoreMix,
        stems: Map<String, ScoreMix.Stem>,
        outFile: File,
        opus: Boolean,
        preferFloat: Boolean,
        cancel: AtomicBoolean
    ): Boolean {
        val mime = if (opus) MediaFormat.MIMETYPE_AUDIO_OPUS else MediaFormat.MIMETYPE_AUDIO_AAC
        fun baseFormat(): MediaFormat = MediaFormat.createAudioFormat(mime, ScoreMix.RATE, 2).apply {
            setInteger(MediaFormat.KEY_BIT_RATE, if (opus) OPUS_BITRATE else AAC_BITRATE)
            if (!opus) {
                setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
            }
        }

        var codec = MediaCodec.createEncoderByType(mime)
        val fmt = baseFormat()
        if (opus) {
            val cplx = try {
                val range = codec.codecInfo.getCapabilitiesForType(mime)?.encoderCapabilities?.complexityRange
                if (range != null) OPUS_COMPLEXITY.coerceIn(range.lower, range.upper) else OPUS_COMPLEXITY
            } catch (_: RuntimeException) {
                OPUS_COMPLEXITY
            }
            fmt.setInteger(MediaFormat.KEY_COMPLEXITY, cplx)
        }

        var useFloat = false
        var muxer: MediaMuxer? = null
        var muxerStarted = false
        var trackIdx = -1
        var eosDrained = false
        try {
            if (preferFloat) {
                fmt.setInteger(MediaFormat.KEY_PCM_ENCODING, AudioFormat.ENCODING_PCM_FLOAT)
                try {
                    codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                    useFloat = true
                } catch (_: RuntimeException) {
                    codec.release()
                    codec = MediaCodec.createEncoderByType(mime)
                    val fallbackFmt = baseFormat()
                    if (opus && fmt.containsKey(MediaFormat.KEY_COMPLEXITY)) {
                        fallbackFmt.setInteger(MediaFormat.KEY_COMPLEXITY, fmt.getInteger(MediaFormat.KEY_COMPLEXITY))
                    }
                    codec.configure(fallbackFmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                    useFloat = false
                }
            } else {
                codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            }
            codec.start()
            if (useFloat) {
                try {
                    val inFmt = codec.inputFormat
                    if (inFmt.containsKey(MediaFormat.KEY_PCM_ENCODING) &&
                        inFmt.getInteger(MediaFormat.KEY_PCM_ENCODING) != AudioFormat.ENCODING_PCM_FLOAT
                    ) {
                        useFloat = false
                    }
                } catch (_: RuntimeException) {
                }
            }
            val muxFmt = if (opus && Build.VERSION.SDK_INT >= 29) {
                MediaMuxer.OutputFormat.MUXER_OUTPUT_OGG
            } else {
                MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4
            }
            muxer = MediaMuxer(outFile.absolutePath, muxFmt)

            val mixBuf = FloatArray(CHUNK_FRAMES * 2)
            val outPcm = if (useFloat) null else ShortArray(CHUNK_FRAMES * 2)
            val frameBytes = if (useFloat) 8 else 4
            val pcmBytes = ByteArray(CHUNK_FRAMES * frameBytes)
            val info = MediaCodec.BufferInfo()

            var posFrame = 0L
            var inputDone = false
            var outputDone = false
            var staleAfterEos = 0

            while (!outputDone && !cancel.get()) {
                if (!inputDone) {
                    val inIdx = codec.dequeueInputBuffer(10000)
                    if (inIdx >= 0) {
                        val inBuf = codec.getInputBuffer(inIdx)
                        if (posFrame >= mix.totalFrames) {
                            codec.queueInputBuffer(
                                inIdx, 0, 0,
                                posFrame * 1_000_000L / ScoreMix.RATE,
                                MediaCodec.BUFFER_FLAG_END_OF_STREAM
                            )
                            inputDone = true
                        } else if (inBuf != null) {
                            val maxFrames = minOf(CHUNK_FRAMES, inBuf.capacity() / frameBytes)
                            val count = minOf(maxFrames.toLong(), mix.totalFrames - posFrame).toInt()
                            val nBytes = count * frameBytes
                            inBuf.clear()
                            if (useFloat) {
                                mix.mixChunkFloat(posFrame, count, stems, mixBuf)
                                ByteBuffer.wrap(pcmBytes, 0, nBytes).order(ByteOrder.LITTLE_ENDIAN)
                                    .asFloatBuffer().put(mixBuf, 0, count * 2)
                            } else {
                                mix.mixChunkPcm16(posFrame, count, stems, mixBuf, outPcm!!)
                                ByteBuffer.wrap(pcmBytes, 0, nBytes).order(ByteOrder.LITTLE_ENDIAN)
                                    .asShortBuffer().put(outPcm, 0, count * 2)
                            }
                            inBuf.put(pcmBytes, 0, nBytes)
                            val ptsUs = posFrame * 1_000_000L / ScoreMix.RATE
                            codec.queueInputBuffer(inIdx, 0, nBytes, ptsUs, 0)
                            posFrame += count
                        }
                    }
                }

                while (!outputDone && !cancel.get()) {
                    val outIdx = codec.dequeueOutputBuffer(info, if (inputDone) 10000 else 0)
                    if (outIdx == MediaCodec.INFO_TRY_AGAIN_LATER) {
                        if (inputDone && ++staleAfterEos > 200) outputDone = true
                        break
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        if (!muxerStarted) {
                            trackIdx = muxer.addTrack(codec.outputFormat)
                            muxer.start()
                            muxerStarted = true
                        }
                    } else if (outIdx >= 0) {
                        staleAfterEos = 0
                        val ob = codec.getOutputBuffer(outIdx)
                        if (ob != null && info.size > 0 && (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0 && muxerStarted) {
                            ob.position(info.offset)
                            ob.limit(info.offset + info.size)
                            muxer.writeSampleData(trackIdx, ob, info)
                        }
                        codec.releaseOutputBuffer(outIdx, false)
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            eosDrained = true
                            outputDone = true
                        }
                    }
                }
            }
            return eosDrained && !cancel.get()
        } finally {
            try { codec.stop() } catch (_: RuntimeException) {}
            try { codec.release() } catch (_: RuntimeException) {}
            if (muxer != null) {
                if (muxerStarted) {
                    try { muxer.stop() } catch (_: RuntimeException) {}
                }
                try { muxer.release() } catch (_: RuntimeException) {}
            }
        }
    }
}
