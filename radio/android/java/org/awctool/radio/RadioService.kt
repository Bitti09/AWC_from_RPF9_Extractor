package org.awctool.radio

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.graphics.Bitmap
import android.media.AudioAttributes
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.os.Binder
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.session.DefaultMediaNotificationProvider
import androidx.media3.session.LibraryResult
import androidx.media3.session.MediaLibraryService
import androidx.media3.session.MediaSession
import androidx.media3.session.SessionCommand
import androidx.media3.session.SessionResult
import com.google.common.collect.ImmutableList
import com.google.common.util.concurrent.Futures
import com.google.common.util.concurrent.ListenableFuture
import com.google.common.util.concurrent.SettableFuture
import java.io.ByteArrayOutputStream
import java.util.Locale
import java.util.concurrent.Executors

/**
 * Unified Media3 MediaLibraryService for live UTC radio (Engine + Media3PackPlayer) and on-demand
 * podcasts, music queues, and interactive score pieces (Episodes + Media3PackPlayer / ScoreMixPlayer).
 *
 * Bridges both playback backends behind RadioBridgePlayer (SimpleBasePlayer) with automatic
 * DefaultMediaNotificationProvider notifications, Android Auto browse tree, Bluetooth/Wear OS
 * media controls, and LocalBinder for internal UI/widget bindings.
 */
@OptIn(UnstableApi::class)
class RadioService : MediaLibraryService(), PackStore.Listener {

    companion object {
        const val ACTION_PLAY = "org.awctool.radio.PLAY"
        const val ACTION_TOGGLE = "org.awctool.radio.TOGGLE"
        const val ACTION_STOP = "org.awctool.radio.STOP"
        const val ACTION_NEXT = "org.awctool.radio.NEXT"
        const val ACTION_PREV = "org.awctool.radio.PREV"
        const val ACTION_SLEEP = "org.awctool.radio.SLEEP"
        const val ACTION_EPISODE = "org.awctool.radio.EPISODE"
        const val ACTION_SEEK = "org.awctool.radio.SEEK"
        const val ACTION_JUMP = "org.awctool.radio.JUMP"
        const val ACTION_SHUFFLE = "org.awctool.radio.SHUFFLE"
        const val ACTION_REPEAT = "org.awctool.radio.REPEAT"
        const val PREF_REPEAT = "repeat"
        const val EXTRA_EPISODE = "episode"
        const val EXTRA_SECONDS = "seconds"
        const val BACK_SECONDS = 15
        const val FORWARD_SECONDS = 30
        const val EXTRA_STATION = "station"
        const val EXTRA_MINUTES = "minutes"
        const val EXTRA_QUERY = "query"
        const val ACTION_WIDGET = "org.awctool.radio.WIDGET"
        const val EXTRA_DO = "do"
        const val WIDGET_PREV = -1
        const val WIDGET_TOGGLE = 0
        const val WIDGET_NEXT = 1

        const val STOPPED = 0
        const val PLAYING = 1
        const val PAUSED = 2

        private const val NOTIF_ID = 17
        private const val CHANNEL = "radio"
        private const val PAUSE_TIMEOUT_MS = 30L * 60 * 1000
        private const val SLEEP_FADE_MS = 8000L
        const val PREFS = "radio"
        const val PREF_LAST = "lastName"
        const val PREF_ADS = "ads"
        const val PREF_DJ = "dj"
        const val PREF_CONTENT = "content"
        const val PREF_FADE_ON = "xfade"
        const val PREF_FADE_SEC = "xfadeSec"
        const val FADE_MAX = Schedule.FADE_MAX
        private const val WAKE_LOCK_MS = 30L * 60 * 1000

        private const val ROOT = "awc_root"
        private const val RECENT = "awc_recent"
        private const val NOPACK = "awc_nopack"
        private const val STATION_ID = "st:"
        private const val PODCASTS = "awc_podcasts"
        private const val PODCAST_ID = "pod:"
        private const val EPISODE_ID = "ep:"
        private const val SCORE = "awc_score"
        private const val SCORE_ID = "scg:"
        private const val SCORE_SUB_ID = "scs:"
        private const val SONGS = "awc_songs"
        private const val PLAYLIST_ID = "mpl:"
        private const val STYLE_SUPPORTED = "android.media.browse.CONTENT_STYLE_SUPPORTED"
        private const val STYLE_PLAYABLE = "android.media.browse.CONTENT_STYLE_PLAYABLE_HINT"
        private const val STYLE_BROWSABLE = "android.media.browse.CONTENT_STYLE_BROWSABLE_HINT"
        private const val STYLE_LIST = 1
        private const val STYLE_GRID = 2
        private const val QUEUE_BEFORE = 20
        private const val QUEUE_AFTER = 80

        private const val LEGACY_BROWSER_ACTION = "android.media.browse.MediaBrowserService"

        private val browseWorker = Executors.newSingleThreadExecutor { r -> Thread(r, "awc-browse") }

        private val FROM_THE_START = object : Episodes.Memory {
            override fun position(key: String): Double = 0.0
            override fun remember(key: String, position: Double, heard: Boolean) {}
        }

        private fun norm(s: String): String = s.lowercase(Locale.ROOT).replace(Regex("[^a-z0-9]+"), "")

        private fun pngBytes(bmp: Bitmap?): ByteArray? {
            if (bmp == null) return null
            val out = ByteArrayOutputStream()
            bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
            return out.toByteArray()
        }

        @JvmStatic
        fun dj(c: Context): Boolean = c.getSharedPreferences(PREFS, MODE_PRIVATE).getBoolean(PREF_DJ, false)

        @JvmStatic
        fun content(c: Context): Int {
            val p = c.getSharedPreferences(PREFS, MODE_PRIVATE)
            if (p.contains(PREF_CONTENT)) return p.getInt(PREF_CONTENT, Schedule.STANDARD) and Schedule.EVERYTHING
            return if (p.getBoolean(PREF_ADS, false)) Schedule.EVERYTHING else Schedule.STANDARD
        }

        @JvmStatic
        fun setContent(c: Context, kind: Int, on: Boolean) {
            val now = content(c)
            c.getSharedPreferences(PREFS, MODE_PRIVATE).edit()
                .putInt(PREF_CONTENT, if (on) now or kind else now and kind.inv())
                .apply()
        }

        @JvmStatic
        fun fadeSeconds(c: Context): Int =
            c.getSharedPreferences(PREFS, MODE_PRIVATE).getInt(PREF_FADE_SEC, Schedule.FADE.toInt()).coerceIn(1, FADE_MAX)

        @JvmStatic
        fun crossfade(c: Context): Double =
            if (c.getSharedPreferences(PREFS, MODE_PRIVATE).getBoolean(PREF_FADE_ON, true)) fadeSeconds(c).toDouble() else 0.0

        @JvmStatic
        fun itemTitle(c: Context, it: Schedule.Item): String = when {
            it.jingle -> c.getString(R.string.jingle)
            it.ad -> it.track.title.ifEmpty { c.getString(R.string.advert) }
            it.kind == Schedule.NEWS -> c.getString(R.string.news)
            it.kind == Schedule.TALK && it.track.title.isEmpty() -> c.getString(R.string.talk)
            else -> it.track.title
        }

        @JvmStatic
        fun itemArtist(c: Context, it: Schedule.Item): String = when {
            it.ad -> if (it.track.title.isEmpty()) "" else c.getString(R.string.advert)
            it.kind == Schedule.SONG || it.kind == Schedule.TALK -> it.track.artist
            else -> ""
        }
    }

    inner class LocalBinder : Binder() {
        fun get(): RadioService = this@RadioService
    }

