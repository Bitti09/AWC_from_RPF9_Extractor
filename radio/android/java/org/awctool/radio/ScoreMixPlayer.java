package org.awctool.radio;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.media.MediaCodec;
import android.media.MediaDataSource;
import android.media.MediaExtractor;
import android.media.MediaFormat;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Real-time on-device stem mixer for interactive score pieces (implements Episodes.Player).
 * Reads each unique raw Ogg Opus stem via positional Pack.read(), decodes in parallel via
 * Android MediaExtractor + MediaCodec into 48 kHz stereo PCM, and streams live-mixed chunks
 * to an AudioTrack with exact looping, fades, signed headroom gain, and 0.95 safety limiting.
 */
final class ScoreMixPlayer implements Episodes.Player {
    private static final int CHUNK_FRAMES = 2048;

    private final Pack pack;
    private final ScoreMix mix;
    private final int usage;
    private final Context cacheCtx;
    private final String cacheKey;

    private volatile boolean prepared, failed, finished, released, playing;
    private volatile float volume = 1f;
    private volatile long curFrame = 0;
    private volatile long pendingSeek = -1;
    private final AtomicInteger decodedCount = new AtomicInteger(0);
    private final int totalStems;

    private final Object stateLock = new Object();
    private Map<String, short[]> stems;
    private AudioTrack track;
    private Thread prepThread;
    private Thread renderThread;

    ScoreMixPlayer(Pack pack, ScoreMix mix, int usage, Context cacheCtx, String cacheKey) {
        this.pack = pack;
        this.mix = mix;
        this.usage = usage;
        this.cacheCtx = cacheCtx != null ? cacheCtx.getApplicationContext() : null;
        this.cacheKey = cacheKey;
        this.totalStems = mix.uniqueStems().size();
        prepThread = new Thread(this::prepareStems, "ScoreMixPrep");
        prepThread.setDaemon(true);
        prepThread.start();
    }

    @Override
    public int loadingDone() {
        return prepared ? 0 : decodedCount.get();
    }

    @Override
    public int loadingTotal() {
        return prepared ? 0 : totalStems;
    }

    private void prepareStems() {
        ExecutorService pool = null;
        try {
            Map<String, Integer> wanted = mix.uniqueStems();
            ConcurrentHashMap<String, short[]> decoded = new ConcurrentHashMap<>(wanted.size() * 2);
            int workers = Math.max(1, Math.min(4, Math.min(wanted.size(), Runtime.getRuntime().availableProcessors())));
            if (workers == 1) {
                for (Map.Entry<String, Integer> e : wanted.entrySet()) {
                    if (released) return;
                    decodeOne(e.getKey(), e.getValue(), decoded);
                }
            } else {
                pool = Executors.newFixedThreadPool(workers);
                List<Future<?>> futures = new ArrayList<>(wanted.size());
                for (Map.Entry<String, Integer> e : wanted.entrySet()) {
                    final String key = e.getKey();
                    final int exp = e.getValue();
                    futures.add(pool.submit(() -> {
                        if (!released) decodeOne(key, exp, decoded);
                    }));
                }
                for (Future<?> f : futures) {
                    if (released) return;
                    f.get();
                }
            }
            if (released) return;
            if (decoded.isEmpty()) {
                AppLog.d("ScoreMixPlayer: no stems decoded");
                failed = true;
                return;
            }
            int minBuf = AudioTrack.getMinBufferSize(
                    ScoreMix.RATE,
                    AudioFormat.CHANNEL_OUT_STEREO,
                    AudioFormat.ENCODING_PCM_16BIT);
            int bufBytes = Math.max(minBuf * 2, CHUNK_FRAMES * 4 * 4);
            AudioTrack at = new AudioTrack.Builder()
                    .setAudioAttributes(new AudioAttributes.Builder()
                            .setUsage(usage)
                            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                            .build())
                    .setAudioFormat(new AudioFormat.Builder()
                            .setSampleRate(ScoreMix.RATE)
                            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                            .build())
                    .setBufferSizeInBytes(bufBytes)
                    .setTransferMode(AudioTrack.MODE_STREAM)
                    .build();
            synchronized (stateLock) {
                if (released) {
                    at.release();
                    return;
                }
                this.stems = decoded;
                this.track = at;
                this.prepared = true;
            }
            if (cacheCtx != null && cacheKey != null) {
                MixCache.encodeAsync(cacheCtx, cacheKey, mix, decoded);
            }
        } catch (Exception e) {
            AppLog.d("ScoreMixPlayer prepare failed: " + e);
            failed = true;
            release();
        } finally {
            if (pool != null) pool.shutdownNow();
        }
    }

