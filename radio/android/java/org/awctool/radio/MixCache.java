package org.awctool.radio;

import android.content.Context;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.media.MediaMuxer;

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
 * finished mix in the background to 192 kbps AAC (.m4a) inside getCacheDir()/score_mixes/.
 * Subsequent plays open the cached .m4a directly via CachedMixPlayer with zero mixing wait.
 */
final class MixCache {
    private static final String DIR_NAME = "score_mixes";
    private static final int BITRATE = 192_000;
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

    static File fileFor(Context c, String key) {
        return new File(dir(c), key + ".m4a");
    }

    static File existing(Context c, String key) {
        File f = fileFor(c, key);
        return f.isFile() && f.length() > 2048 ? f : null;
    }

    /** Returns [count, totalBytes] of cached mixes. */
    static long[] stats(Context c) {
        File d = dir(c);
        if (!d.isDirectory()) return new long[]{0, 0};
        File[] files = d.listFiles();
        if (files == null) return new long[]{0, 0};
        long count = 0, bytes = 0;
        for (File f : files) {
            if (f.isFile() && f.getName().endsWith(".m4a")) {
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
            if (!name.endsWith(".m4a")) continue;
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

    /** Queue a background AAC encode of `mix` using already-decoded `stems`. Safe to call repeatedly. */
    static void encodeAsync(Context c, String key, ScoreMix mix, Map<String, short[]> stems) {
        if (c == null || key == null || mix == null || stems == null || stems.isEmpty()) return;
        if (existing(c, key) != null) return;
        if (!inFlight.add(key)) return;
        final Context app = c.getApplicationContext();
        encoder.execute(() -> {
            File outDir = dir(app);
            outDir.mkdirs();
            File dst = fileFor(app, key);
            File tmp = new File(outDir, key + ".m4a.part");
            try {
                if (dst.isFile() && dst.length() > 2048) return;
                AppLog.d("MixCache: encoding " + key + " (" + (mix.totalFrames / ScoreMix.RATE) + "s)");
                encodeToM4a(mix, stems, tmp);
                if (tmp.isFile() && tmp.length() > 2048) {
                    if (dst.exists()) dst.delete();
                    if (!tmp.renameTo(dst)) {
                        AppLog.d("MixCache: rename failed for " + key);
                        tmp.delete();
                    } else {
                        AppLog.d("MixCache: cached " + key + " (" + formatBytes(dst.length()) + ")");
                    }
                } else {
                    AppLog.d("MixCache: output too small for " + key + " (" + tmp.length() + " B)");
                    tmp.delete();
                }
            } catch (Exception e) {
                AppLog.d("MixCache encode failed (" + key + "): " + e);
                tmp.delete();
            } finally {
                inFlight.remove(key);
            }
        });
    }

    private static void encodeToM4a(ScoreMix mix, Map<String, short[]> stems, File outFile) throws Exception {
        MediaFormat fmt = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_AAC, ScoreMix.RATE, 2);
        fmt.setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC);
        fmt.setInteger(MediaFormat.KEY_BIT_RATE, BITRATE);

        MediaCodec codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC);
        MediaMuxer muxer = null;
        boolean muxerStarted = false;
        int trackIdx = -1;
        try {
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            codec.start();
            muxer = new MediaMuxer(outFile.getAbsolutePath(), MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4);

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
                            mix.mixChunk(posFrame, count, stems, mixBuf, outPcm, 1.0f);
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

                // Drain all available encoded AAC packets on each pass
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