    @JvmField var state: Int = STOPPED
    @JvmField var stationIndex: Int = -1
    @JvmField var stationName: String = ""
    @JvmField var title: String = ""
    @JvmField var artist: String = ""
    @JvmField var nextText: String = ""
    @JvmField var jingle: Boolean = false
    @JvmField var itemStart: Double = 0.0
    @JvmField var itemEnd: Double = 0.0
    @JvmField var sleepAt: Long = 0L

    private val binder: IBinder = LocalBinder()
    private val handler = Handler(Looper.getMainLooper())
    private var stations: List<Library.Station>? = null
    private var station: Library.Station? = null
    private var engine: Engine? = null
    private var mixerRef: RadioMixer? = null
    private var audio: AudioManager? = null
    private var focusRequest: AudioFocusRequest? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var bridgePlayer: RadioBridgePlayer? = null
    private var mediaSession: MediaLibrarySession? = null
    private var pausedByFocus = false
    private var noisyRegistered = false
    private var timeRegistered = false
    private var started = false
    private var destroyed = false
    private var focusDuck = 1f
    private var episodes: Episodes? = null
    private var episodeLoading = false
    private var queueSub = ""
    private var queueFrom = 0
    private var queueTo = 0
    private var lastItemShown: Schedule.Item? = null
    private var partShown = -2
    private var lastWakeRenewMs = 0L
    private var cachedQueue: List<RadioBridgePlayer.QueueEntry> = emptyList()
    private var pendingSoloStems: Set<String> = emptySet()
    private var pendingMutedStems: Set<String> = emptySet()
    private var cachedArtworkSource: Library.Station? = null
    private var cachedArtworkBitmap: Bitmap? = null