    private void decodeOne(String stemKey, int expectedFrames, Map<String, short[]> decoded) {
        try {
            byte[] opus = pack.read(stemKey);
            if (released) return;
            short[] pcm = decodeOpusBytes(opus, expectedFrames);
            if (!released && pcm != null) {
                decoded.put(stemKey, pcm);
            }
        } catch (Exception e) {
            AppLog.d("ScoreMixPlayer stem decode failed (" + stemKey + "): " + e);
        } finally {
            decodedCount.incrementAndGet();
        }
    }

    private static final class ByteArraySource extends MediaDataSource {
        private final byte[] data;

        ByteArraySource(byte[] data) {
            this.data = data;
        }

        @Override
        public int readAt(long position, byte[] buffer, int offset, int size) {
            if (position >= data.length) return -1;
            int avail = (int) Math.min(size, data.length - position);
            System.arraycopy(data, (int) position, buffer, offset, avail);
            return avail;
        }

        @Override
        public long getSize() {
            return data.length;
        }

        @Override
        public void close() {
        }
    }

    private short[] decodeOpusBytes(byte[] opusBytes, int expectedFrames) throws Exception {
        MediaExtractor ex = new MediaExtractor();
        MediaCodec codec = null;
        try {
            ex.setDataSource(new ByteArraySource(opusBytes));
            if (ex.getTrackCount() <= 0) return new short[0];
            ex.selectTrack(0);
            MediaFormat fmt = ex.getTrackFormat(0);
            String mime = fmt.getString(MediaFormat.KEY_MIME);
            int channels = fmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)
                    ? fmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT) : 2;
            codec = MediaCodec.createDecoderByType(mime);
            codec.configure(fmt, null, null, 0);
            codec.start();

            int initCap = Math.max(expectedFrames > 0 ? expectedFrames * 2 : 96000, 16384);
            short[] out = new short[initCap];
            int outLen = 0;

            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            boolean inputDone = false;
            boolean outputDone = false;
            int staleAfterEos = 0;
            int idleLoops = 0;

