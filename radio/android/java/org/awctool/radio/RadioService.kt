package org.awctool.radio

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.ServiceInfo
import android.graphics.Bitmap
import android.graphics.drawable.Icon
import android.media.AudioAttributes
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.media.MediaDescription
import android.media.MediaMetadata
import android.media.browse.MediaBrowser
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.os.Binder
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.service.media.MediaBrowserService
import java.util.Locale
import java.util.concurrent.Executors

/**
 * Foreground playback service for live UTC radio (Engine + Media3PackPlayer) and on-demand
 * podcasts, music queues, and interactive score pieces (Episodes + Media3PackPlayer / ScoreMixPlayer).
 * Zero deprecated APIs (minSdk 29+, targetSdk 37).
 */
class RadioService : MediaBrowserService(), PackStore.Listener {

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

        private val browseWorker = Executors.newSingleThreadExecutor { r -> Thread(r, "awc-browse") }

        private val FROM_THE_START = object : Episodes.Memory {
            override fun position(key: String): Double = 0.0
            override fun remember(key: String, position: Double, heard: Boolean) {}
        }

        private fun norm(s: String): String = s.lowercase(Locale.ROOT).replace(Regex("[^a-z0-9]+"), "")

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
    private var audio: AudioManager? = null
    private var focusRequest: AudioFocusRequest? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var session: MediaSession? = null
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

