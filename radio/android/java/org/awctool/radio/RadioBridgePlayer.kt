package org.awctool.radio

import android.graphics.Bitmap
import android.os.Bundle
import android.os.Looper
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.common.SimpleBasePlayer
import androidx.media3.common.util.UnstableApi
import com.google.common.util.concurrent.Futures
import com.google.common.util.concurrent.ListenableFuture
import java.io.ByteArrayOutputStream

/**
 * Unified Media3 SimpleBasePlayer adapter bridging both playback backends of RadioService:
 * - Live UTC Radio (Engine + Media3PackPlayer): dynamic live stream with extrapolating position
 * - On-Demand (Episodes + Media3PackPlayer / ScoreMixPlayer): scrubbable podcasts (-15s/+30s),
 *   music queues (shuffle/repeat), and interactive score mixes (STATE_BUFFERING -> STATE_READY,
 *   stem layer names and section markers in MediaMetadata.extras).
 */
@OptIn(UnstableApi::class)
internal class RadioBridgePlayer(
    private val callbacks: Callbacks
) : SimpleBasePlayer(Looper.getMainLooper()) {

    companion object {
        const val EXTRA_STEM_NAMES = "org.awctool.radio.STEM_NAMES"
        const val EXTRA_PART_STARTS = "org.awctool.radio.PART_STARTS"
        const val EXTRA_PART_TITLES = "org.awctool.radio.PART_TITLES"
        const val EXTRA_IS_LIVE_RADIO = "org.awctool.radio.IS_LIVE_RADIO"
    }

    data class QueueEntry(
        val mediaId: String,
        val title: String,
        val subtitle: String,
        val durationMs: Long,
        val isLive: Boolean
    )

    data class Snapshot(
        val state: Int, // RadioService.STOPPED / PLAYING / PAUSED
        val isLoading: Boolean,
        val isOnDemand: Boolean,
        val isPodcast: Boolean,
        val isScore: Boolean,
        val isMusic: Boolean,
        val stationName: String,
        val label: String,
        val title: String,
        val artist: String,
        val mediaId: String,
        val positionMs: Long,
        val durationMs: Long,
        val artwork: Bitmap?,
        val currentIndex: Int,
        val queue: List<QueueEntry>,
        val shuffleEnabled: Boolean,
        val repeatMode: Int, // Player.REPEAT_MODE_OFF / ONE / ALL
        val stemNames: List<String> = emptyList(),
        val partStarts: DoubleArray? = null,
        val partTitles: Array<String>? = null
    )

    interface Callbacks {
        fun snapshot(): Snapshot
        fun onPlayWhenReady(playWhenReady: Boolean)
        fun onStopPlayback()
        fun onSkip(delta: Int)
        fun onJump(seconds: Int)
        fun onSeek(positionSec: Double)
        fun onSelectQueueItem(index: Int)
        fun onSetShuffle(enabled: Boolean)
        fun onSetRepeat(repeatMode: Int)
    }

    private var cachedArtBitmap: Bitmap? = null
    private var cachedArtBytes: ByteArray? = null
    private var lastMetaKey: String? = null
    private var lastMetaArtwork: Bitmap? = null
    private var lastActiveMeta: MediaMetadata? = null

    private fun encodeArtwork(bmp: Bitmap?): ByteArray? {
        if (bmp == null) return null
        if (bmp === cachedArtBitmap) return cachedArtBytes
        val out = ByteArrayOutputStream()
        bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
        val bytes = out.toByteArray()
        cachedArtBitmap = bmp
        cachedArtBytes = bytes
        return bytes
    }

    /**
     * Reuse the exact same MediaMetadata instance across STATE_BUFFERING -> STATE_READY transitions
     * when no metadata field changed (Bundle.equals uses reference equality, so rebuilding it every
     * time would force redundant MediaMetadata publishes and trigger Bluetooth AVRCP sync timeouts).
     */
    private fun stableActiveMeta(snap: Snapshot): MediaMetadata {
        val displayTitle = snap.title.ifEmpty { snap.label.ifEmpty { snap.stationName } }
        val displayArtist = if (snap.isPodcast) snap.stationName else snap.artist.ifEmpty { snap.stationName }
        val album = snap.label.ifEmpty { snap.stationName }
        val activeSubtitle = when {
            !snap.isOnDemand -> if (snap.artist.isEmpty()) snap.stationName else "${snap.artist} • ${snap.stationName}"
            snap.isPodcast -> if (snap.artist.isEmpty()) snap.stationName else "${snap.stationName} • ${snap.artist}"
            else -> "${snap.artist} • ${snap.label}"
        }
        val key = "${snap.mediaId}\u0000$displayTitle\u0000$displayArtist\u0000$album\u0000$activeSubtitle\u0000${snap.isOnDemand}\u0000${snap.stemNames.size}\u0000${snap.partStarts?.size ?: 0}"
        val prev = lastActiveMeta
        if (prev != null && key == lastMetaKey && snap.artwork === lastMetaArtwork) {
            return prev
        }
        val artBytes = encodeArtwork(snap.artwork)
        val activeExtras = Bundle().apply {
            putBoolean(EXTRA_IS_LIVE_RADIO, !snap.isOnDemand)
            if (snap.stemNames.isNotEmpty()) {
                putStringArrayList(EXTRA_STEM_NAMES, ArrayList(snap.stemNames))
            }
            if (snap.partStarts != null && snap.partTitles != null) {
                putDoubleArray(EXTRA_PART_STARTS, snap.partStarts)
                putStringArray(EXTRA_PART_TITLES, snap.partTitles)
            }
        }
        val built = MediaMetadata.Builder()
            .setTitle(displayTitle)
            .setArtist(displayArtist)
            .setAlbumTitle(album)
            .setDisplayTitle(displayTitle)
            .setSubtitle(activeSubtitle)
            .setIsBrowsable(false)
            .setIsPlayable(true)
            .setExtras(activeExtras)
            .apply {
                if (artBytes != null) {
                    setArtworkData(artBytes, MediaMetadata.PICTURE_TYPE_FRONT_COVER)
                }
            }
            .build()
        lastMetaKey = key
        lastMetaArtwork = snap.artwork
        lastActiveMeta = built
        return built
    }

    fun notifyStateChanged() {
        if (Looper.myLooper() == Looper.getMainLooper()) {
            invalidateState()
        } else {
            applicationLooper.let { looper ->
                android.os.Handler(looper).post { invalidateState() }
            }
        }
    }

    override fun getState(): State {
        val snap = callbacks.snapshot()
        val isStopped = snap.state == RadioService.STOPPED
        val isPlaying = snap.state == RadioService.PLAYING

        val playbackState = when {
            isStopped -> Player.STATE_IDLE
            isPlaying && snap.isLoading -> Player.STATE_BUFFERING
            else -> Player.STATE_READY
        }

        val cmdBuilder = Player.Commands.Builder().addAll(
            Player.COMMAND_PLAY_PAUSE,
            Player.COMMAND_PREPARE,
            Player.COMMAND_STOP,
            Player.COMMAND_GET_CURRENT_MEDIA_ITEM,
            Player.COMMAND_GET_TIMELINE,
            Player.COMMAND_GET_METADATA,
            Player.COMMAND_GET_AUDIO_ATTRIBUTES,
            Player.COMMAND_SEEK_TO_PREVIOUS,
            Player.COMMAND_SEEK_TO_NEXT,
            Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM,
            Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM,
            Player.COMMAND_SEEK_TO_MEDIA_ITEM
        )
        if (snap.isOnDemand) {
            cmdBuilder.add(Player.COMMAND_SEEK_IN_CURRENT_MEDIA_ITEM)
        }
        if (snap.isPodcast) {
            cmdBuilder.addAll(Player.COMMAND_SEEK_BACK, Player.COMMAND_SEEK_FORWARD)
        }
        if (snap.isMusic) {
            cmdBuilder.addAll(Player.COMMAND_SET_SHUFFLE_MODE, Player.COMMAND_SET_REPEAT_MODE)
        }

        val activeMeta = stableActiveMeta(snap)

        val playlist = ArrayList<MediaItemData>(snap.queue.size.coerceAtLeast(1))
        val activeIdx = if (snap.queue.isNotEmpty()) {
            snap.currentIndex.coerceIn(0, snap.queue.lastIndex)
        } else 0

        if (!isStopped) {
            if (snap.queue.isNotEmpty()) {
                for (i in snap.queue.indices) {
                    val q = snap.queue[i]
                    val isActive = i == activeIdx
                    val meta = if (isActive) {
                        activeMeta
                    } else {
                        MediaMetadata.Builder()
                            .setTitle(q.title)
                            .setSubtitle(q.subtitle)
                            .setIsBrowsable(false)
                            .setIsPlayable(true)
                            .build()
                    }
                    val item = MediaItem.Builder()
                        .setMediaId(q.mediaId)
                        .setMediaMetadata(meta)
                        .build()
                    val durUs = if (!q.isLive && q.durationMs > 0) q.durationMs * 1000L else C.TIME_UNSET
                    playlist.add(
                        MediaItemData.Builder(q.mediaId)
                            .setMediaItem(item)
                            .setMediaMetadata(meta)
                            .setDurationUs(durUs)
                            .setIsSeekable(!q.isLive)
                            .setIsDynamic(q.isLive)
                            .build()
                    )
                }
            } else {
                val item = MediaItem.Builder()
                    .setMediaId(snap.mediaId.ifEmpty { "awc_active" })
                    .setMediaMetadata(activeMeta)
                    .build()
                val durUs = if (snap.isOnDemand && snap.durationMs > 0) snap.durationMs * 1000L else C.TIME_UNSET
                playlist.add(
                    MediaItemData.Builder(snap.mediaId.ifEmpty { "awc_active" })
                        .setMediaItem(item)
                        .setMediaMetadata(activeMeta)
                        .setDurationUs(durUs)
                        .setIsSeekable(snap.isOnDemand)
                        .setIsDynamic(!snap.isOnDemand)
                        .build()
                )
            }
        }

        val speed = if (isPlaying && !snap.isLoading) 1f else 0f
        val posSupplier = PositionSupplier.getExtrapolating(snap.positionMs.coerceAtLeast(0L), speed)

        val builder = State.Builder()
            .setAvailableCommands(cmdBuilder.build())
            .setPlayWhenReady(isPlaying, Player.PLAY_WHEN_READY_CHANGE_REASON_USER_REQUEST)
            .setPlaybackState(playbackState)
            .setPlaylist(playlist)
            .setCurrentMediaItemIndex(if (playlist.isEmpty()) C.INDEX_UNSET else activeIdx)
            .setContentPositionMs(posSupplier)
            .setSeekBackIncrementMs(RadioService.BACK_SECONDS * 1000L)
            .setSeekForwardIncrementMs(RadioService.FORWARD_SECONDS * 1000L)
            .setShuffleModeEnabled(snap.shuffleEnabled)
            .setRepeatMode(snap.repeatMode)

        return builder.build()
    }

    override fun handlePrepare(): ListenableFuture<*> = Futures.immediateVoidFuture()

    override fun handleSetPlayWhenReady(playWhenReady: Boolean): ListenableFuture<*> {
        android.util.Log.d("AWCRadio", "RadioBridgePlayer.handleSetPlayWhenReady($playWhenReady)")
        callbacks.onPlayWhenReady(playWhenReady)
        return Futures.immediateVoidFuture()
    }

    override fun handleStop(): ListenableFuture<*> {
        callbacks.onStopPlayback()
        return Futures.immediateVoidFuture()
    }

    override fun handleSeek(mediaItemIndex: Int, positionMs: Long, seekCommand: Int): ListenableFuture<*> {
        when (seekCommand) {
            Player.COMMAND_SEEK_TO_NEXT,
            Player.COMMAND_SEEK_TO_NEXT_MEDIA_ITEM -> callbacks.onSkip(+1)
            Player.COMMAND_SEEK_TO_PREVIOUS,
            Player.COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM -> callbacks.onSkip(-1)
            Player.COMMAND_SEEK_BACK -> callbacks.onJump(-RadioService.BACK_SECONDS)
            Player.COMMAND_SEEK_FORWARD -> callbacks.onJump(RadioService.FORWARD_SECONDS)
            Player.COMMAND_SEEK_IN_CURRENT_MEDIA_ITEM -> {
                if (positionMs != C.TIME_UNSET) callbacks.onSeek(positionMs / 1000.0)
            }
            Player.COMMAND_SEEK_TO_MEDIA_ITEM -> {
                if (mediaItemIndex != C.INDEX_UNSET) callbacks.onSelectQueueItem(mediaItemIndex)
            }
            else -> {
                if (mediaItemIndex != C.INDEX_UNSET) callbacks.onSelectQueueItem(mediaItemIndex)
                else if (positionMs != C.TIME_UNSET) callbacks.onSeek(positionMs / 1000.0)
            }
        }
        return Futures.immediateVoidFuture()
    }

    override fun handleSetShuffleModeEnabled(shuffleModeEnabled: Boolean): ListenableFuture<*> {
        callbacks.onSetShuffle(shuffleModeEnabled)
        return Futures.immediateVoidFuture()
    }

    override fun handleSetRepeatMode(repeatMode: Int): ListenableFuture<*> {
        callbacks.onSetRepeat(repeatMode)
        return Futures.immediateVoidFuture()
    }
}
