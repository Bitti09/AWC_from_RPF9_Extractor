package org.awctool.radio

import android.content.Context
import android.net.Uri
import android.os.Handler
import android.os.Looper
import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import java.io.File

/**
 * Jetpack Media3 ExoPlayer implementation of Engine.Player and Episodes.Player.
 * Uses 32-bit float DefaultAudioSink (AudioConfig.createRenderersFactory), plays AWCPACK1
 * entries directly via PackDataSource or cached mixes (.wav 32-bit float / .ogg / .m4a)
 * with zero re-encoding.
 */
@OptIn(UnstableApi::class)
internal class Media3PackPlayer private constructor(
    context: Context,
    private val name: String,
    usage: Int,
    pack: Pack?,
    entry: Pack.Entry?,
    file: File?
) : Engine.Player, Episodes.Player {

    private val appCtx = context.applicationContext
    private val mainHandler = Handler(Looper.getMainLooper())

    @Volatile private var player: ExoPlayer? = null
    @Volatile private var prepared = false
    @Volatile private var failed = false
    @Volatile private var finished = false
    @Volatile private var released = false
    @Volatile private var currentPosSec = 0.0

    constructor(context: Context, pack: Pack, path: String, usage: Int) : this(
        context,
        path,
        usage,
        pack,
        pack.entry(path),
        null
    )

    constructor(context: Context, file: File, usage: Int) : this(
        context,
        file.name,
        usage,
        null,
        null,
        file
    )

    init {
        if (pack != null && entry == null) {
            AppLog.d("Media3PackPlayer: entry not in pack: $name")
            failed = true
        } else {
            runOnMain {
                if (released) return@runOnMain
                try {
                    AudioConfig.syncBitPerfectUsb(appCtx, usage)
                    val exo = ExoPlayer.Builder(appCtx, AudioConfig.createRenderersFactory(appCtx))
                        .setAudioAttributes(AudioConfig.media3Attributes(appCtx, usage), /* handleAudioFocus = */ false)
                        .build()
                    exo.volume = 0f
                    exo.addListener(object : Player.Listener {
                        override fun onPlaybackStateChanged(playbackState: Int) {
                            when (playbackState) {
                                Player.STATE_READY -> prepared = true
                                Player.STATE_ENDED -> finished = true
                                else -> {}
                            }
                        }

                        override fun onPlayerError(error: PlaybackException) {
                            AppLog.d("Media3PackPlayer error in $name: ${error.errorCodeName} (${error.message})")
                            failed = true
                        }
                    })
                    if (pack != null && entry != null) {
                        val uri = Uri.parse("awcpack://entry/${Uri.encode(name)}")
                        val source = ProgressiveMediaSource.Factory(PackDataSource.Factory(pack, entry))
                            .createMediaSource(MediaItem.fromUri(uri))
                        exo.setMediaSource(source)
                    } else if (file != null) {
                        exo.setMediaItem(MediaItem.fromUri(Uri.fromFile(file)))
                    }
                    exo.prepare()
                    player = exo
                } catch (e: Exception) {
                    AppLog.d("Media3PackPlayer init failed for $name: $e")
                    failed = true
                    release()
                }
            }
        }
    }

    private fun runOnMain(block: () -> Unit) {
        if (Looper.myLooper() == Looper.getMainLooper()) block()
        else mainHandler.post(block)
    }

    fun isPlaying(): Boolean {
        val p = player ?: return false
        return !failed && !released && p.isPlaying
    }

    fun isReleased(): Boolean = released

    override fun isPrepared(): Boolean = prepared && !failed && !released

    override fun isFailed(): Boolean = failed

    override fun isFinished(): Boolean = finished

    override fun loop() {
        runOnMain {
            player?.repeatMode = Player.REPEAT_MODE_ONE
        }
    }

    override fun startAt(posSec: Double, volume: Float) {
        currentPosSec = posSec.coerceAtLeast(0.0)
        finished = false
        runOnMain {
            val p = player ?: return@runOnMain
            if (released) return@runOnMain
            try {
                p.volume = volume
                if (posSec > 0.4) {
                    p.seekTo((posSec * 1000.0).toLong())
                }
                p.playWhenReady = true
            } catch (e: RuntimeException) {
                AppLog.d("Media3PackPlayer startAt failed in $name: $e")
                failed = true
            }
        }
    }

    override fun seekTo(posSec: Double) {
        currentPosSec = posSec.coerceAtLeast(0.0)
        finished = false
        runOnMain {
            val p = player ?: return@runOnMain
            if (released) return@runOnMain
            try {
                p.seekTo((currentPosSec * 1000.0).toLong())
            } catch (e: RuntimeException) {
                failed = true
            }
        }
    }

    override fun pause() {
        runOnMain {
            val p = player ?: return@runOnMain
            if (!released) {
                currentPosSec = p.currentPosition.coerceAtLeast(0L) / 1000.0
                p.playWhenReady = false
            }
        }
    }

    override fun resume() {
        runOnMain {
            val p = player ?: return@runOnMain
            if (!released) {
                p.playWhenReady = true
            }
        }
    }

    override fun position(): Double {
        val p = player ?: return currentPosSec
        if (Looper.myLooper() == Looper.getMainLooper() && !released) {
            currentPosSec = p.currentPosition.coerceAtLeast(0L) / 1000.0
        }
        return currentPosSec
    }

    override fun setVolume(volume: Float) {
        runOnMain {
            val p = player ?: return@runOnMain
            if (!released) p.volume = volume
        }
    }

    override fun release() {
        released = true
        runOnMain {
            val p = player
            player = null
            try {
                p?.release()
            } catch (_: RuntimeException) {
            }
        }
    }
}