    override fun onBind(intent: Intent?): IBinder? {
        if (intent != null && SERVICE_INTERFACE == intent.action) return super.onBind(intent)
        return binder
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

    override fun onCreate() {
        super.onCreate()
        AppLog.init(this)
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        audio = am
        am.registerAudioDeviceCallback(deviceCallback, handler)
        val ch = NotificationChannel(CHANNEL, getString(R.string.notif_channel), NotificationManager.IMPORTANCE_LOW).apply {
            setShowBadge(false)
        }
        (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(ch)
        val ms = MediaSession(this, "AWCRadioNext")
        ms.setCallback(object : MediaSession.Callback() {
            override fun onPlay() {
                if (state == PAUSED) resumeLive() else if (state == STOPPED) play(lastStation())
            }
            override fun onPause() {
                pausedByFocus = false
                pauseInternal()
            }
            override fun onStop() = stopAll()
            override fun onSkipToNext() = skip(+1)
            override fun onSkipToPrevious() = skip(-1)
            override fun onSeekTo(pos: Long) = seek(pos / 1000.0)
            override fun onRewind() = jump(-BACK_SECONDS)
            override fun onFastForward() = jump(FORWARD_SECONDS)
            override fun onCustomAction(action: String, extras: Bundle?) {
                if (action == ACTION_JUMP && extras != null) jump(extras.getInt(EXTRA_SECONDS))
            }
            override fun onPlayFromMediaId(mediaId: String?, extras: Bundle?) {
                if (mediaId != null && mediaId.startsWith(EPISODE_ID)) {
                    playEpisodeId(mediaId)
                    return
                }
                val idx = stationOfMediaId(mediaId)
                AppLog.d("play from media id $mediaId -> $idx")
                if (idx >= 0) play(idx)
                else if (mediaId == NOPACK) showError(getString(R.string.auto_no_pack))
            }
            override fun onSkipToQueueItem(id: Long) {
                if (id < 0) return
                if (episodes != null) playEpisode(stationName, id.toInt()) else play(id.toInt())
            }
            override fun onPlayFromSearch(query: String?, extras: Bundle?) {
                val idx = stationForQuery(query)
                AppLog.d("play from search '$query' -> $idx")
                play(idx)
            }
        })
        val open = Intent(this, MainActivity::class.java).setFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        ms.setSessionActivity(PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE))
        session = ms
        sessionToken = ms.sessionToken
        PackStore.addListener(this)
        getSharedPreferences(PREFS, MODE_PRIVATE).registerOnSharedPreferenceChangeListener(settingsListener)
        AppLog.d("service created")
    }

    override fun onGetRoot(clientPackageName: String, clientUid: Int, rootHints: Bundle?): BrowserRoot {
        val extras = Bundle().apply {
            putBoolean(STYLE_SUPPORTED, true)
            putInt(STYLE_PLAYABLE, STYLE_GRID)
            putInt(STYLE_BROWSABLE, STYLE_LIST)
        }
        return if (rootHints != null && rootHints.getBoolean(BrowserRoot.EXTRA_RECENT, false)) {
            BrowserRoot(RECENT, extras)
        } else {
            BrowserRoot(ROOT, extras)
        }
    }

    override fun onLoadChildren(parentId: String, result: Result<List<MediaBrowser.MediaItem>>) {
        result.detach()
        val ctx = applicationContext
        PackStore.refresh(ctx, null)
        browseWorker.execute { result.sendResult(children(parentId)) }
    }

    internal fun children(parentId: String): List<MediaBrowser.MediaItem> {
        val ctx = applicationContext
        val out = ArrayList<MediaBrowser.MediaItem>()
        try {
            val catalog = PackStore.get(ctx)
            val list = catalog.stations
            when {
                parentId == SONGS -> {
                    for (p in catalog.music().playlists) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(PLAYLIST_ID + p.name)
                                    .setTitle(p.name).setSubtitle(getString(R.string.songs_count, p.songs.size))
                                    .setIconBitmap(Logos.get(p.cover, 192)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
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
                                MediaBrowser.MediaItem(
                                    MediaDescription.Builder().setMediaId("$EPISODE_ID${Music.LIST}${p.name}#$i")
                                        .setTitle(t.title).setSubtitle(t.artist)
                                        .setIconBitmap(Logos.get(p.cover, 192)).build(),
                                    MediaBrowser.MediaItem.FLAG_PLAYABLE
                                )
                            )
                        }
                    }
                }
                parentId == PODCASTS -> {
                    for (p in catalog.podcasts) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(PODCAST_ID + p.name)
                                    .setTitle(p.name).setSubtitle(getString(R.string.episodes_count, p.songs.size))
                                    .setIconBitmap(Logos.get(p, 192)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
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
                                MediaBrowser.MediaItem(
                                    MediaDescription.Builder().setMediaId("$EPISODE_ID${p.name}#$i")
                                        .setTitle(Ui.episodeName(ctx, p, i)).setSubtitle(sub)
                                        .setIconBitmap(Logos.get(p, 192)).build(),
                                    MediaBrowser.MediaItem.FLAG_PLAYABLE
                                )
                            )
                        }
                    }
                }
                parentId == SCORE -> {
                    for (g in catalog.scores) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(SCORE_ID + g.name)
                                    .setTitle(Ui.nameOf(ctx, g))
                                    .setSubtitle(resources.getQuantityString(R.plurals.pieces_count, g.songs.size, g.songs.size))
                                    .setIconBitmap(Logos.get(g, 192)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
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
                                out.add(
                                    MediaBrowser.MediaItem(
                                        MediaDescription.Builder().setMediaId("$SCORE_SUB_ID${g.name}#${t.artist}")
                                            .setTitle(t.artist).build(),
                                        MediaBrowser.MediaItem.FLAG_BROWSABLE
                                    )
                                )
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
                                MediaBrowser.MediaItem(
                                    MediaDescription.Builder().setMediaId("$EPISODE_ID${g.name}#$i")
                                        .setTitle(t.title).setSubtitle(Ui.fmt(t.sec))
                                        .setIconBitmap(Logos.get(g, 192)).build(),
                                    MediaBrowser.MediaItem.FLAG_PLAYABLE
                                )
                            )
                        }
                    }
                }
                list.isEmpty() && catalog.podcasts.isEmpty() && catalog.scores.isEmpty() -> {
                    out.add(
                        MediaBrowser.MediaItem(
                            MediaDescription.Builder().setMediaId(NOPACK)
                                .setTitle(getString(R.string.auto_no_pack)).build(),
                            MediaBrowser.MediaItem.FLAG_PLAYABLE
                        )
                    )
                }
                else -> {
                    val only = if (parentId == RECENT) lastStation(list) else -1
                    for (i in list.indices) {
                        if (parentId == RECENT && i != only) continue
                        val st = list[i]
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(STATION_ID + st.name)
                                    .setTitle(st.name)
                                    .setSubtitle(getString(if (st.talk) R.string.shows_count else R.string.songs_count, st.songs.size))
                                    .setIconBitmap(Logos.get(st, 192)).build(),
                                MediaBrowser.MediaItem.FLAG_PLAYABLE
                            )
                        )
                    }
                    if (parentId == ROOT && catalog.music().playlists.isNotEmpty()) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(SONGS).setTitle(getString(R.string.tab_music)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
                            )
                        )
                    }
                    if (parentId == ROOT && catalog.podcasts.isNotEmpty()) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(PODCASTS).setTitle(getString(R.string.tab_podcasts)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
                            )
                        )
                    }
                    if (parentId == ROOT && catalog.scores.isNotEmpty()) {
                        out.add(
                            MediaBrowser.MediaItem(
                                MediaDescription.Builder().setMediaId(SCORE).setTitle(getString(R.string.tab_score)).build(),
                                MediaBrowser.MediaItem.FLAG_BROWSABLE
                            )
                        )
                    }
                }
            }
        } catch (e: RuntimeException) {
            AppLog.e("browse $parentId", e)
        }
        return out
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

    private fun showError(message: String) {
        val ms = session ?: return
        ms.isActive = true
        ms.setPlaybackState(PlaybackState.Builder().setState(PlaybackState.STATE_ERROR, 0, 0f).setErrorMessage(message).build())
    }

    private fun publishQueue() {
        val ms = session ?: return
        val q = ArrayList<MediaSession.QueueItem>()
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
                val d = MediaDescription.Builder()
                    .setMediaId("$EPISODE_ID$stationName#$i")
                    .setTitle(if (score || music) st.songs[i].title else Ui.episodeName(this, st, i))
                if (music) d.setSubtitle(st.songs[i].artist)
                q.add(MediaSession.QueueItem(d.build(), i.toLong()))
            }
            ms.setQueue(q)
            ms.setQueueTitle(if (score) sub else label())
            queueSub = sub
            return
        }
        val list = stations ?: return
        for (i in list.indices) {
            q.add(
                MediaSession.QueueItem(
                    MediaDescription.Builder().setMediaId(STATION_ID + list[i].name).setTitle(list[i].name).build(),
                    i.toLong()
                )
            )
        }
        ms.setQueue(q)
        ms.setQueueTitle(getString(R.string.stations))
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action
        started = true
        try {
            when (action) {
                ACTION_WIDGET -> {
                    startForegroundNow()
                    val what = intent.getIntExtra(EXTRA_DO, WIDGET_TOGGLE)
                    val name = intent.getStringExtra(EXTRA_STATION)
                    PackStore.whenLoaded(this) { fromWidget(what, name) }
                    return START_NOT_STICKY
                }
                ACTION_PLAY -> {
                    startForegroundNow()
                    play(
                        if (intent.hasExtra(EXTRA_QUERY)) stationForQuery(intent.getStringExtra(EXTRA_QUERY))
                        else Catalog.indexOf(PackStore.get(this).stations, intent.getStringExtra(EXTRA_STATION))
                    )
                }
                ACTION_EPISODE -> {
                    startForegroundNow()
                    playEpisode(intent.getStringExtra(EXTRA_STATION) ?: "", intent.getIntExtra(EXTRA_EPISODE, 0))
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
        if (state == STOPPED && action != ACTION_PLAY && action != ACTION_EPISODE) {
            started = false
            stopSelf()
        }
        return START_NOT_STICKY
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
            stopForeground(STOP_FOREGROUND_REMOVE)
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
        val cover = if (ep != null) st.coverOf(ep.index()) else st
        Widgets.on(this, cover, if (ep == null) stationName else "", label(), title, artist, state == PLAYING)
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        if (state != PLAYING) stopAll()
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        AppLog.d("service destroyed")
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
        session?.let {
            it.isActive = false
            it.release()
        }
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
            showError(getString(R.string.auto_no_pack))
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
        if (newList) publishQueue()
        state = PLAYING
        pausedByFocus = false
        applyDuck()
        session?.isActive = true
        requestFocus()
        acquireWakeLock()
        registerReceivers()
        startForegroundNow()
        updateSession()
        handler.post(tickRun)
        AppLog.d("play station $index: $stationName")
    }

    private fun newEngine(st: Library.Station): Engine = Engine(
        st.programme(content(this), crossfade(this)),
        clock
    ) { track -> Media3PackPlayer(this, st.packOf(track)!!, "t/${track.key}", AudioAttributes.USAGE_MEDIA) }.apply {
        setDj(dj(this@RadioService))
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
        publishQueue()
        onEpisodeChanged()
    }

    fun episodeIndex(): Int = episodes?.index() ?: -1
    fun position(): Double = episodes?.position() ?: 0.0
    fun duration(): Double = episodes?.duration() ?: 0.0
    fun mixDone(): Int = episodes?.loadingDone() ?: 0
    fun mixTotal(): Int = episodes?.loadingTotal() ?: 0

    private fun newEpisodes(p: Library.Station): Episodes {
        val memory: Episodes.Memory = if (p.score == null && !p.music) Heard(this) else FROM_THE_START
        return Episodes(
            p.songs,
            { track ->
                val mix = p.mixOf(track)
                if (mix != null) {
                    val pk = p.packOf(track)!!
                    val ck = MixCache.keyFor(pk, track.key)
                    val cached = MixCache.existing(this, ck)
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
        jingle = false
        itemStart = 0.0
        itemEnd = 0.0
        state = PLAYING
        pausedByFocus = false
        applyDuck()
        session?.isActive = true
        requestFocus()
        acquireWakeLock()
        registerReceivers()
        publishQueue()
        onEpisodeChanged()
        startForegroundNow()
        handler.post(tickRun)
        AppLog.d("podcast $name, episode ${index + 1}")
    }

    private fun onEpisodeChanged() {
        val ep = episodes ?: return
        val st = station ?: return
        val more = ep.index() + 1 < ep.count()
        when {
            isScore() -> {
                val t = st.songs[ep.index()]
                title = t.title
                artist = t.artist
                nextText = if (!more) "" else st.songs[ep.index() + 1].title
                if (t.artist != queueSub) publishQueue()
            }
            isMusic() -> {
                val t = st.songs[ep.index()]
                title = t.title
                artist = t.artist
                val n = if (!more) null else st.songs[ep.index() + 1]
                nextText = if (n == null) "" else "${n.artist} - ${n.title}"
                if (ep.index() < queueFrom || (ep.index() >= queueTo - 5 && queueTo < ep.count())) publishQueue()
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
        updateNotification()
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
                updateNotification()
                return
            }
            episodeLoading && !ep.isLoading() -> {
                episodeLoading = false
                updateSession()
                updateNotification()
                publishWidgets()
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
    }

    override fun onStationsChanged() {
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
                publishQueue()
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
                    publishQueue()
                    updateSession()
                    updateNotification()
                }
            }
        } else {
            stations = null
        }
        notifyChildrenChanged(ROOT)
        notifyChildrenChanged(PODCASTS)
        notifyChildrenChanged(SCORE)
        notifyChildrenChanged(SONGS)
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
        updateNotification()
        stopForeground(STOP_FOREGROUND_DETACH)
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
        startForegroundNow()
        updateSession()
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
        closePodcast()
        unregisterReceivers()
        releaseWakeLock()
        abandonFocus()
        sleepAt = 0L
        stationIndex = -1
        title = ""
        artist = ""
        nextText = ""
        stationName = ""
        stations = null
        session?.let {
            it.setPlaybackState(PlaybackState.Builder().setState(PlaybackState.STATE_STOPPED, 0, 0f).build())
            it.isActive = false
        }
        Widgets.off(this)
        stopForeground(STOP_FOREGROUND_REMOVE)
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
        updateNotification()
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
        updateNotification()
    }

    private fun updateSession() {
        publishWidgets()
        val ms = session ?: return
        val ps = when (state) {
            PLAYING -> PlaybackState.STATE_PLAYING
            PAUSED -> PlaybackState.STATE_PAUSED
            else -> PlaybackState.STATE_STOPPED
        }
        if (episodes != null) {
            updatePodcastSession(ms, ps)
            return
        }
        val md = MediaMetadata.Builder()
            .putString(MediaMetadata.METADATA_KEY_TITLE, title.ifEmpty { stationName })
            .putString(MediaMetadata.METADATA_KEY_ARTIST, artist.ifEmpty { stationName })
            .putString(MediaMetadata.METADATA_KEY_ALBUM, stationName)
            .putString(MediaMetadata.METADATA_KEY_DISPLAY_TITLE, title.ifEmpty { stationName })
            .putString(MediaMetadata.METADATA_KEY_DISPLAY_SUBTITLE, if (artist.isEmpty()) stationName else "$artist • $stationName")
            .putString(MediaMetadata.METADATA_KEY_MEDIA_ID, STATION_ID + stationName)
            .putLong(MediaMetadata.METADATA_KEY_DURATION, if (itemEnd > itemStart) ((itemEnd - itemStart) * 1000).toLong() else -1L)
        logo()?.let {
            md.putBitmap(MediaMetadata.METADATA_KEY_ALBUM_ART, it)
            md.putBitmap(MediaMetadata.METADATA_KEY_ART, it)
        }
        // Publish MediaMetadata BEFORE PlaybackState so Bluetooth AVRCP never times out waiting for metadata sync
        ms.setMetadata(md.build())
        val pos = if (itemStart > 0) (maxOf(0.0, System.currentTimeMillis() / 1000.0 - itemStart) * 1000).toLong() else 0L
        val actions = PlaybackState.ACTION_PLAY or PlaybackState.ACTION_PAUSE or PlaybackState.ACTION_PLAY_PAUSE or
            PlaybackState.ACTION_SKIP_TO_NEXT or PlaybackState.ACTION_SKIP_TO_PREVIOUS or PlaybackState.ACTION_STOP or
            PlaybackState.ACTION_PLAY_FROM_MEDIA_ID or PlaybackState.ACTION_PLAY_FROM_SEARCH or
            PlaybackState.ACTION_SKIP_TO_QUEUE_ITEM
        val pb = PlaybackState.Builder().setActions(actions).setState(ps, pos, if (state == PLAYING) 1f else 0f)
        if (stationIndex >= 0) pb.setActiveQueueItemId(stationIndex.toLong())
        ms.setPlaybackState(pb.build())
    }

    private fun updatePodcastSession(ms: MediaSession, ps: Int) {
        val ep = episodes ?: return
        val score = isScore()
        val music = isMusic()
        val pod = !score && !music
        val md = MediaMetadata.Builder()
            .putString(MediaMetadata.METADATA_KEY_TITLE, title)
            .putString(MediaMetadata.METADATA_KEY_ARTIST, if (pod) stationName else artist)
            .putString(MediaMetadata.METADATA_KEY_ALBUM, label())
            .putString(MediaMetadata.METADATA_KEY_DISPLAY_TITLE, title)
            .putString(
                MediaMetadata.METADATA_KEY_DISPLAY_SUBTITLE,
                when {
                    !pod -> "$artist • ${label()}"
                    artist.isEmpty() -> stationName
                    else -> "$stationName • $artist"
                }
            )
            .putString(MediaMetadata.METADATA_KEY_MEDIA_ID, "$EPISODE_ID$stationName#${ep.index()}")
            .putLong(MediaMetadata.METADATA_KEY_DURATION, (ep.duration() * 1000).toLong())
        logo()?.let {
            md.putBitmap(MediaMetadata.METADATA_KEY_ALBUM_ART, it)
            md.putBitmap(MediaMetadata.METADATA_KEY_ART, it)
        }
        // Publish MediaMetadata BEFORE PlaybackState so Bluetooth AVRCP never times out waiting for metadata sync
        ms.setMetadata(md.build())
        var actions = PlaybackState.ACTION_PLAY or PlaybackState.ACTION_PAUSE or PlaybackState.ACTION_PLAY_PAUSE or
            PlaybackState.ACTION_SKIP_TO_NEXT or PlaybackState.ACTION_SKIP_TO_PREVIOUS or PlaybackState.ACTION_STOP or
            PlaybackState.ACTION_PLAY_FROM_MEDIA_ID or PlaybackState.ACTION_PLAY_FROM_SEARCH or
            PlaybackState.ACTION_SKIP_TO_QUEUE_ITEM or PlaybackState.ACTION_SEEK_TO
        if (pod) actions = actions or PlaybackState.ACTION_REWIND or PlaybackState.ACTION_FAST_FORWARD
        val reportedState = if (ps == PlaybackState.STATE_PLAYING && ep.isLoading()) PlaybackState.STATE_BUFFERING else ps
        val pb = PlaybackState.Builder().setActions(actions)
            .setState(reportedState, (ep.position() * 1000).toLong(), if (reportedState == PlaybackState.STATE_PLAYING) 1f else 0f)
            .setActiveQueueItemId(ep.index().toLong())
        if (pod) {
            pb.addCustomAction(jumpAction(-BACK_SECONDS, R.string.act_rewind, R.drawable.ic_rewind))
                .addCustomAction(jumpAction(FORWARD_SECONDS, R.string.act_forward, R.drawable.ic_forward))
        }
        ms.setPlaybackState(pb.build())
    }

    private fun jumpAction(seconds: Int, labelRes: Int, icon: Int): PlaybackState.CustomAction {
        val b = Bundle().apply { putInt(EXTRA_SECONDS, seconds) }
        return PlaybackState.CustomAction.Builder(ACTION_JUMP, getString(labelRes), icon).setExtras(b).build()
    }

    private fun logo(): Bitmap? {
        val st = station ?: return null
        val ep = episodes
        return Logos.get(if (ep != null) st.coverOf(ep.index()) else st, 512)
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
    }

    private fun releaseWakeLock() {
        if (wakeLock?.isHeld == true) wakeLock?.release()
    }

    private fun actionIntent(action: String, code: Int): PendingIntent = PendingIntent.getService(
        this, code, Intent(this, RadioService::class.java).setAction(action),
        PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
    )

    private fun action(icon: Int, labelRes: Int, action: String, code: Int): Notification.Action =
        Notification.Action.Builder(Icon.createWithResource(this, icon), getString(labelRes), actionIntent(action, code)).build()

    private fun jumpButton(icon: Int, labelRes: Int, seconds: Int, code: Int): Notification.Action {
        val i = Intent(this, RadioService::class.java).setAction(ACTION_JUMP).putExtra(EXTRA_SECONDS, seconds)
        val p = PendingIntent.getService(this, code, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        return Notification.Action.Builder(Icon.createWithResource(this, icon), getString(labelRes), p).build()
    }

    private fun buildNotification(): Notification {
        val shown = label()
        val head = title.ifEmpty { shown.ifEmpty { getString(R.string.app_name) } }
        val text = if (state == PAUSED) getString(R.string.notif_paused, shown)
        else shown + if (artist.isEmpty()) "" else " • $artist"
        val open = Intent(this, MainActivity::class.java).setFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        val b = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_notify)
            .setContentTitle(head)
            .setContentText(text)
            .setOngoing(state == PLAYING)
            .setOnlyAlertOnce(true)
            .setShowWhen(false)
            .setCategory(Notification.CATEGORY_TRANSPORT)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setColor(Ui.SUN)
            .setContentIntent(PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE))
            .setDeleteIntent(actionIntent(ACTION_STOP, 9))
        logo()?.let { b.setLargeIcon(it) }
        val pod = episodes != null && !isScore() && !isMusic()
        if (pod) b.addAction(jumpButton(R.drawable.ic_rewind, R.string.act_rewind, -BACK_SECONDS, 5))
        else b.addAction(action(R.drawable.ic_prev, R.string.act_prev, ACTION_PREV, 1))
        if (state == PAUSED) b.addAction(action(R.drawable.ic_play, if (pod) R.string.act_resume else R.string.act_play, ACTION_TOGGLE, 2))
        else b.addAction(action(R.drawable.ic_pause, R.string.act_pause, ACTION_TOGGLE, 2))
        if (pod) b.addAction(jumpButton(R.drawable.ic_forward, R.string.act_forward, FORWARD_SECONDS, 6))
        else b.addAction(action(R.drawable.ic_next, R.string.act_next, ACTION_NEXT, 3))
        b.addAction(action(R.drawable.ic_stop, R.string.act_stop, ACTION_STOP, 4))
        val style = Notification.MediaStyle().setShowActionsInCompactView(0, 1, 2)
        session?.let { style.setMediaSession(it.sessionToken) }
        b.setStyle(style)
        return b.build()
    }

    private fun startForegroundNow() {
        try {
            startForeground(NOTIF_ID, buildNotification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
        } catch (e: RuntimeException) {
            AppLog.e("startForeground", e)
        }
    }

    private fun updateNotification() {
        if (state == STOPPED) return
        (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).notify(NOTIF_ID, buildNotification())
    }
}
