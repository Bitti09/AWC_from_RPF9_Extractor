package org.awctool.radio;

import android.content.Context;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.media.MediaMuxer;
import android.os.Build;
import android.util.Range;

import java.io.File;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * On-device disk cache for live-mixed interactive score pieces.
 * After ScoreMixPlayer decodes a piece's stems on first play, MixCache encodes the
 * finished mix in the background inside getCacheDir()/score_mixes/:
 * - Android 10+ (API 29+): 192 kbps Opus (complexity 10) in Ogg (.ogg), matching Windows awc_score.py
 * - Android 7-9 (API 24-28) or fallback: 256 kbps AAC-LC (.m4a)
 * Subsequent plays open the cached file directly via CachedMixPlayer with zero mixing wait.
 */
final class MixCache {
    private static final String DIR_NAME = "score_mixes";
    private static final int OPUS_BITRATE = 192_000;
    private static final int OPUS_COMPLEXITY = 10;
    private static final int AAC_BITRATE = 256_000;
    private static final int CHUNK_FRAMES = 2048;

    private static final Set<String> inFlight = ConcurrentHashMap.newKeySet();
    private static final ExecutorService encoder = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ScoreMixCacheEnc");
        t.setDaemon(true);
        t.setPriority(Thread.NORM_PRIORITY - 1);
        return t;
    });

    static int inFlightCount() {
        return inFlight.size();
    }

    static File dir(Context c) {
        return new File(c.getCacheDir(), DIR_NAME);
    }

    static String keyFor(Pack pack, String trackKey) {
        String sig = pack != null && pack.sig != null && !pack.sig.isEmpty()
                ? pack.sig.substring(0, Math.min(8, pack.sig.length()))
                : "v1";
        String raw = sig + "_" + trackKey;
        StringBuilder sb = new StringBuilder(raw.length());
        for (int i = 0; i < raw.length(); i++) {
            char ch = raw.charAt(i);
            sb.append((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')
                    || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-' ? ch : '_');
        }
        return sb.toString();
    }

    private static boolean isCacheFile(String name) {
        return name.endsWith(".ogg") || name.endsWith(".m4a");
    }

    static File fileFor(Context c, String key, String ext) {
        return new File(dir(c), key + ext);
    }

    static File existing(Context c, String key) {
        File ogg = fileFor(c, key, ".ogg");
        if (ogg.isFile() && ogg.length() > 2048) return ogg;
        File m4a = fileFor(c, key, ".m4a");
        if (m4a.isFile() && m4a.length() > 2048) return m4a;
        return null;
    }

    /** Returns [count, totalBytes] of cached mixes. */
    static long[] stats(Context c) {
        File d = dir(c);
        if (!d.isDirectory()) return new long[]{0, 0};
        File[] files = d.listFiles();
        if (files == null) return new long[]{0, 0};
        long count = 0, bytes = 0;
        for (File f : files) {
            if (f.isFile() && isCacheFile(f.getName())) {
                count++;
                bytes += f.length();
            }
        }
        return new long[]{count, bytes};
    }

    static int clear(Context c) {
        File d = dir(c);
        if (!d.isDirectory()) return 0;
        File[] files = d.listFiles();
        if (files == null) return 0;
        int n = 0;
        for (File f : files) {
            if (f.isFile() && f.delete()) n++;
        }
        return n;
    }

    /** Delete cached mixes whose pack sig prefix no longer matches any loaded score pack. */
    static int pruneStale(Context c, List<Library.Station> scores) {
        if (c == null || scores == null || scores.isEmpty()) return 0;
        File d = dir(c);
        if (!d.isDirectory()) return 0;
        File[] files = d.listFiles();
        if (files == null || files.length == 0) return 0;
        Set<String> validPrefixes = new HashSet<>();
        for (Library.Station s : scores) {
            if (s.pack == null) continue;
            String sig = s.pack.sig != null && !s.pack.sig.isEmpty()
                    ? s.pack.sig.substring(0, Math.min(8, s.pack.sig.length()))
                    : "v1";
            validPrefixes.add(sig + "_");
        }
        if (validPrefixes.isEmpty()) return 0;
        int removed = 0;
        for (File f : files) {
            if (!f.isFile()) continue;
            String name = f.getName();
            if (!isCacheFile(name)) continue;
            boolean keep = false;
            for (String pfx : validPrefixes) {
                if (name.startsWith(pfx)) {
                    keep = true;
                    break;
                }
            }
            if (!keep && f.delete()) removed++;
        }
        if (removed > 0) AppLog.d("MixCache: pruned " + removed + " stale cached mix(es)");
        return removed;
    }

    static String formatBytes(long bytes) {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return String.format(Locale.US, "%.1f KB", bytes / 1024.0);
        if (bytes < 1024L * 1024 * 1024) return String.format(Locale.US, "%.1f MB", bytes / (1024.0 * 1024.0));
        return String.format(Locale.US, "%.2f GB", bytes / (1024.0 * 1024.0 * 1024.0));
    }

    /** Queue a background encode of `mix` using already-decoded `stems`. Safe to call repeatedly. */
    static void encodeAsync(Context c, String key, ScoreMix mix, Map<String, ScoreMix.Stem> stems) {
        if (c == null || key == null || mix == null || stems == null || stems.isEmpty()) return;
        if (existing(c, key) != null) return;
        if (!inFlight.add(key)) return;
        final Context app = c.getApplicationContext();
        encoder.execute(() -> {
            File outDir = dir(app);
            outDir.mkdirs();
            File tmp = null;
            try {
                if (existing(app, key) != null) return;
                boolean encoded = false;
                String ext = ".m4a";
                if (Build.VERSION.SDK_INT >= 29) {
                    ext = ".ogg";
                    tmp = new File(outDir, key + ".ogg.part");
                    try {
                        AppLog.d("MixCache: encoding Opus " + key + " (" + (mix.totalFrames / ScoreMix.RATE) + "s)");
                        encodeToFile(mix, stems, tmp, true);
                        encoded = tmp.isFile() && tmp.length() > 2048;
                    } catch (Exception e) {
                        AppLog.d("MixCache Opus encode failed, falling back to AAC (" + key + "): " + e);
                        tmp.delete();
                        encoded = false;
                    }
                }
                if (!encoded) {
                    ext = ".m4a";
                    tmp = new File(outDir, key + ".m4a.part");
                    AppLog.d("MixCache: encoding AAC " + key + " (" + (mix.totalFrames / ScoreMix.RATE) + "s)");
                    encodeToFile(mix, stems, tmp, false);
                    encoded = tmp.isFile() && tmp.length() > 2048;
                }
                if (encoded) {
                    File dst = fileFor(app, key, ext);
                    if (dst.exists()) dst.delete();
                    if (!tmp.renameTo(dst)) {
                        AppLog.d("MixCache: rename failed for " + key);
                        tmp.delete();
                    } else {
                        AppLog.d("MixCache: cached " + dst.getName() + " (" + formatBytes(dst.length()) + ")");
                    }
                } else {
                    AppLog.d("MixCache: output too small for " + key + " (" + (tmp != null ? tmp.length() : 0) + " B)");
                    if (tmp != null) tmp.delete();
                }
            } catch (Exception e) {
                AppLog.d("MixCache encode failed (" + key + "): " + e);
                if (tmp != null) tmp.delete();
            } finally {
                inFlight.remove(key);
            }
        });
    }

    private static void encodeToFile(ScoreMix mix, Map<String, ScoreMix.Stem> stems, File outFile, boolean opus) throws Exception {
        String mime = opus ? MediaFormat.MIMETYPE_AUDIO_OPUS : MediaFormat.MIMETYPE_AUDIO_AAC;
        MediaFormat fmt = MediaFormat.createAudioFormat(mime, ScoreMix.RATE, 2);
        fmt.setInteger(MediaFormat.KEY_BIT_RATE, opus ? OPUS_BITRATE : AAC_BITRATE);
        if (!opus) {
            fmt.setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC);
        }

        MediaCodec codec = MediaCodec.createEncoderByType(mime);
        if (opus) {
            try {
                MediaCodecInfo.CodecCapabilities caps = codec.getCodecInfo().getCapabilitiesForType(mime);
                MediaCodecInfo.EncoderCapabilities ec = caps != null ? caps.getEncoderCapabilities() : null;
                if (ec != null) {
                    Range<Integer> range = ec.getComplexityRange();
                    if (range != null) {
                        int cplx = Math.max(range.getLower(), Math.min(OPUS_COMPLEXITY, range.getUpper()));
                        fmt.setInteger(MediaFormat.KEY_COMPLEXITY, cplx);
                    }
                }
            } catch (RuntimeException ignored) {
            }
        }

        MediaMuxer muxer = null;
        boolean muxerStarted = false;
        int trackIdx = -1;
        try {
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            codec.start();
            int muxFmt = (opus && Build.VERSION.SDK_INT >= 29)
                    ? MediaMuxer.OutputFormat.MUXER_OUTPUT_OGG
                    : MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4;
            muxer = new MediaMuxer(outFile.getAbsolutePath(), muxFmt);

            float[] mixBuf = new float[CHUNK_FRAMES * 2];
            short[] outPcm = new short[CHUNK_FRAMES * 2];
            byte[] pcmBytes = new byte[CHUNK_FRAMES * 4];
            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();

            long posFrame = 0;
            boolean inputDone = false;
            boolean outputDone = false;
            int staleAfterEos = 0;

            while (!outputDone) {
                if (!inputDone) {
                    int inIdx = codec.dequeueInputBuffer(10000);
                    if (inIdx >= 0) {
                        ByteBuffer inBuf = codec.getInputBuffer(inIdx);
                        if (posFrame >= mix.totalFrames) {
                            codec.queueInputBuffer(inIdx, 0, 0,
                                    posFrame * 1_000_000L / ScoreMix.RATE,
                                    MediaCodec.BUFFER_FLAG_END_OF_STREAM);
                            inputDone = true;
                        } else {
                            int maxFrames = Math.min(CHUNK_FRAMES, inBuf.capacity() / 4);
                            int count = (int) Math.min(maxFrames, mix.totalFrames - posFrame);
                            mix.mixChunkPcm16(posFrame, count, stems, mixBuf, outPcm);
                            int nBytes = count * 4;
                            inBuf.clear();
                            ByteBuffer.wrap(pcmBytes, 0, nBytes).order(ByteOrder.LITTLE_ENDIAN)
                                    .asShortBuffer().put(outPcm, 0, count * 2);
                            inBuf.put(pcmBytes, 0, nBytes);
                            long ptsUs = posFrame * 1_000_000L / ScoreMix.RATE;
                            codec.queueInputBuffer(inIdx, 0, nBytes, ptsUs, 0);
                            posFrame += count;
                        }
                    }
                }

                // Drain all available encoded packets on each pass
                while (!outputDone) {
                    int outIdx = codec.dequeueOutputBuffer(info, inputDone ? 10000 : 0);
                    if (outIdx == MediaCodec.INFO_TRY_AGAIN_LATER) {
                        if (inputDone && ++staleAfterEos > 200) outputDone = true;
                        break;
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        if (!muxerStarted) {
                            trackIdx = muxer.addTrack(codec.getOutputFormat());
                            muxer.start();
                            muxerStarted = true;
                        }
                    } else if (outIdx >= 0) {
                        staleAfterEos = 0;
                        ByteBuffer ob = codec.getOutputBuffer(outIdx);
                        if (ob != null && info.size > 0 && (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0 && muxerStarted) {
                            ob.position(info.offset);
                            ob.limit(info.offset + info.size);
                            muxer.writeSampleData(trackIdx, ob, info);
                        }
                        codec.releaseOutputBuffer(outIdx, false);
                        if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            outputDone = true;
                        }
                    }
                }
            }
        } finally {
            try {
                codec.stop();
            } catch (RuntimeException ignored) {
            }
            try {
                codec.release();
            } catch (RuntimeException ignored) {
            }
            if (muxer != null) {
                if (muxerStarted) {
                    try {
                        muxer.stop();
                    } catch (RuntimeException ignored) {
                    }
                }
                try {
                    muxer.release();
                } catch (RuntimeException ignored) {
                }
            }
        }
    }
}
