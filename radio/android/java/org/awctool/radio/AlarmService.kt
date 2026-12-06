package org.awctool.radio

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.media.MediaPlayer
import android.media.RingtoneManager
import android.media.ToneGenerator
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.os.VibrationAttributes
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import org.json.JSONObject
import java.util.Locale

/**
 * Rings a radio alarm using Media3PackPlayer (USAGE_ALARM) with automatic fallback to the phone's
 * alarm ringtone or ToneGenerator beep so an alarm can never stay silent.
 * Uses modern Android 10–17 APIs (VibratorManager API 31+, VibrationAttributes API 33+,
 * STOP_FOREGROUND_REMOVE, FOREGROUND_SERVICE_IMMEDIATE).
 */
class AlarmService : Service() {
    companion object {
        const val ACTION_RING = "org.awctool.radio.ALARM_RING"
        const val ACTION_SNOOZE = "org.awctool.radio.ALARM_SNOOZE"
        const val ACTION_DISMISS = "org.awctool.radio.ALARM_DISMISS"
        const val ACTION_KEEP = "org.awctool.radio.ALARM_KEEP"
        const val EXTRA_ALARM = "json"
        const val EXTRA_TEST = "test"

        const val RADIO_TIMEOUT_MS = 10_000L
        const val RING_LIMIT_MS = 30L * 60 * 1000
        private const val TEST_LIMIT_MS = 60_000L
        private const val NOTIF_ID = 18
        private const val CHANNEL = "alarm"
        private const val FADE_FLOOR = 0.04f

        @JvmField
        var running: AlarmService? = null

        private fun attributes(): AudioAttributes = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_ALARM)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()
    }

    @JvmField internal var alarm: Alarm? = null
    @JvmField var test: Boolean = false
    @JvmField internal var station: Library.Station? = null
    @JvmField var title: String = ""
    @JvmField var artist: String = ""
    @JvmField var fallback: Boolean = false

    private val handler = Handler(Looper.getMainLooper())
    private val players = ArrayList<Media3PackPlayer>()
    private var engine: Engine? = null
    private var tone: MediaPlayer? = null
    private var beeper: ToneGenerator? = null
    private var startedAt = 0L
    private var heardAt = 0L
    private var toneStartedAt = 0L
    private var session = 0
    private var restoreVolume = -1
    private var focusDuck = 1f
    private lateinit var audio: AudioManager
    private var focusRequest: AudioFocusRequest? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var vibrator: Vibrator? = null
    private var vibrating = false

    private val focusListener = AudioManager.OnAudioFocusChangeListener { change ->
        focusDuck = if (change == AudioManager.AUDIOFOCUS_LOSS_TRANSIENT ||
            change == AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK
        ) 0.15f else 1f
    }

    private val tick = object : Runnable {
        override fun run() {
            if (alarm == null) return
            var delay = 200L
            try {
                delay = onTick()
            } catch (e: RuntimeException) {
                AppLog.e("alarm tick", e)
                useTone("error while playing the radio")
            }
            if (alarm != null) handler.postDelayed(this, delay)
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        AppLog.init(this)
        audio = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        vibrator = resolveVibrator()
        val ch = NotificationChannel(CHANNEL, getString(R.string.notif_alarm), NotificationManager.IMPORTANCE_HIGH).apply {
            setSound(null, null)
            enableVibration(false)
            lockscreenVisibility = Notification.VISIBILITY_PUBLIC
        }
        (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(ch)
    }

    @Suppress("DEPRECATION")
    private fun resolveVibrator(): Vibrator? = if (Build.VERSION.SDK_INT >= 31) {
        (getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as? VibratorManager)?.defaultVibrator
    } else {
        getSystemService(Context.VIBRATOR_SERVICE) as? Vibrator
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action
        if (action == ACTION_RING) {
            val a = try {
                Alarm.fromJson(JSONObject(intent.getStringExtra(EXTRA_ALARM) ?: "{}"))
            } catch (e: Exception) {
                AppLog.e("unreadable alarm, ringing with defaults", e)
                Alarm()
            }
            start(a, intent.getBooleanExtra(EXTRA_TEST, false))
            return START_REDELIVER_INTENT
        }
        answer(action)
        return START_NOT_STICKY
    }

    fun answer(action: String?) {
        val a = alarm
        when {
            a != null && action == ACTION_SNOOZE -> {
                if (!test) Alarms.snooze(this, a.id)
                finishRinging("snooze")
            }
            a != null && action == ACTION_KEEP -> {
                val name = if (station != null && !fallback) station!!.name else null
                finishRinging("keep listening")
                if (name != null) listen(name)
            }
            else -> finishRinging(if (action == ACTION_DISMISS) "stopped" else "nothing to do")
        }
    }

    private fun listen(name: String) {
        val i = Intent(this, RadioService::class.java)
            .setAction(RadioService.ACTION_PLAY)
            .putExtra(RadioService.EXTRA_STATION, name)
        try {
            startForegroundService(i)
        } catch (e: RuntimeException) {
            AppLog.e("continue listening", e)
        }
    }

    private fun start(a: Alarm, isTest: Boolean) {
        silence()
        session++
        alarm = a
        test = isTest
        running = this
        station = null
        title = ""
        artist = ""
        fallback = false
        focusDuck = 1f
        startedAt = SystemClock.elapsedRealtime()
        heardAt = startedAt
        startForegroundNow()
        AppLog.d("alarm ${a.id} rings${if (isTest) " (test)" else ""}")
        if (wakeLock == null) {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "awcradio:alarm").apply {
                setReferenceCounted(false)
            }
        }
        wakeLock?.acquire(RING_LIMIT_MS + 60_000)
        setVolume(a.volume)
        requestFocus()
        if (a.vibrate) vibrate()
        handler.post(tick)
        if (!Alarms.unlocked(this)) {
            useTone("the phone has not been unlocked since it started")
            return
        }
        val mine = session
        try {
            PackStore.refresh(this) {
                if (mine == session && alarm != null && !fallback) tuneIn()
            }
        } catch (e: RuntimeException) {
            AppLog.e("alarm: station packs", e)
            useTone("the station packs cannot be read")
        }
    }

    private fun tuneIn() {
        val a = alarm ?: return
        try {
            val list = PackStore.get(this).stations
            var wanted = a.station
            if (wanted.isEmpty()) {
                wanted = getSharedPreferences(RadioService.PREFS, MODE_PRIVATE).getString(RadioService.PREF_LAST, "") ?: ""
            }
            var i = Catalog.indexOf(list, wanted)
            if (i < 0 && a.station.isEmpty() && list.isNotEmpty()) i = 0
            if (i < 0) {
                useTone(if (list.isEmpty()) "no station pack" else "the pack of $wanted is missing")
                return
            }
            val tuned = list[i]
            station = tuned
            engine = Engine(
                tuned.programme(RadioService.content(this), RadioService.crossfade(this)),
                { System.currentTimeMillis() / 1000.0 },
                { track ->
                    val p = Media3PackPlayer(this, tuned.packOf(track)!!, "t/${track.key}", AudioAttributes.USAGE_ALARM)
                    players.add(p)
                    p
                }
            ).apply {
                setDj(RadioService.dj(this@AlarmService))
                setDuck(gain())
            }
            heardAt = SystemClock.elapsedRealtime()
            updateNotification()
        } catch (e: RuntimeException) {
            AppLog.e("alarm: tune in", e)
            useTone("the station cannot be started")
        }
    }

    private fun gain(): Float {
        val a = alarm ?: return focusDuck
        var g = 1f
        val since = SystemClock.elapsedRealtime() - if (fallback) toneStartedAt else startedAt
        val fade = (if (fallback) minOf(a.fadeSec, 20) else a.fadeSec) * 1000L
        if (fade > 0 && since < fade) {
            val x = since / fade.toFloat()
            g = FADE_FLOOR + (1f - FADE_FLOOR) * x * x
        }
        return g * focusDuck
    }

    private fun onTick(): Long {
        val a = alarm ?: return 0L
        val now = SystemClock.elapsedRealtime()
        if (now - startedAt > if (test) TEST_LIMIT_MS else RING_LIMIT_MS) {
            if (!test) Alarms.missed(this, a, System.currentTimeMillis() - RING_LIMIT_MS)
            finishRinging("nobody stopped it")
            return 0L
        }
        if (fallback) {
            val t = tone
            val b = beeper
            if (t != null) {
                val g = gain()
                t.setVolume(g, g)
            } else if (b != null) {
                b.startTone(ToneGenerator.TONE_CDMA_ALERT_CALL_GUARD, 700)
                return 1200L
            }
            return 200L
        }
        var delay = 200L
        val eng = engine
        if (eng != null) {
            eng.setDuck(gain())
            delay = minOf(200L, eng.tick())
            eng.takeChanged()
            eng.current()?.let { it ->
                var t = RadioService.itemTitle(this, it)
                var ar = RadioService.itemArtist(this, it)
                if (it.kind == Schedule.SONG && it.track.partStart != null) {
                    val k = it.track.partAt(System.currentTimeMillis() / 1000.0 - it.start)
                    if (k >= 0 && it.track.partTitle!![k].isNotEmpty()) {
                        t = it.track.partTitle[k]
                        ar = it.track.partArtist!![k]
                    }
                }
                if (t != title || ar != artist) {
                    title = t
                    artist = ar
                    updateNotification()
                }
            }
            val iter = players.iterator()
            while (iter.hasNext()) {
                val player = iter.next()
                if (player.isReleased()) iter.remove()
                else if (player.isPlaying()) heardAt = now
            }
        }
        if (now - heardAt > RADIO_TIMEOUT_MS) useTone("no sound from the radio")
        return delay
    }

    private fun useTone(why: String) {
        if (alarm == null || fallback) return
        AppLog.d("alarm uses the phone's alarm tone: $why")
        stopRadio()
        fallback = true
        station = null
        title = ""
        artist = ""
        toneStartedAt = SystemClock.elapsedRealtime()
        vibrate()
        val kinds = intArrayOf(RingtoneManager.TYPE_ALARM, RingtoneManager.TYPE_RINGTONE, RingtoneManager.TYPE_NOTIFICATION)
        for (kind in kinds) {
            var mp: MediaPlayer? = null
            try {
                val uri = RingtoneManager.getDefaultUri(kind) ?: continue
                mp = MediaPlayer().apply {
                    setAudioAttributes(attributes())
                    setDataSource(this@AlarmService, uri)
                    isLooping = true
                    setOnErrorListener { m, what, extra ->
                        AppLog.d("alarm tone error $what/$extra")
                        if (m === tone) {
                            tone = null
                            m.release()
                            beep()
                        }
                        true
                    }
                    prepare()
                    val g = gain()
                    setVolume(g, g)
                    start()
                }
                tone = mp
                updateNotification()
                return
            } catch (e: Exception) {
                AppLog.d("alarm tone $kind not usable: $e")
                mp?.release()
            }
        }
        beep()
        updateNotification()
    }

    private fun beep() {
        if (beeper != null || alarm == null) return
        try {
            beeper = ToneGenerator(AudioManager.STREAM_ALARM, 100)
        } catch (e: RuntimeException) {
            AppLog.e("no tone generator", e)
        }
    }

    @Suppress("DEPRECATION")
    private fun vibrate() {
        val vib = vibrator ?: return
        if (vibrating || !vib.hasVibrator()) return
        val effect = VibrationEffect.createWaveform(longArrayOf(0, 600, 900), 0)
        try {
            if (Build.VERSION.SDK_INT >= 33) {
                val attrs = VibrationAttributes.Builder().setUsage(VibrationAttributes.USAGE_ALARM).build()
                vib.vibrate(effect, attrs)
            } else {
                vib.vibrate(effect, attributes())
            }
            vibrating = true
        } catch (e: RuntimeException) {
            AppLog.e("vibrate", e)
        }
    }

    private fun setVolume(percent: Int) {
        try {
            val max = audio.getStreamMaxVolume(AudioManager.STREAM_ALARM)
            if (restoreVolume < 0) restoreVolume = audio.getStreamVolume(AudioManager.STREAM_ALARM)
            audio.setStreamVolume(AudioManager.STREAM_ALARM, maxOf(1, Math.round(max * percent / 100f)), 0)
        } catch (e: RuntimeException) {
            AppLog.e("alarm volume", e)
        }
    }

    private fun restoreVolume() {
        if (restoreVolume < 0) return
        try {
            audio.setStreamVolume(AudioManager.STREAM_ALARM, restoreVolume, 0)
        } catch (e: RuntimeException) {
            AppLog.e("alarm volume", e)
        }
        restoreVolume = -1
    }

    private fun requestFocus() {
        val req = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(attributes())
            .setOnAudioFocusChangeListener(focusListener)
            .build()
        focusRequest = req
        audio.requestAudioFocus(req)
    }

    private fun abandonFocus() {
        focusRequest?.let { audio.abandonAudioFocusRequest(it) }
        focusRequest = null
    }

    private fun stopRadio() {
        engine?.stop()
        engine = null
        players.clear()
    }

    private fun silence() {
        handler.removeCallbacks(tick)
        stopRadio()
        tone?.release()
        tone = null
        beeper?.release()
        beeper = null
        if (vibrating) {
            vibrator?.cancel()
            vibrating = false
        }
    }

    private fun finishRinging(why: String) {
        alarm?.let { AppLog.d("alarm ${it.id} ends: $why") }
        silence()
        alarm = null
        session++
        if (running === this) running = null
        restoreVolume()
        abandonFocus()
        if (wakeLock?.isHeld == true) wakeLock?.release()
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    override fun onDestroy() {
        if (alarm != null) finishRinging("service destroyed")
        handler.removeCallbacksAndMessages(null)
        if (running === this) running = null
        super.onDestroy()
    }

    private fun action(action: String): PendingIntent = PendingIntent.getService(
        this, 0, Intent(this, AlarmService::class.java).setAction(action),
        PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
    )

    private fun button(icon: Int, label: String, what: String): Notification.Action =
        Notification.Action.Builder(Icon.createWithResource(this, icon), label, action(what)).build()

    private fun buildNotification(): Notification {
        val a = alarm!!
        val screen = PendingIntent.getActivity(
            this, 2,
            Intent(this, AlarmActivity::class.java).setFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_USER_ACTION),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val st = station
        val text = if (st == null) getString(if (fallback) R.string.alarm_tone else R.string.loading)
        else st.name + if (title.isEmpty()) "" else " • $title"
        val b = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_alarm)
            .setContentTitle(getString(R.string.alarm_ringing_title, String.format(Locale.getDefault(), "%02d:%02d", a.hour, a.minute)))
            .setContentText(text)
            .setCategory(Notification.CATEGORY_ALARM)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .setColor(Ui.SUN)
            .setOngoing(true)
            .setShowWhen(false)
            .setContentIntent(screen)
            .setFullScreenIntent(screen, true)
            .addAction(button(R.drawable.ic_alarm, getString(R.string.alarm_snooze, a.snoozeMin), ACTION_SNOOZE))
            .addAction(button(R.drawable.ic_stop, getString(R.string.alarm_stop), ACTION_DISMISS))
        if (Build.VERSION.SDK_INT >= 31) b.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        return b.build()
    }

    private fun startForegroundNow() {
        try {
            startForeground(NOTIF_ID, buildNotification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
        } catch (e: RuntimeException) {
            AppLog.e("alarm startForeground", e)
        }
    }

    private fun updateNotification() {
        if (alarm == null) return
        try {
            (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).notify(NOTIF_ID, buildNotification())
        } catch (e: RuntimeException) {
            AppLog.e("alarm notification", e)
        }
    }
}
