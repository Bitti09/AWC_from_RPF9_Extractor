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
    private static final float LIMIT = 0.95f;              // -0.45 dBFS stereo-linked safety limiter ceiling
    private static final float HEADROOM = 1.0f - LIMIT;
    private static final float INV_32768 = 1.0f / 32768.0f;

    /** Decoded stereo stem PCM: either 16-bit signed (default, half RAM) or 32-bit float (optional full-float path). */
    static final class Stem {
        final short[] pcm16;
        final float[] pcm32;
        final int frames;

        Stem(short[] pcm16) {
            this.pcm16 = pcm16;
            this.pcm32 = null;
            this.frames = pcm16 != null ? pcm16.length / 2 : 0;
        }

        Stem(float[] pcm32) {
            this.pcm16 = null;
            this.pcm32 = pcm32;
            this.frames = pcm32 != null ? pcm32.length / 2 : 0;
        }
    }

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
     * Render `count` stereo frames starting at `posFrame` into `outFloat` (interleaved 32-bit float stereo
     * in [-1.0, +1.0], length >= count * 2) with stereo-linked 0.95 tanh safety limiting.
     */
    void mixChunkFloat(long posFrame, int count, Map<String, Stem> stems, float[] outFloat) {
        int samples = count * 2;
        for (int i = 0; i < samples; i++) outFloat[i] = 0f;

        long chunkEnd = posFrame + count;
        for (int ci = 0; ci < clips.size(); ci++) {
            Clip c = clips.get(ci);
            long clipEnd = c.endFrame();
            if (clipEnd <= posFrame || c.startFrame >= chunkEnd) continue;

            Stem stem = stems.get(c.stem);
            if (stem == null || stem.frames < 1) continue;
            int pcmFrames = stem.frames;
            short[] p16 = stem.pcm16;
            float[] p32 = stem.pcm32;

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

            float baseGain = (p32 != null) ? c.gain : (c.gain * INV_32768);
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
                if (p32 != null) {
                    outFloat[outIdx] += p32[srcIdx] * g;
                    outFloat[outIdx + 1] += p32[srcIdx + 1] * g;
                } else {
                    outFloat[outIdx] += p16[srcIdx] * g;
                    outFloat[outIdx + 1] += p16[srcIdx + 1] * g;
                }
            }
        }

        // Stereo-linked smooth 0.95 safety limiter (preserves L/R imaging, never hard-clips)
        for (int i = 0; i < samples; i += 2) {
            float l = outFloat[i];
            float r = outFloat[i + 1];
            float peak = Math.max(Math.abs(l), Math.abs(r));
            if (peak > LIMIT) {
                float excess = (peak - LIMIT) / HEADROOM;
                float limited = LIMIT + HEADROOM * (float) Math.tanh(excess);
                float scale = limited / peak;
                outFloat[i] = l * scale;
                outFloat[i + 1] = r * scale;
            }
        }
    }

    /**
     * Render `count` stereo frames into 16-bit interleaved PCM `outPcm` (used by MixCache MediaCodec input).
     */
    void mixChunkPcm16(long posFrame, int count, Map<String, Stem> stems, float[] mixBuf, short[] outPcm) {
        mixChunkFloat(posFrame, count, stems, mixBuf);
        int samples = count * 2;
        for (int i = 0; i < samples; i++) {
            float v = mixBuf[i] * 32767.0f;
            if (v > 32767f) v = 32767f;
            else if (v < -32768f) v = -32768f;
            outPcm[i] = (short) Math.round(v);
        }
    }
}
