package org.awctool.radio;

import org.json.JSONArray;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Timeline recipe for a live-mixed interactive score piece (matching awc_score.py).
 * Pure Java (no Android imports) so the mixing math can be unit-tested directly on the JVM.
 */
final class ScoreMix {
    static final int RATE = 48000;
    private static final int DECLICK_FRAMES = 240;         // 5 ms de-click fade-out when cut mid-waveform
    private static final int CUT_TOLERANCE = 480;          // 10 ms tolerance matching awc_score._clip_pcm
    private static final float LIMIT = 0.95f * 32767.0f;   // -0.45 dBFS safety limiter ceiling

    static final class Clip {
        final String stem;
        final long startFrame;
        final long durFrames;
        final boolean loop;
        final float gain;
        final int fadeInFrames;
        final int stemFrames;

        Clip(String stem, long startFrame, long durFrames, boolean loop, float gain, int fadeInFrames, int stemFrames) {
            this.stem = stem;
            this.startFrame = startFrame;
            this.durFrames = durFrames;
            this.loop = loop;
            this.gain = gain;
            this.fadeInFrames = fadeInFrames;
            this.stemFrames = stemFrames;
        }

        long endFrame() {
            return startFrame + (loop ? durFrames : Math.min(durFrames, stemFrames));
        }
    }

    final long totalFrames;
    final List<Clip> clips;

    ScoreMix(double durationSec, List<Clip> clips) {
        this.clips = clips;
        long maxEnd = Math.round(durationSec * RATE);
        for (Clip c : clips) {
            long e = c.endFrame();
            if (e > maxEnd) maxEnd = e;
        }
        this.totalFrames = maxEnd;
    }

    static ScoreMix parse(double durationSec, JSONArray arr) throws Exception {
        List<Clip> list = new ArrayList<>(arr.length());
        for (int i = 0; i < arr.length(); i++) {
            JSONArray c = arr.getJSONArray(i);
            list.add(new Clip(
                    c.getString(0),
                    c.getLong(1),
                    c.getLong(2),
                    c.getInt(3) != 0,
                    (float) c.getDouble(4),
                    c.getInt(5),
                    c.getInt(6)
            ));
        }
        return new ScoreMix(durationSec, list);
    }

    /** Unique stem paths -> expected frame count (max seen across clips). */
    Map<String, Integer> uniqueStems() {
        Map<String, Integer> out = new LinkedHashMap<>();
        for (Clip c : clips) {
            Integer prev = out.get(c.stem);
            if (prev == null || c.stemFrames > prev) out.put(c.stem, c.stemFrames);
        }
        return out;
    }

    /**
     * Render `count` stereo frames starting at `posFrame` into `outPcm` (interleaved 16-bit stereo, length >= count * 2),
     * using `mixBuf` (float[count * 2] scratch buffer) and decoded stereo stems in `stems`.
     */
    void mixChunk(long posFrame, int count, Map<String, short[]> stems, float[] mixBuf, short[] outPcm, float volume) {
        int samples = count * 2;
        for (int i = 0; i < samples; i++) mixBuf[i] = 0f;

        long chunkEnd = posFrame + count;
        for (int ci = 0; ci < clips.size(); ci++) {
            Clip c = clips.get(ci);
            long clipEnd = c.endFrame();
            if (clipEnd <= posFrame || c.startFrame >= chunkEnd) continue;

            short[] pcm = stems.get(c.stem);
            if (pcm == null || pcm.length < 2) continue;
            int pcmFrames = pcm.length / 2;

            long f0 = Math.max(posFrame, c.startFrame);
            long f1 = Math.min(chunkEnd, clipEnd);
            long clipLen = clipEnd - c.startFrame;

            int fadeIn = Math.min(c.fadeInFrames, (int) (clipLen / 2));
            boolean cut;
            if (c.loop) {
                long rem = clipLen % pcmFrames;
                cut = Math.min(rem, pcmFrames - rem) > CUT_TOLERANCE;
            } else {
                cut = (pcmFrames - clipLen) > CUT_TOLERANCE;
            }
            int fadeOut = cut ? Math.min(DECLICK_FRAMES, (int) clipLen) : 0;

            float baseGain = c.gain;
            for (long f = f0; f < f1; f++) {
                long rel = f - c.startFrame;
                int srcFrame;
                if (c.loop) {
                    srcFrame = (int) (rel % pcmFrames);
                } else {
                    if (rel >= pcmFrames) break;
                    srcFrame = (int) rel;
                }

                float g = baseGain;
                if (fadeIn > 0 && rel < fadeIn) {
                    g *= (float) (rel + 1) / (float) fadeIn;
                }
                if (fadeOut > 0 && rel >= clipLen - fadeOut) {
                    long left = clipLen - rel;
                    g *= (float) left / (float) fadeOut;
                }

                int outIdx = (int) (f - posFrame) * 2;
                int srcIdx = srcFrame * 2;
                mixBuf[outIdx] += pcm[srcIdx] * g;
                mixBuf[outIdx + 1] += pcm[srcIdx + 1] * g;
            }
        }

        // Apply master volume + smooth 0.95 safety limiter (never hard-clips)
        for (int i = 0; i < samples; i++) {
            float v = mixBuf[i];
            float av = Math.abs(v);
            if (av > LIMIT) {
                float excess = (av - LIMIT) / (32767.0f - LIMIT);
                float limited = LIMIT + (32767.0f - LIMIT) * (float) Math.tanh(excess);
                v = v < 0 ? -limited : limited;
            }
            v *= volume;
            if (v > 32767f) v = 32767f;
            else if (v < -32768f) v = -32768f;
            outPcm[i] = (short) Math.round(v);
        }
    }
}