            while (!outputDone && !released) {
                boolean progressed = false;
                if (!inputDone) {
                    int inIdx = codec.dequeueInputBuffer(10000);
                    if (inIdx >= 0) {
                        progressed = true;
                        ByteBuffer inBuf = codec.getInputBuffer(inIdx);
                        int n = ex.readSampleData(inBuf, 0);
                        if (n < 0) {
                            codec.queueInputBuffer(inIdx, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
                            inputDone = true;
                        } else {
                            long pts = ex.getSampleTime();
                            codec.queueInputBuffer(inIdx, 0, n, pts < 0 ? 0 : pts, 0);
                            ex.advance();
                        }
                    }
                }
                int outIdx = codec.dequeueOutputBuffer(info, 10000);
                if (outIdx >= 0) {
                    progressed = true;
                    staleAfterEos = 0;
                    if (info.size > 0) {
                        ByteBuffer ob = codec.getOutputBuffer(outIdx);
                        if (ob != null) {
                            ob.position(info.offset);
                            ob.limit(info.offset + info.size);
                            ob.order(ByteOrder.LITTLE_ENDIAN);
                            int rawSamples = info.size / 2;
                            int stereoSamples = (channels == 1) ? rawSamples * 2 : rawSamples;
                            if (outLen + stereoSamples > out.length) {
                                int newCap = Math.max(out.length * 2, outLen + stereoSamples);
                                out = Arrays.copyOf(out, newCap);
                            }
                            if (channels == 1) {
                                for (int i = 0; i < rawSamples; i++) {
                                    short s = ob.getShort();
                                    out[outLen++] = s;
                                    out[outLen++] = s;
                                }
                            } else {
                                ob.asShortBuffer().get(out, outLen, rawSamples);
                                outLen += rawSamples;
                            }
                        }
                    }
                    codec.releaseOutputBuffer(outIdx, false);
                    if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                        outputDone = true;
                    }
                } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    progressed = true;
                    MediaFormat ofmt = codec.getOutputFormat();
                    if (ofmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                        channels = ofmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
                    }
                } else if (inputDone) {
                    // Guard against decoders that omit EOS flag after flushing last Opus frame
                    if (++staleAfterEos > 40) break;
                }
                if (progressed) idleLoops = 0;
                else if (++idleLoops > 200) break;
            }

            int wantSamples = expectedFrames > 0 ? expectedFrames * 2 : outLen;
            if (outLen != wantSamples) {
                return Arrays.copyOf(out, wantSamples);
            }
            return out;
        } finally {
            if (codec != null) {
                try {
                    codec.stop();
                } catch (RuntimeException ignored) {
                }
                try {
                    codec.release();
                } catch (RuntimeException ignored) {
                }
            }
            try {
                ex.release();
            } catch (RuntimeException ignored) {
            }
        }
    }

    private void renderLoop() {
        float[] mixBuf = new float[CHUNK_FRAMES * 2];
        short[] outPcm = new short[CHUNK_FRAMES * 2];
        try {
            while (!released) {
                long sk = pendingSeek;
                if (sk >= 0) {
                    pendingSeek = -1;
                    curFrame = Math.max(0, Math.min(sk, mix.totalFrames));
                    finished = false;
                    AudioTrack at = track;
                    if (at != null) {
                        try {
                            at.pause();
                            at.flush();
                            if (playing) at.play();
                        } catch (RuntimeException ignored) {
                        }
                    }
                }

                if (!playing || finished) {
                    try {
                        Thread.sleep(20);
                    } catch (InterruptedException ignored) {
                    }
                    continue;
                }

                long pos = curFrame;
                if (pos >= mix.totalFrames) {
                    finished = true;
                    playing = false;
                    continue;
                }

                int count = (int) Math.min(CHUNK_FRAMES, mix.totalFrames - pos);
                Map<String, short[]> s = stems;
                AudioTrack at = track;
                if (s == null || at == null || released) break;

                mix.mixChunk(pos, count, s, mixBuf, outPcm, volume);
                int written = at.write(outPcm, 0, count * 2);
                if (written < 0) {
                    AppLog.d("ScoreMixPlayer AudioTrack.write error " + written);
                    failed = true;
                    break;
                }
                if (pendingSeek < 0) {
                    curFrame = pos + count;
                }
            }
        } catch (Exception e) {
            if (!released) {
                AppLog.d("ScoreMixPlayer render error: " + e);
                failed = true;
            }
        }
    }

    @Override
    public boolean isPrepared() {
        return prepared && !failed && !released;
    }

    @Override
    public boolean isFailed() {
        return failed;
    }

    @Override
    public boolean isFinished() {
        return finished;
    }

    @Override
    public void startAt(double posSec, float volume) {
        synchronized (stateLock) {
            if (released || track == null) return;
            this.volume = volume;
            this.curFrame = Math.max(0, Math.min(Math.round(posSec * ScoreMix.RATE), mix.totalFrames));
            this.pendingSeek = -1;
            this.finished = false;
            this.playing = true;
            try {
                track.play();
            } catch (RuntimeException e) {
                failed = true;
                return;
            }
            if (renderThread == null) {
                renderThread = new Thread(this::renderLoop, "ScoreMixRender");
                renderThread.setDaemon(true);
                renderThread.start();
            }
        }
    }

    @Override
    public void seekTo(double posSec) {
        long target = Math.max(0, Math.min(Math.round(posSec * ScoreMix.RATE), mix.totalFrames));
        curFrame = target;
        pendingSeek = target;
        finished = false;
    }

    @Override
    public void pause() {
        synchronized (stateLock) {
            playing = false;
            if (track != null && !released) {
                try {
                    track.pause();
                } catch (RuntimeException ignored) {
                }
            }
        }
    }

    @Override
    public void resume() {
        synchronized (stateLock) {
            if (released || track == null) return;
            playing = true;
            try {
                track.play();
            } catch (RuntimeException e) {
                failed = true;
            }
            if (renderThread == null) {
                renderThread = new Thread(this::renderLoop, "ScoreMixRender");
                renderThread.setDaemon(true);
                renderThread.start();
            }
        }
    }

    @Override
    public double position() {
        return curFrame / (double) ScoreMix.RATE;
    }

    @Override
    public void setVolume(float volume) {
        this.volume = volume;
    }

    @Override
    public void release() {
        synchronized (stateLock) {
            released = true;
            playing = false;
            if (track != null) {
                try {
                    track.stop();
                } catch (RuntimeException ignored) {
                }
                try {
                    track.release();
                } catch (RuntimeException ignored) {
                }
                track = null;
            }
            stems = null;
        }
    }
}