    private val settingsListener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        if (key == PREF_CONTENT || key == PREF_FADE_ON || key == PREF_FADE_SEC) applyProgramme()
        if (key == PREF_DJ) engine?.setDj(dj(this))
    }

    private val tickRun = object : Runnable {
        override fun run() {
            var delay = 250L
            try {
                if (episodes != null && state == PLAYING) {
                    tickEpisodes()
                } else if (engine != null && state == PLAYING) {
                    delay = engine!!.tick()
                    if (engine!!.takeChanged()) onItemChanged()
                    updatePart()
                    checkSleepTimer()
                }
                if (state == PLAYING) {
                    val nowMs = System.currentTimeMillis()
                    if (nowMs - lastWakeRenewMs >= 5L * 60 * 1000) {
                        acquireWakeLock()
                    }
                }
            } catch (e: RuntimeException) {
                AppLog.e("tick", e)
            }
            if (state == PLAYING) handler.postDelayed(this, delay)
        }
    }

    private val pauseTimeout = Runnable {
        AppLog.d("paused for too long, stopping")
        stopAll()
    }

    private val clock = Engine.Clock { System.currentTimeMillis() / 1000.0 }

    private val noisyReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            if (i.action == AudioManager.ACTION_AUDIO_BECOMING_NOISY) {
                AppLog.d("headphones unplugged / audio route lost: pause")
                pausedByFocus = false
                pauseInternal()
            }
        }
    }

    private val timeReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            AppLog.d("phone clock changed: resync")
            if (state == PLAYING) engine?.resync()
        }
    }

    private val deviceCallback = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>?) {
            if (addedDevices?.any {
                    it.type == AudioDeviceInfo.TYPE_USB_DEVICE || it.type == AudioDeviceInfo.TYPE_USB_HEADSET
                } == true
            ) {
                AudioConfig.syncBitPerfectUsb(this@RadioService, AudioAttributes.USAGE_MEDIA)
            }
        }
    }

    private val focusListener = AudioManager.OnAudioFocusChangeListener { change ->
        AppLog.d("audio focus change $change")
        when (change) {
            AudioManager.AUDIOFOCUS_LOSS -> {
                pausedByFocus = false
                pauseInternal()
            }
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT -> {
                if (state == PLAYING) {
                    pausedByFocus = true
                    pauseInternal()
                }
            }
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> {
                focusDuck = 0.25f
                applyDuck()
            }
            AudioManager.AUDIOFOCUS_GAIN -> {
                focusDuck = 1f
                applyDuck()
                if (pausedByFocus) {
                    pausedByFocus = false
                    resumeLive()
                }
            }
        }
    }

    private val playerCallbacks = object : RadioBridgePlayer.Callbacks {
        override fun snapshot(): RadioBridgePlayer.Snapshot {
            val ep = episodes
            val st = station
            val onDemand = ep != null
            val score = isScore()
            val music = isMusic()
            val pod = onDemand && !score && !music
            val posMs = if (onDemand) {
                (ep.position() * 1000.0).toLong()
            } else if (itemStart > 0) {
                (maxOf(0.0, System.currentTimeMillis() / 1000.0 - itemStart) * 1000.0).toLong()
            } else 0L
            val durMs = if (onDemand) {
                (ep.duration() * 1000.0).toLong()
            } else if (itemEnd > itemStart) {
                ((itemEnd - itemStart) * 1000.0).toLong()
            } else 0L
            val mediaId = if (onDemand) "$EPISODE_ID$stationName#${ep.index()}" else STATION_ID + stationName
            val curTrack = if (onDemand) ep.current() else engine?.current()?.track
            val stems = if (score && st != null && curTrack != null) {
                st.mixOf(curTrack)?.uniqueStemNames().orEmpty()
            } else emptyList()
            val activeIdx = if (onDemand) {
                cachedQueue.indexOfFirst { it.mediaId == mediaId }.coerceAtLeast(0)
            } else {
                stationIndex.coerceAtLeast(0)
            }
            val media3Repeat = when (repeatMode()) {
                Episodes.REPEAT_ONE -> Player.REPEAT_MODE_ONE
                Episodes.REPEAT_ALL -> Player.REPEAT_MODE_ALL
                else -> Player.REPEAT_MODE_OFF
            }
            return RadioBridgePlayer.Snapshot(
                state = state,
                isLoading = onDemand && ep.isLoading(),
                isOnDemand = onDemand,
                isPodcast = pod,
                isScore = score,
                isMusic = music,
                stationName = stationName,
                label = label(),
                title = title,
                artist = artist,
                mediaId = mediaId,
                positionMs = posMs,
                durationMs = durMs,
                artwork = logo(),
                currentIndex = activeIdx,
                queue = cachedQueue,
                shuffleEnabled = music && Music.isShuffled(stationName),
                repeatMode = if (music) media3Repeat else Player.REPEAT_MODE_OFF,
                stemNames = stems,
                partStarts = curTrack?.partStart,
                partTitles = curTrack?.partTitle
            )
        }

        override fun onPlayWhenReady(playWhenReady: Boolean) {
            if (playWhenReady) {
                if (state == PAUSED) resumeLive()
                else if (state == STOPPED) play(lastStation())
            } else {
                pausedByFocus = false
                pauseInternal()
            }
        }

        override fun onStopPlayback() = stopAll()
        override fun onSkip(delta: Int) = skip(delta)
        override fun onJump(seconds: Int) = jump(seconds)
        override fun onSeek(positionSec: Double) = seek(positionSec)

        override fun onSelectQueueItem(index: Int) {
            if (index !in cachedQueue.indices) return
            playMediaId(cachedQueue[index].mediaId)
        }

        override fun onSetShuffle(enabled: Boolean) {
            if (isMusic() && Music.isShuffled(stationName) != enabled) shuffle()
        }

        override fun onSetRepeat(repeatMode: Int) {
            if (!isMusic()) return
            val target = when (repeatMode) {
                Player.REPEAT_MODE_ONE -> Episodes.REPEAT_ONE
                Player.REPEAT_MODE_ALL -> Episodes.REPEAT_ALL
                else -> Episodes.REPEAT_OFF
            }
            getSharedPreferences(PREFS, MODE_PRIVATE).edit().putInt(PREF_REPEAT, target).apply()
            episodes?.setRepeat(target)
            updateSession()
        }
    }

    private inner class LibraryCallback : MediaLibrarySession.Callback {

        override fun onConnect(
            session: MediaSession,
            controller: MediaSession.ControllerInfo
        ): MediaSession.ConnectionResult {
            val sessionCmds = MediaSession.ConnectionResult.DEFAULT_SESSION_AND_LIBRARY_COMMANDS.buildUpon()
                .add(SessionCommand(ACTION_JUMP, Bundle.EMPTY))
                .build()
            return MediaSession.ConnectionResult.accept(
                sessionCmds,
                MediaSession.ConnectionResult.DEFAULT_PLAYER_COMMANDS
            )
        }

        override fun onCustomCommand(
            session: MediaSession,
            controller: MediaSession.ControllerInfo,
            customCommand: SessionCommand,
            args: Bundle
        ): ListenableFuture<SessionResult> {
            if (customCommand.customAction == ACTION_JUMP) {
                jump(args.getInt(EXTRA_SECONDS, 0))
                return Futures.immediateFuture(SessionResult(SessionResult.RESULT_SUCCESS))
            }
            return super.onCustomCommand(session, controller, customCommand, args)
        }

        override fun onGetLibraryRoot(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            params: LibraryParams?
        ): ListenableFuture<LibraryResult<MediaItem>> {
            val rootId = if (params?.isRecent == true) RECENT else ROOT
            val rootItem = MediaItem.Builder()
                .setMediaId(rootId)
                .setMediaMetadata(
                    MediaMetadata.Builder()
                        .setTitle(getString(R.string.app_name))
                        .setIsBrowsable(true)
                        .setIsPlayable(false)
                        .build()
                )
                .build()
            val extras = Bundle().apply {
                putBoolean(STYLE_SUPPORTED, true)
                putInt(STYLE_PLAYABLE, STYLE_GRID)
                putInt(STYLE_BROWSABLE, STYLE_LIST)
            }
            val outParams = LibraryParams.Builder()
                .setRecent(params?.isRecent == true)
                .setExtras(extras)
                .build()
            return Futures.immediateFuture(LibraryResult.ofItem(rootItem, outParams))
        }

        override fun onGetChildren(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            parentId: String,
            page: Int,
            pageSize: Int,
            params: LibraryParams?
        ): ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> {
            val future = SettableFuture.create<LibraryResult<ImmutableList<MediaItem>>>()
            val ctx = applicationContext
            PackStore.refresh(ctx, null)
            browseWorker.execute {
                try {
                    val all = buildChildren(parentId)
                    val from = (page * pageSize).coerceIn(0, all.size)
                    val to = (from + pageSize).coerceIn(from, all.size)
                    future.set(LibraryResult.ofItemList(ImmutableList.copyOf(all.subList(from, to)), params))
                } catch (e: RuntimeException) {
                    AppLog.e("browse $parentId", e)
                    future.set(LibraryResult.ofItemList(ImmutableList.of(), params))
                }
            }
            return future
        }

        override fun onGetItem(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            mediaId: String
        ): ListenableFuture<LibraryResult<MediaItem>> {
            val item = MediaItem.Builder()
                .setMediaId(mediaId)
                .setMediaMetadata(
                    MediaMetadata.Builder()
                        .setTitle(mediaId)
                        .setIsBrowsable(false)
                        .setIsPlayable(true)
                        .build()
                )
                .build()
            return Futures.immediateFuture(LibraryResult.ofItem(item, null))
        }

        override fun onAddMediaItems(
            mediaSession: MediaSession,
            controller: MediaSession.ControllerInfo,
            mediaItems: MutableList<MediaItem>
        ): ListenableFuture<MutableList<MediaItem>> {
            mediaItems.firstOrNull()?.let { item ->
                val query = item.requestMetadata.searchQuery
                if (!query.isNullOrBlank()) {
                    handler.post { play(stationForQuery(query)) }
                } else if (item.mediaId.isNotEmpty()) {
                    handler.post { playMediaId(item.mediaId) }
                }
            }
            return Futures.immediateFuture(mediaItems)
        }

        override fun onSetMediaItems(
            mediaSession: MediaSession,
            controller: MediaSession.ControllerInfo,
            mediaItems: MutableList<MediaItem>,
            startIndex: Int,
            startPositionMs: Long
        ): ListenableFuture<MediaSession.MediaItemsWithStartPosition> {
            val chosen = mediaItems.getOrNull(startIndex.coerceAtLeast(0)) ?: mediaItems.firstOrNull()
            if (chosen != null) {
                val query = chosen.requestMetadata.searchQuery
                if (!query.isNullOrBlank()) {
                    handler.post { play(stationForQuery(query)) }
                } else if (chosen.mediaId.isNotEmpty()) {
                    handler.post { playMediaId(chosen.mediaId) }
                }
            }
            return Futures.immediateFuture(MediaSession.MediaItemsWithStartPosition(mediaItems, startIndex, startPositionMs))
        }

        override fun onSearch(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            query: String,
            params: LibraryParams?
        ): ListenableFuture<LibraryResult<Void>> {
            val matches = searchItems(query)
            session.notifySearchResultChanged(browser, query, matches.size, params)
            return Futures.immediateFuture(LibraryResult.ofVoid(params))
        }

        override fun onGetSearchResult(
            session: MediaLibrarySession,
            browser: MediaSession.ControllerInfo,
            query: String,
            page: Int,
            pageSize: Int,
            params: LibraryParams?
        ): ListenableFuture<LibraryResult<ImmutableList<MediaItem>>> {
            val matches = searchItems(query)
            val from = (page * pageSize).coerceIn(0, matches.size)
            val to = (from + pageSize).coerceIn(from, matches.size)
            return Futures.immediateFuture(LibraryResult.ofItemList(ImmutableList.copyOf(matches.subList(from, to)), params))
        }

        override fun onPlaybackResumption(
            mediaSession: MediaSession,
            controller: MediaSession.ControllerInfo,
            isForPlayback: Boolean
        ): ListenableFuture<MediaSession.MediaItemsWithStartPosition> {
            if (isForPlayback) {
                handler.post {
                    if (state == PAUSED) resumeLive() else if (state == STOPPED) play(lastStation())
                }
            }
            val list = PackStore.get(this@RadioService).stations
            val idx = lastStation(list)
            val st = list.getOrNull(idx)
            val item = if (st != null) {
                buildPlayableItem(STATION_ID + st.name, st.name, "", Logos.get(st, 192))
            } else {
                buildPlayableItem(NOPACK, getString(R.string.auto_no_pack), "", null)
            }
            return Futures.immediateFuture(MediaSession.MediaItemsWithStartPosition(listOf(item), 0, 0L))
        }
    }

    override fun onBind(intent: Intent?): IBinder? {
        val action = intent?.action
        if (action == SERVICE_INTERFACE || action == LEGACY_BROWSER_ACTION) {
            return super.onBind(intent)
        }
        return binder
    }

    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo): MediaLibrarySession? = mediaSession

    override fun onCreate() {
        super.onCreate()
        AppLog.init(this)
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        audio = am
        am.registerAudioDeviceCallback(deviceCallback, handler)

        setMediaNotificationProvider(
            DefaultMediaNotificationProvider.Builder(this)
                .setNotificationId(NOTIF_ID)
                .setChannelId(CHANNEL)
                .setChannelName(R.string.notif_channel)
                .build()
                .apply { setSmallIcon(R.drawable.ic_notify) }
        )

        val player = RadioBridgePlayer(playerCallbacks)
        bridgePlayer = player
        val open = Intent(this, MainActivity::class.java)
            .setFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        val sessionActivity = PendingIntent.getActivity(
            this, 0, open, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val ms = MediaLibrarySession.Builder(this, player, LibraryCallback())
            .setId("AWCRadioNext")
            .setSessionActivity(sessionActivity)
            .build()
        mediaSession = ms
        // Register session immediately with MediaSessionService so DefaultMediaNotificationProvider
        // and foreground promotion work even when MainActivity binds via LocalBinder (not MediaController).
        addSession(ms)

        PackStore.addListener(this)
        getSharedPreferences(PREFS, MODE_PRIVATE).registerOnSharedPreferenceChangeListener(settingsListener)
        AppLog.d("MediaLibraryService created")
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        if (state != PLAYING) {
            stopAll()
        }
        super.onTaskRemoved(rootIntent)
    }

    private fun buildPlayableItem(mediaId: String, title: String, subtitle: String, art: Bitmap?): MediaItem =
        MediaItem.Builder()
            .setMediaId(mediaId)
            .setMediaMetadata(
                MediaMetadata.Builder()
                    .setTitle(title)
                    .setSubtitle(subtitle)
                    .setIsBrowsable(false)
                    .setIsPlayable(true)
                    .apply { pngBytes(art)?.let { setArtworkData(it, MediaMetadata.PICTURE_TYPE_FRONT_COVER) } }
                    .build()
            )
            .build()

    private fun buildBrowsableItem(mediaId: String, title: String, subtitle: String, art: Bitmap?): MediaItem =
        MediaItem.Builder()
            .setMediaId(mediaId)
            .setMediaMetadata(
                MediaMetadata.Builder()
                    .setTitle(title)
                    .setSubtitle(subtitle)
                    .setIsBrowsable(true)
                    .setIsPlayable(false)
                    .apply { pngBytes(art)?.let { setArtworkData(it, MediaMetadata.PICTURE_TYPE_FRONT_COVER) } }
                    .build()
            )
            .build()

    private fun searchItems(query: String): List<MediaItem> {
        val out = ArrayList<MediaItem>()
        val idx = findStation(query)
        val list = PackStore.get(this).stations
        if (idx >= 0 && idx < list.size) {
            val st = list[idx]
            out.add(
                buildPlayableItem(
                    STATION_ID + st.name,
                    st.name,
                    getString(if (st.talk) R.string.shows_count else R.string.songs_count, st.songs.size),
                    Logos.get(st, 192)
                )
            )
        }
        return out
    }

    internal fun buildChildren(parentId: String): List<MediaItem> {
        val ctx = applicationContext
        val out = ArrayList<MediaItem>()
        val catalog = PackStore.get(ctx)
        val list = catalog.stations
        when {
            parentId == SONGS -> {
                for (p in catalog.music().playlists) {
                    out.add(
                        buildBrowsableItem(
                            PLAYLIST_ID + p.name,
                            p.name,
                            getString(R.string.songs_count, p.songs.size),
                            Logos.get(p.cover, 192)
                        )
                    )
                }
            }
            parentId.startsWith(PLAYLIST_ID) -> {
                val p = catalog.music().playlist(parentId.substring(PLAYLIST_ID.length))
                if (p != null) {
                    for (i in p.songs.indices) {
                        val t = p.songs[i].track
                        out.add(
                            buildPlayableItem(
                                "$EPISODE_ID${Music.LIST}${p.name}#$i",
                                t.title,
                                t.artist,
                                Logos.get(p.cover, 192)
                            )
                        )
                    }
                }
            }
            parentId == PODCASTS -> {
                for (p in catalog.podcasts) {
                    out.add(
                        buildBrowsableItem(
                            PODCAST_ID + p.name,
                            p.name,
                            getString(R.string.episodes_count, p.songs.size),
                            Logos.get(p, 192)
                        )
                    )
                }
            }
            parentId.startsWith(PODCAST_ID) -> {
                val at = Catalog.indexOf(catalog.podcasts, parentId.substring(PODCAST_ID.length))
                val p = if (at < 0) null else catalog.podcasts[at]
                if (p != null) {
                    for (i in p.songs.indices) {
                        val sub = if (p.songs[i].title.isEmpty()) Ui.fmt(p.songs[i].sec)
                        else "${getString(R.string.episode_n, i + 1)} \u00b7 ${Ui.fmt(p.songs[i].sec)}"
                        out.add(
                            buildPlayableItem(
                                "$EPISODE_ID${p.name}#$i",
                                Ui.episodeName(ctx, p, i),
                                sub,
                                Logos.get(p, 192)
                            )
                        )
                    }
                }
            }
            parentId == SCORE -> {
                for (g in catalog.scores) {
                    out.add(
                        buildBrowsableItem(
                            SCORE_ID + g.name,
                            Ui.nameOf(ctx, g),
                            resources.getQuantityString(R.plurals.pieces_count, g.songs.size, g.songs.size),
                            Logos.get(g, 192)
                        )
                    )
                }
            }
            parentId.startsWith(SCORE_ID) -> {
                val g = catalog.onDemand(parentId.substring(SCORE_ID.length))
                val subs = HashSet<String>()
                if (g != null) {
                    for (t in g.songs) {
                        if (subs.add(t.artist)) {
                            out.add(buildBrowsableItem("$SCORE_SUB_ID${g.name}#${t.artist}", t.artist, "", null))
                        }
                    }
                }
            }
            parentId.startsWith(SCORE_SUB_ID) -> {
                val hash = parentId.indexOf('#')
                val g = if (hash < 0) null else catalog.onDemand(parentId.substring(SCORE_SUB_ID.length, hash))
                if (g != null) {
                    val wantSub = parentId.substring(hash + 1)
                    for (i in g.songs.indices) {
                        val t = g.songs[i]
                        if (t.artist != wantSub) continue
                        out.add(
                            buildPlayableItem(
                                "$EPISODE_ID${g.name}#$i",
                                t.title,
                                Ui.fmt(t.sec),
                                Logos.get(g, 192)
                            )
                        )
                    }
                }
            }
            list.isEmpty() && catalog.podcasts.isEmpty() && catalog.scores.isEmpty() -> {
                out.add(buildPlayableItem(NOPACK, getString(R.string.auto_no_pack), "", null))
            }
            else -> {
                val only = if (parentId == RECENT) lastStation(list) else -1
                for (i in list.indices) {
                    if (parentId == RECENT && i != only) continue
                    val st = list[i]
                    out.add(
                        buildPlayableItem(
                            STATION_ID + st.name,
                            st.name,
                            getString(if (st.talk) R.string.shows_count else R.string.songs_count, st.songs.size),
                            Logos.get(st, 192)
                        )
                    )
                }
                if (parentId == ROOT && catalog.music().playlists.isNotEmpty()) {
                    out.add(buildBrowsableItem(SONGS, getString(R.string.tab_music), "", null))
                }
                if (parentId == ROOT && catalog.podcasts.isNotEmpty()) {
                    out.add(buildBrowsableItem(PODCASTS, getString(R.string.tab_podcasts), "", null))
                }
                if (parentId == ROOT && catalog.scores.isNotEmpty()) {
                    out.add(buildBrowsableItem(SCORE, getString(R.string.tab_score), "", null))
                }
            }
        }
        return out
    }

    private fun playMediaId(mediaId: String) {
        if (mediaId.startsWith(EPISODE_ID)) {
            playEpisodeId(mediaId)
            return
        }
        val idx = stationOfMediaId(mediaId)
        AppLog.d("play from media id $mediaId -> $idx")
        if (idx >= 0) play(idx)
    }

    internal fun playEpisodeId(mediaId: String) {
        val hash = mediaId.lastIndexOf('#')
        if (hash < EPISODE_ID.length) return
        try {
            playEpisode(mediaId.substring(EPISODE_ID.length, hash), mediaId.substring(hash + 1).toInt())
        } catch (_: NumberFormatException) {
            AppLog.d("bad media id $mediaId")
        }
    }

    private fun stationOfMediaId(id: String?): Int {
        if (id == null || !id.startsWith(STATION_ID)) return -1
        return Catalog.indexOf(PackStore.get(this).stations, id.substring(STATION_ID.length))
    }

    private fun lastStation(list: List<Library.Station>): Int =
        maxOf(0, Catalog.indexOf(list, getSharedPreferences(PREFS, MODE_PRIVATE).getString(PREF_LAST, "")))

    private fun lastStation(): Int = lastStation(PackStore.get(this).stations)

    private fun stationForQuery(query: String?): Int {
        val idx = findStation(query)
        return if (idx >= 0) idx else lastStation()
    }

    private fun findStation(query: String?): Int {
        if (query.isNullOrBlank()) return -1
        val q = norm(query)
        var best = -1
        var bestLen = Int.MAX_VALUE
        val list = PackStore.get(this).stations
        for (i in list.indices) {
            val n = norm(list[i].name)
            if (n == q) return i
            if ((n.contains(q) || q.contains(n)) && n.length < bestLen) {
                best = i
                bestLen = n.length
            }
        }
        return best
    }

    private fun rebuildQueue() {
        val q = ArrayList<RadioBridgePlayer.QueueEntry>()
        val ep = episodes
        val st = station
        if (ep != null && st != null) {
            val score = isScore()
            val music = isMusic()
            val sub = if (score && ep.index() >= 0) st.songs[ep.index()].artist else ""
            queueFrom = if (music) maxOf(0, ep.index() - QUEUE_BEFORE) else 0
            queueTo = if (music) minOf(ep.count(), ep.index() + QUEUE_AFTER) else ep.count()
            for (i in queueFrom until queueTo) {
                if (score && st.songs[i].artist != sub) continue
                val t = st.songs[i]
                q.add(
                    RadioBridgePlayer.QueueEntry(
                        mediaId = "$EPISODE_ID$stationName#$i",
                        title = if (score || music) t.title else Ui.episodeName(this, st, i),
                        subtitle = if (music) t.artist else "",
                        durationMs = (t.sec * 1000.0).toLong(),
                        isLive = false
                    )
                )
            }
            queueSub = sub
            cachedQueue = q
            return
        }
        val list = stations ?: run {
            cachedQueue = emptyList()
            return
        }
        for (i in list.indices) {
            q.add(
                RadioBridgePlayer.QueueEntry(
                    mediaId = STATION_ID + list[i].name,
                    title = list[i].name,
                    subtitle = "",
                    durationMs = 0L,
                    isLive = true
                )
            )
        }
        cachedQueue = q
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        super.onStartCommand(intent, flags, startId)
        val action = intent?.action
        android.util.Log.d("AWCRadio", "RadioService.onStartCommand action=$action state=$state")
        started = true
        try {
            when (action) {
                ACTION_WIDGET -> {
                    mediaSession?.let { onUpdateNotification(it, /* startInForegroundRequired = */ true) }
                    val what = intent.getIntExtra(EXTRA_DO, WIDGET_TOGGLE)
                    val name = intent.getStringExtra(EXTRA_STATION)
                    PackStore.whenLoaded(this) { fromWidget(what, name) }
                    return START_NOT_STICKY
                }
                ACTION_PLAY -> {
                    play(
                        if (intent.hasExtra(EXTRA_QUERY)) stationForQuery(intent.getStringExtra(EXTRA_QUERY))
                        else Catalog.indexOf(PackStore.get(this).stations, intent.getStringExtra(EXTRA_STATION))
                    )
                    if (state == PLAYING) {
                        mediaSession?.let { onUpdateNotification(it, /* startInForegroundRequired = */ true) }
                    }
                }
                ACTION_EPISODE -> {
                    playEpisode(intent.getStringExtra(EXTRA_STATION) ?: "", intent.getIntExtra(EXTRA_EPISODE, 0))
                    if (state == PLAYING) {
                        mediaSession?.let { onUpdateNotification(it, /* startInForegroundRequired = */ true) }
                    }
                }
                ACTION_SEEK -> seek(intent.getDoubleExtra(EXTRA_SECONDS, 0.0))
                ACTION_JUMP -> jump(intent.getIntExtra(EXTRA_SECONDS, 0))
                ACTION_SHUFFLE -> shuffle()
                ACTION_REPEAT -> repeat()
                ACTION_TOGGLE -> toggle()
                ACTION_NEXT -> skip(+1)
                ACTION_PREV -> skip(-1)
                ACTION_SLEEP -> setSleepTimer(intent.getIntExtra(EXTRA_MINUTES, 0))
                ACTION_STOP -> stopAll()
            }
        } catch (e: RuntimeException) {
            AppLog.e("command $action", e)
        }
        if (state == STOPPED && action != null && action != ACTION_PLAY && action != ACTION_EPISODE) {
            started = false
            stopSelf()
            return START_NOT_STICKY
        }
        return if (state == PLAYING) START_STICKY else START_NOT_STICKY
    }

    private fun fromWidget(what: Int, name: String?) {
        if (destroyed) return
        try {
            when {
                name != null -> {
                    if (state != STOPPED && episodes == null && name == stationName) {
                        toggle()
                    } else {
                        val at = Catalog.indexOf(PackStore.get(this).stations, name)
                        if (at >= 0) play(at) else AppLog.d("widget: no pack for $name")
                    }
                }
                what != WIDGET_TOGGLE -> skip(what)
                state == STOPPED -> play(lastStation())
                else -> toggle()
            }
        } catch (e: RuntimeException) {
            AppLog.e("widget", e)
        }
        if (state == STOPPED) {
            started = false
            stopSelf()
        }
    }

    private fun publishWidgets() {
        val st = station
        if (state == STOPPED || st == null) {
            Widgets.off(this)
            return
        }
        val ep = episodes
        val shown = if (ep != null) st.coverOf(ep.index()) else st
        Widgets.on(this, shown, if (ep == null) stationName else "", label(), title, artist, state == PLAYING)
    }

    override fun onDestroy() {
        AppLog.d("MediaLibraryService destroyed")
        destroyed = true
        Widgets.off(this)
        PackStore.removeListener(this)
        audio?.unregisterAudioDeviceCallback(deviceCallback)
        getSharedPreferences(PREFS, MODE_PRIVATE).unregisterOnSharedPreferenceChangeListener(settingsListener)
        handler.removeCallbacksAndMessages(null)
        engine?.stop()
        closePodcast()
        unregisterReceivers()
        releaseWakeLock()
        abandonFocus()
        mediaSession?.release()
        mediaSession = null
        bridgePlayer = null
        super.onDestroy()
    }

    private fun ensureStarted() {
        if (started) return
        try {
            startService(Intent(this, RadioService::class.java))
            started = true
        } catch (e: RuntimeException) {
            AppLog.e("startService", e)
        }
    }

    fun play(indexIn: Int) {
        ensureStarted()
        val list = PackStore.get(this).stations
        if (list.isEmpty()) {
            AppLog.d("play: no station pack (${PackStore.error})")
            stopAll()
            return
        }
        val newList = stations !== list
        stations = list
        val index = if (indexIn < 0 || indexIn >= list.size) 0 else indexIn
        handler.removeCallbacks(tickRun)
        handler.removeCallbacks(pauseTimeout)
        engine?.stop()
        closePodcast()
        stationIndex = index
        val st = list[index]
        station = st
        stationName = st.name
        title = ""
        artist = ""
        nextText = ""
        jingle = false
        itemStart = 0.0
        itemEnd = 0.0
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(PREF_LAST, stationName).apply()
        engine = newEngine(st)
        if (newList || cachedQueue.isEmpty()) rebuildQueue()
        state = PLAYING
        pausedByFocus = false
        applyDuck()
        requestFocus()
        acquireWakeLock()
        registerReceivers()
        updateSession()
        handler.post(tickRun)
        AppLog.d("play station $index: $stationName")
    }

    private fun newEngine(st: Library.Station): Engine {
        mixerRef?.release()
        val mixer = RadioMixer(this, AudioAttributes.USAGE_MEDIA, { track -> st.packOf(track) }, { clock.now() })
        mixerRef = mixer
        return Engine(
            st.programme(content(this), crossfade(this)),
            clock
        ) { track ->
            // On-device mixing first (sample-accurate starts, gain ramps, limiter); Media3 as the
            // fallback when a track has no pack entry or the mixer cannot start.
            try { mixer.open(track) } catch (_: RuntimeException) { null }
                ?: Media3PackPlayer(this, st.packOf(track)!!, "t/${track.key}", AudioAttributes.USAGE_MEDIA)
        }.apply {
            setDj(dj(this@RadioService))
        }
    }

    private fun applyProgramme() {
        val st = station
        val eng = engine
        if (st == null || eng == null || state == STOPPED || episodes != null) return
        if (eng.schedule() === st.programme(content(this), crossfade(this))) return
        AppLog.d("programme: content ${content(this)}, crossfade ${crossfade(this)} s")
        if (state == PLAYING) {
            play(stationIndex)
        } else {
            eng.stop()
            engine = newEngine(st)
            lastItemShown = null
        }
    }

    fun isPodcast(): Boolean = episodes != null
    fun isScore(): Boolean = episodes != null && station?.score != null
    fun isMusic(): Boolean = episodes != null && station?.music == true
    fun currentKey(): String = episodes?.current()?.key ?: ""
    fun label(): String {
        val st = station
        return if (st != null && (st.score != null || st.music)) Ui.nameOf(this, st) else stationName
    }
    fun repeatMode(): Int = getSharedPreferences(PREFS, MODE_PRIVATE).getInt(PREF_REPEAT, Episodes.REPEAT_OFF)

    private fun repeat() {
        if (!isMusic()) return
        val next = (repeatMode() + 1) % 3
        getSharedPreferences(PREFS, MODE_PRIVATE).edit().putInt(PREF_REPEAT, next).apply()
        episodes?.setRepeat(next)
        updateSession()
    }

    private fun shuffle() {
        if (!isMusic()) return
        val key = currentKey()
        val name = if (Music.isShuffled(stationName)) Music.listOf(stationName)
        else Music.shuffled(stationName, System.currentTimeMillis() % 1_000_000_000L, key)
        val q = PackStore.get(this).onDemand(name) ?: return
        val at = q.songs.indexOfFirst { it.key == key }.coerceAtLeast(0)
        episodes?.reorder(q.songs, at)
        station = q
        stationName = q.name
        rebuildQueue()
        onEpisodeChanged()
    }

    fun episodeIndex(): Int = episodes?.index() ?: -1
    fun position(): Double = episodes?.position() ?: 0.0
    fun duration(): Double = episodes?.duration() ?: 0.0
    fun mixDone(): Int = episodes?.loadingDone() ?: 0
    fun mixTotal(): Int = episodes?.loadingTotal() ?: 0

    fun currentScoreMix(): ScoreMix? {
        if (!isScore()) return null
        val st = station ?: return null
        val t = episodes?.current() ?: return null
        return st.mixOf(t)
    }

    internal fun currentScorePack(): Pack? {
        if (!isScore()) return null
        val st = station ?: return null
        val t = episodes?.current() ?: return null
        return st.packOf(t)
    }

    fun pauseIfPlaying() {
        if (state == PLAYING) {
            pausedByFocus = false
            pauseInternal()
        }
    }

    fun currentScoreCoverColor(): Int {
        val st = station ?: return StationColor.plain().tint
        val idx = episodeIndex()
        return if (idx >= 0) Logos.color(st.coverOf(idx)).tint else Logos.color(st).tint
    }

    fun isLiveStemPlayer(): Boolean = episodes?.currentPlayer() is ScoreMixPlayer

    fun soloStems(): Set<String> = (episodes?.currentPlayer() as? ScoreMixPlayer)?.soloStems ?: pendingSoloStems

    fun mutedStems(): Set<String> = (episodes?.currentPlayer() as? ScoreMixPlayer)?.mutedStems ?: pendingMutedStems

    fun ensureLiveStemPlayer(): Boolean {
        if (!isScore()) return false
        val ep = episodes ?: return false
        if (ep.currentPlayer() is ScoreMixPlayer) return true
        val st = station ?: return false
        val track = ep.current() ?: return false
        val mix = st.mixOf(track) ?: return false
        val pk = st.packOf(track) ?: return false
        val pos = ep.position()
        val ck = MixCache.keyFor(pk, track.key)
        val cacheKey = if (MixCache.existing(this, ck) != null) null else ck
        val live = ScoreMixPlayer(pk, mix, AudioAttributes.USAGE_MEDIA, this, cacheKey, AudioConfig.floatDecode(this))
        live.soloStems = pendingSoloStems
        live.mutedStems = pendingMutedStems
        ep.replacePlayer(live, pos)
        episodeLoading = true
        if (state == PLAYING) {
            handler.removeCallbacks(tickRun)
            handler.post(tickRun)
        }
        updateSession()
        return true
    }

    fun toggleSelectLayer(layerKey: String) {
        val next = LinkedHashSet(soloStems())
        if (!next.add(layerKey)) next.remove(layerKey)
        pendingSoloStems = next
        if (next.isNotEmpty()) {
            // Unmute if it was muted
            if (layerKey in pendingMutedStems) {
                pendingMutedStems = pendingMutedStems - layerKey
            }
            ensureLiveStemPlayer()
        }
        (episodes?.currentPlayer() as? ScoreMixPlayer)?.let {
            it.soloStems = pendingSoloStems
            it.mutedStems = pendingMutedStems
        }
    }

    fun toggleMuteStem(layerKey: String) {
        ensureLiveStemPlayer()
        val next = LinkedHashSet(mutedStems())
        if (!next.add(layerKey)) next.remove(layerKey)
        pendingMutedStems = next
        if (layerKey in next && layerKey in pendingSoloStems) {
            pendingSoloStems = pendingSoloStems - layerKey
        }
        (episodes?.currentPlayer() as? ScoreMixPlayer)?.let {
            it.mutedStems = pendingMutedStems
            it.soloStems = pendingSoloStems
        }
    }

    fun clearStemFilters() {
        pendingSoloStems = emptySet()
        pendingMutedStems = emptySet()
        (episodes?.currentPlayer() as? ScoreMixPlayer)?.let {
            it.soloStems = emptySet()
            it.mutedStems = emptySet()
        }
    }

    fun playSingleLayer(layerKey: String, firstSec: Double?, activeNow: Boolean) {
        pendingMutedStems = emptySet()
        pendingSoloStems = setOf(layerKey)
        ensureLiveStemPlayer()
        (episodes?.currentPlayer() as? ScoreMixPlayer)?.let {
            it.mutedStems = emptySet()
            it.soloStems = pendingSoloStems
        }
        if (!activeNow && firstSec != null) {
            seek(firstSec)
        }
        if (state == PAUSED) {
            resumeLive()
        }
    }

    fun playSelectedLayers(selectedLayers: List<ScoreMix.LayerInfo>, curFrame: Long) {
        if (selectedLayers.isNotEmpty()) {
            ensureLiveStemPlayer()
            val anyActive = selectedLayers.any { it.isActiveAt(curFrame) }
            if (!anyActive) {
                val earliest = selectedLayers.minOf { it.firstFrame }
                seek(earliest / ScoreMix.RATE.toDouble())
            }
        }
        if (state == PAUSED) {
            resumeLive()
        } else {
            toggle()
        }
    }

    private fun newEpisodes(p: Library.Station): Episodes {
        val memory: Episodes.Memory = if (p.score == null && !p.music) Heard(this) else FROM_THE_START
        return Episodes(
            p.songs,
            { track ->
                val mix = p.mixOf(track)
                if (mix != null) {
                    val pk = p.packOf(track)!!
                    val ck = MixCache.keyFor(pk, track.key)
                    val cached = if (AudioConfig.liveMix(this)) null else MixCache.existing(this, ck)
                    if (cached != null) Media3PackPlayer(this, cached, AudioAttributes.USAGE_MEDIA)
                    else ScoreMixPlayer(pk, mix, AudioAttributes.USAGE_MEDIA, this, ck, AudioConfig.floatDecode(this))
                } else {
                    Media3PackPlayer(this, p.packOf(track)!!, "t/${track.key}", AudioAttributes.USAGE_MEDIA)
                }
            },
            memory
        ).apply {
            if (p.music) setRepeat(repeatMode())
        }
    }

    fun playEpisode(name: String, indexIn: Int) {
        ensureStarted()
        val p = PackStore.get(this).onDemand(name)
        if (p == null) {
            AppLog.d("no pack for $name")
            if (state == STOPPED) stopAll()
            return
        }
        handler.removeCallbacks(tickRun)
        handler.removeCallbacks(pauseTimeout)
        engine?.stop()
        engine = null
        mixerRef?.release()
        mixerRef = null
        stations = null
        stationIndex = -1
        val index = indexIn.coerceIn(0, p.songs.size - 1)
        if (episodes == null || station !== p) {
            closePodcast()
            episodes = newEpisodes(p).also { it.open(index, true) }
        } else if (episodes!!.index() != index) {
            episodes!!.open(index, true)
        } else {
            episodes!!.play()
        }
        station = p
        stationName = p.name
        if (p.music) {
            val stName = p.coverOf(index).name
            if (Catalog.indexOf(PackStore.get(this).stations, stName) >= 0) {
                getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(PREF_LAST, stName).apply()
            }
        }
        jingle = false
        itemStart = 0.0
        itemEnd = 0.0
        state = PLAYING
        pausedByFocus = false
        applyDuck()
        requestFocus()
        acquireWakeLock()
        registerReceivers()
        rebuildQueue()
        onEpisodeChanged()
        handler.post(tickRun)
        AppLog.d("podcast $name, episode ${index + 1}")
    }

    private fun onEpisodeChanged() {
        val ep = episodes ?: return
        val st = station ?: return
        pendingSoloStems = emptySet()
        pendingMutedStems = emptySet()
        val more = ep.index() + 1 < ep.count()
        when {
            isScore() -> {
                val t = st.songs[ep.index()]
                title = t.title
                artist = t.artist
                nextText = if (!more) "" else st.songs[ep.index() + 1].title
                if (t.artist != queueSub) rebuildQueue()
            }
            isMusic() -> {
                val t = st.songs[ep.index()]
                title = t.title
                artist = t.artist
                val n = if (!more) null else st.songs[ep.index() + 1]
                nextText = if (n == null) "" else "${n.artist} - ${n.title}"
                if (ep.index() < queueFrom || (ep.index() >= queueTo - 5 && queueTo < ep.count())) rebuildQueue()
            }
            else -> {
                val at = ep.index()
                title = Ui.episodeName(this, st, at)
                artist = if (st.songs[at].title.isEmpty()) "" else getString(R.string.episode_n, at + 1)
                nextText = if (more) Ui.episodeName(this, st, at + 1) else ""
                Heard(this).setLast(stationName, ep.index())
            }
        }
        episodeLoading = ep.isLoading()
        acquireWakeLock()
        updateSession()
    }

    private fun tickEpisodes() {
        val ep = episodes ?: return
        val changed = ep.tick()
        if (ep.hasEnded()) {
            AppLog.d("podcast: the last episode is over")
            stopAll()
            return
        }
        when {
            changed -> onEpisodeChanged()
            ep.hasFailed() -> {
                AppLog.d("podcast: episode cannot be played")
                pauseInternal()
                title = getString(if (isScore() || isMusic()) R.string.piece_error else R.string.episode_error)
                updateSession()
                return
            }
            episodeLoading && !ep.isLoading() -> {
                episodeLoading = false
                updateSession()
            }
        }
        checkSleepTimer()
    }

    fun seek(seconds: Double) {
        val ep = episodes ?: return
        ep.seekTo(seconds)
        updateSession()
    }

    fun jump(seconds: Int) {
        val ep = episodes ?: return
        ep.jump(seconds.toDouble())
        updateSession()
    }

    private fun closePodcast() {
        episodes?.release()
        episodes = null
        station = null
        pendingSoloStems = emptySet()
        pendingMutedStems = emptySet()
    }

    override fun onStationsChanged() {
        cachedArtworkSource = null
        cachedArtworkBitmap = null
        if (state != STOPPED && episodes != null) {
            val now = PackStore.get(this).onDemand(stationName)
            if (now == null) {
                AppLog.d("the pack of $stationName is gone: stop")
                stopAll()
            } else if (now !== station) {
                var episode = episodes!!.index()
                val key = currentKey()
                val idx = now.songs.indexOfFirst { it.key == key }
                if (idx >= 0) episode = idx
                episodes!!.release()
                station = now
                episodes = newEpisodes(now).also { it.open(episode, state == PLAYING) }
                rebuildQueue()
                onEpisodeChanged()
            }
        } else if (state != STOPPED) {
            val list = PackStore.get(this).stations
            applyProgramme()
            val idx = Catalog.indexOf(list, stationName)
            when {
                idx < 0 -> {
                    AppLog.d("the pack of $stationName is gone: stop")
                    stopAll()
                }
                list[idx] !== station && state == PLAYING -> {
                    AppLog.d("new pack for $stationName")
                    play(idx)
                }
                else -> {
                    if (list[idx] !== station) {
                        station = list[idx]
                        engine?.stop()
                        engine = newEngine(station!!)
                    }
                    stations = list
                    stationIndex = idx
                    rebuildQueue()
                    updateSession()
                }
            }
        } else {
            stations = null
            cachedQueue = emptyList()
        }
        mediaSession?.let { s ->
            s.notifyChildrenChanged(ROOT, 0, null)
            s.notifyChildrenChanged(PODCASTS, 0, null)
            s.notifyChildrenChanged(SCORE, 0, null)
            s.notifyChildrenChanged(SONGS, 0, null)
        }
    }

    fun toggle() {
        if (state == PLAYING) {
            pausedByFocus = false
            pauseInternal()
        } else if (state == PAUSED) {
            resumeLive()
        }
    }

    fun skip(delta: Int) {
        val ep = episodes
        if (ep != null) {
            val changed = if (delta > 0) ep.next() else ep.previous()
            if (changed) onEpisodeChanged() else updateSession()
            return
        }
        val list = stations ?: PackStore.get(this).stations.also { stations = it }
        if (list.isEmpty()) return
        val base = if (stationIndex >= 0) stationIndex else lastStation(list)
        play(((base + delta) % list.size + list.size) % list.size)
    }

    private fun pauseInternal() {
        if (state != PLAYING) return
        state = PAUSED
        handler.removeCallbacks(tickRun)
        engine?.stop()
        episodes?.pause()
        unregisterNoisy()
        releaseWakeLock()
        lastItemShown = null
        updateSession()
        handler.postDelayed(pauseTimeout, PAUSE_TIMEOUT_MS)
        AppLog.d("paused")
    }

    private fun resumeLive() {
        if (station == null || state == PLAYING || (engine == null && episodes == null)) return
        handler.removeCallbacks(pauseTimeout)
        state = PLAYING
        val ep = episodes
        if (ep != null) {
            val again = ep.hasFailed()
            ep.play()
            if (again) onEpisodeChanged()
        } else {
            engine?.resync()
        }
        requestFocus()
        acquireWakeLock()
        registerReceivers()
        updateSession()
        mediaSession?.let { onUpdateNotification(it, /* startInForegroundRequired = */ true) }
        handler.removeCallbacks(tickRun)
        handler.post(tickRun)
        AppLog.d("resumed live")
    }

    fun stopAll() {
        AppLog.d("stop")
        state = STOPPED
        started = false
        handler.removeCallbacksAndMessages(null)
        engine?.stop()
        engine = null
        mixerRef?.release()
        mixerRef = null
        closePodcast()
        unregisterReceivers()
        releaseWakeLock()
        abandonFocus()
        sleepAt = 0L
        stationIndex = -1
        title = ""
        artist = ""
        nextText = ""
        lastItemShown = null
        partShown = -2
        cachedQueue = emptyList()
        updateSession()
        stopSelf()
    }

    fun setSleepTimer(minutes: Int) {
        sleepAt = if (minutes > 0) System.currentTimeMillis() + minutes * 60_000L else 0L
        AppLog.d(if (minutes > 0) "sleep timer set: $minutes min" else "sleep timer off")
        applyDuck()
    }

    private fun checkSleepTimer() {
        if (sleepAt == 0L) return
        val left = sleepAt - System.currentTimeMillis()
        if (left <= 0) {
            AppLog.d("sleep timer: stopping")
            stopAll()
        } else if (left < SLEEP_FADE_MS) {
            applyDuck()
        }
    }

    private fun applyDuck() {
        var sleep = 1f
        if (sleepAt > 0L) {
            val left = sleepAt - System.currentTimeMillis()
            if (left < SLEEP_FADE_MS) sleep = maxOf(0f, left / SLEEP_FADE_MS.toFloat())
        }
        engine?.setDuck(focusDuck * sleep)
        episodes?.setVolume(focusDuck * sleep)
    }

    private fun updatePart() {
        val it = engine?.current() ?: return
        if (it.kind != Schedule.SONG || it.track.partStart == null || it !== lastItemShown) return
        val k = it.track.partAt(System.currentTimeMillis() / 1000.0 - it.start)
        if (k == partShown) return
        partShown = k
        val named = k >= 0 && it.track.partTitle!![k].isNotEmpty()
        title = if (named) it.track.partTitle[k] else it.track.title
        artist = if (named) it.track.partArtist!![k] else it.track.artist
        updateSession()
    }

    private fun onItemChanged() {
        val eng = engine ?: return
        val it = eng.current() ?: return
        if (it === lastItemShown) return
        lastItemShown = it
        partShown = -2
        jingle = it.jingle
        title = itemTitle(this, it)
        artist = itemArtist(this, it)
        itemStart = it.start
        itemEnd = it.end
        val nx = eng.itemAfter(it)
        nextText = when {
            nx == null -> ""
            nx.ad -> getString(R.string.advert)
            nx.kind != Schedule.SONG -> itemTitle(this, nx)
            nx.track.artist.isEmpty() -> nx.track.title
            else -> "${nx.track.artist} - ${nx.track.title}"
        }
        AppLog.d(
            "on air: ${if (jingle) "jingle" else "$artist - $title"} (${it.track.key})" +
                if (eng.failures() > 0) ", player failures so far: ${eng.failures()}" else ""
        )
        acquireWakeLock()
        updateSession()
    }

    private fun updateSession() {
        publishWidgets()
        bridgePlayer?.notifyStateChanged()
    }

    private fun logo(): Bitmap? {
        val st = station ?: return null
        val ep = episodes
        val cover = if (ep != null) st.coverOf(ep.index()) else st
        if (cover === cachedArtworkSource && cachedArtworkBitmap != null) {
            return cachedArtworkBitmap
        }
        val raw = Logos.get(cover, 256)
        val w = 512
        val h = 256
        val out = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
        val canvas = android.graphics.Canvas(out)
        val paint = android.graphics.Paint(android.graphics.Paint.FILTER_BITMAP_FLAG or android.graphics.Paint.ANTI_ALIAS_FLAG)
        val pad = 16
        val box = h - pad * 2
        val left = (w - box) / 2
        val right = left + box
        val rw = raw.width
        val rh = raw.height
        val strip = maxOf(1, rw / 64)

        // Draw crisp centered logo, then seamlessly extend its edge strips to fill 2:1 (no seams, no ghosting)
        canvas.drawBitmap(raw, null, android.graphics.Rect(left, pad, right, pad + box), paint)
        canvas.drawBitmap(raw, android.graphics.Rect(0, 0, strip, rh), android.graphics.Rect(0, pad, left, pad + box), paint)
        canvas.drawBitmap(raw, android.graphics.Rect(rw - strip, 0, rw, rh), android.graphics.Rect(right, pad, w, pad + box), paint)
        // Extend top & bottom edge rows across full width
        val topRow = Bitmap.createBitmap(out, 0, pad, w, 2)
        canvas.drawBitmap(topRow, null, android.graphics.Rect(0, 0, w, pad), paint)
        topRow.recycle()
        val botRow = Bitmap.createBitmap(out, 0, pad + box - 2, w, 2)
        canvas.drawBitmap(botRow, null, android.graphics.Rect(0, pad + box, w, h), paint)
        botRow.recycle()

        cachedArtworkSource = cover
        cachedArtworkBitmap = out
        return out
    }

    private fun registerReceivers() {
        if (!noisyRegistered) {
            registerReceiver(noisyReceiver, IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY))
            noisyRegistered = true
        }
        if (!timeRegistered) {
            registerReceiver(timeReceiver, IntentFilter(Intent.ACTION_TIME_CHANGED))
            timeRegistered = true
        }
    }

    private fun unregisterNoisy() {
        if (noisyRegistered) {
            try { unregisterReceiver(noisyReceiver) } catch (_: IllegalArgumentException) {}
            noisyRegistered = false
        }
    }

    private fun unregisterReceivers() {
        unregisterNoisy()
        if (timeRegistered) {
            try { unregisterReceiver(timeReceiver) } catch (_: IllegalArgumentException) {}
            timeRegistered = false
        }
    }

    private fun requestFocus() {
        val am = audio ?: return
        val req = focusRequest ?: AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(AudioConfig.platformAttributes(this, AudioAttributes.USAGE_MEDIA))
            .setOnAudioFocusChangeListener(focusListener)
            .build().also { focusRequest = it }
        am.requestAudioFocus(req)
    }

    private fun abandonFocus() {
        val am = audio ?: return
        focusRequest?.let { am.abandonAudioFocusRequest(it) }
    }

    private fun acquireWakeLock() {
        val wl = wakeLock ?: (getSystemService(Context.POWER_SERVICE) as PowerManager)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "awcradio:play")
            .apply { setReferenceCounted(false) }
            .also { wakeLock = it }
        wl.acquire(WAKE_LOCK_MS)
        lastWakeRenewMs = System.currentTimeMillis()
    }

    private fun releaseWakeLock() {
        if (wakeLock?.isHeld == true) wakeLock?.release()
    }
}
