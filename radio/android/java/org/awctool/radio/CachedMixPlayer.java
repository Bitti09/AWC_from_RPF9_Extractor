package org.awctool.radio;

import android.media.AudioAttributes;
import android.media.MediaPlayer;
import android.os.Build;

import java.io.File;

/** Plays a cached .m4a score mix directly via MediaPlayer (zero mixing wait). */
final class CachedMixPlayer implements Episodes.Player {
    private MediaPlayer mp;
    private boolean prepared, failed, finished, seeking, wantStart, released;
    private double seekTarget;
    private final String name;

    CachedMixPlayer(File file, int usage) {
        this.name = file.getName();
        try {
            mp = new MediaPlayer();
            mp.setAudioAttributes(new AudioAttributes.Builder()
                    .setUsage(usage)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build());
            mp.setDataSource(file.getAbsolutePath());
            mp.setVolume(0f, 0f);
            mp.setOnPreparedListener(m -> prepared = true);
            mp.setOnCompletionListener(m -> finished = true);
            mp.setOnErrorListener((m, what, extra) -> {
                AppLog.d("CachedMixPlayer error " + what + "/" + extra + " in " + name);
                failed = true;
                return true;
            });
            mp.setOnSeekCompleteListener(m -> {
                seeking = false;
                if (wantStart && !released) {
                    wantStart = false;
                    try {
                        m.start();
                    } catch (RuntimeException e) {
                        failed = true;
                    }
                }
            });
            mp.prepareAsync();
        } catch (Exception e) {
            AppLog.d("CachedMixPlayer cannot open " + name + ": " + e);
            failed = true;
            release();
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
        if (mp == null) return;
        try {
            mp.setVolume(volume, volume);
            if (posSec > 0.4) {
                wantStart = true;
                seek(posSec);
            } else {
                mp.start();
            }
        } catch (RuntimeException e) {
            failed = true;
        }
    }

    private void seek(double posSec) {
        seeking = true;
        seekTarget = posSec;
        finished = false;
        int ms = (int) (posSec * 1000);
        if (Build.VERSION.SDK_INT >= 26) mp.seekTo(ms, MediaPlayer.SEEK_CLOSEST);
        else mp.seekTo(ms);
    }

    @Override
    public void seekTo(double posSec) {
        if (mp == null) return;
        try {
            seek(posSec);
        } catch (RuntimeException e) {
            failed = true;
        }
    }

    @Override
    public void pause() {
        wantStart = false;
        if (mp == null) return;
        try {
            if (mp.isPlaying()) mp.pause();
        } catch (RuntimeException ignored) {
        }
    }

    @Override
    public void resume() {
        if (mp == null) return;
        if (seeking) {
            wantStart = true;
            return;
        }
        try {
            mp.start();
        } catch (RuntimeException e) {
            failed = true;
        }
    }

    @Override
    public double position() {
        if (mp == null) return 0;
        if (seeking) return seekTarget;
        try {
            return mp.getCurrentPosition() / 1000.0;
        } catch (RuntimeException e) {
            return 0;
        }
    }

    @Override
    public void setVolume(float volume) {
        if (mp == null) return;
        try {
            mp.setVolume(volume, volume);
        } catch (RuntimeException ignored) {
        }
    }

    @Override
    public void release() {
        released = true;
        if (mp != null) {
            try {
                mp.release();
            } catch (RuntimeException ignored) {
            }
            mp = null;
        }
    }
}
