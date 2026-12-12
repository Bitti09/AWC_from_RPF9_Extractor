package org.awctool.radio

import android.content.Context
import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaDataSource
import android.media.MediaExtractor
import android.media.MediaFormat
import java.io.File
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.channels.FileChannel
import kotlin.math.max
import kotlin.math.min

/** Reads a byte array through [MediaExtractor] (the packs' Ogg Opus entries). */
internal class ByteArraySource(private val data: ByteArray) : MediaDataSource() {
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
 * Allocates stem PCM buffers via an immediately-unlinked mmap'd file in cacheDir.
 * Unlike ByteBuffer.allocateDirect() (which ART counts against the Java heap limit),
 * FileChannel.map() uses OS virtual memory with 0 bytes on the ART heap, 0 leaked fds, and
 * automatic kernel cleanup on process exit.
 */
internal fun allocStemBuffer(ctx: Context?, bytes: Int): ByteBuffer {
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
            AppLog.d("stem mmap fallback to direct buffer ($bytes B): $e")
        }
    }
    return ByteBuffer.allocateDirect(bytes).order(ByteOrder.LITTLE_ENDIAN)
}

internal fun growDirect(ctx: Context?, old: ByteBuffer, minCapBytes: Int): ByteBuffer {
    val newCap = max(old.capacity() * 2, minCapBytes)
    val next = allocStemBuffer(ctx, newCap)
    val pos = old.position()
    old.flip()
    next.put(old)
    next.position(pos)
    return next
}

internal object OpusCodecs {
    /** Cached in-process Opus decoder name (Android 16/17 ApexCodec), or null on older devices. */
    val inprocOpusDecoder: String? by lazy {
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

    fun createDecoder(mime: String): MediaCodec {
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

/**
 * Per-worker reusable MediaCodec decoder. Keeps a single codec instance alive across all stems
 * of the same (mime, sampleRate, channels) format, flushing and queueing OpusHead CSD between clips
 * to avoid 30+ codec allocations and MediaResourceManager reclamation. Stem PCM lands in
 * off-heap buffers from [alloc] (mmap-backed), growing as needed.
 */
internal class ReusableOpusDecoder(
    private val context: Context?,
    private val floatDecode: Boolean
) {
    private var codec: MediaCodec? = null
    private var configuredMime: String? = null
    private var configuredRate: Int = 0
    private var configuredChannels: Int = 0
    private var pcmEncoding: Int = android.media.AudioFormat.ENCODING_PCM_16BIT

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

        var c = OpusCodecs.createDecoder(mime)
        if (floatDecode) {
            fmt.setInteger(MediaFormat.KEY_PCM_ENCODING, android.media.AudioFormat.ENCODING_PCM_FLOAT)
            try {
                c.configure(fmt, null, null, 0)
            } catch (_: RuntimeException) {
                c.release()
                c = OpusCodecs.createDecoder(mime)
                val freshFmt = ex.getTrackFormat(0)
                c.configure(freshFmt, null, null, 0)
            }
        } else {
            c.configure(fmt, null, null, 0)
        }
        c.start()
        pcmEncoding = android.media.AudioFormat.ENCODING_PCM_16BIT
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
        android.util.Log.d("AWCRadio", "ReusableOpusDecoder decoder=${c.name} pcmEncoding=$pcmEncoding floatReq=$floatDecode")
        return c
    }

    /** Decodes one Ogg Opus entry ([opusBytes]) into an off-heap [ScoreMix.Stem]. */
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
            val isFloat = { pcmEncoding == android.media.AudioFormat.ENCODING_PCM_FLOAT }
            var bps = if (isFloat()) 4 else 2
            // Add small headroom (+4096 stereo samples) so exact-length stems never trigger growDirect
            val initSamples = max(if (expectedFrames > 0) (expectedFrames + 2048) * 2 else 96000, 16384)
            var direct = allocStemBuffer(context, initSamples * bps)
            var outSamples = 0

            val info = MediaCodec.BufferInfo()
            var inputDone = false
            var outputDone = false
            var staleAfterEos = 0
            var idleLoops = 0

            while (!outputDone) {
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
                                direct = growDirect(context, direct, needBytes)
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
                            bps = if (pcmEncoding == android.media.AudioFormat.ENCODING_PCM_FLOAT) 4 else 2
                            val wantBytes = initSamples * bps
                            if (direct.capacity() < wantBytes) {
                                direct = allocStemBuffer(context, wantBytes)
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

            if (outSamples == 0) return ScoreMix.Stem.EMPTY
            val floatOut = isFloat()
            bps = if (floatOut) 4 else 2
            val wantSamples = if (expectedFrames > 0) expectedFrames * 2 else outSamples
            val wantBytes = wantSamples * bps
            if (wantBytes > direct.capacity()) {
                direct = growDirect(context, direct, wantBytes)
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
