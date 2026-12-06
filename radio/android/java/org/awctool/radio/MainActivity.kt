package org.awctool.radio

import android.Manifest
import android.app.SearchManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.animation.DecelerateInterpolator
import android.widget.AbsListView
import android.widget.BaseAdapter
import android.widget.FrameLayout
import android.widget.GridView
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import kotlin.math.max
import kotlin.math.min

/**
 * The five tabs of the app (stations, on-demand music, podcasts, score, and alarms),
 * the mini player bar, and the full-screen radio / on-demand player overlays.
 */
class MainActivity : ComponentActivity(), PackStore.Listener {

    companion object {
        const val ACTION_SHOW_ALARMS = "org.awctool.radio.SHOW_ALARMS"
        private val SLEEP_MINUTES = intArrayOf(0, 15, 30, 45, 60, 90)
        private const val TAB_RADIO = 0
        private const val TAB_ALARMS = 1
        private const val TAB_PODCASTS = 2
        private const val TAB_SCORE = 3
        private const val TAB_MUSIC = 4
        private const val PREF_RADIO_LIST = "radioList"

        private fun set(t: TextView, s: String) {
            if (s != t.text.toString()) t.text = s
        }
    }

    private val handler = Handler(Looper.getMainLooper())
    private var stations: List<Library.Station> = emptyList()
    private var podcasts: List<Library.Station> = emptyList()
    private var scores: List<Library.Station> = emptyList()
    private lateinit var music: Music
    private var service: RadioService? = null
    private var bound = false
    private var tab = TAB_RADIO
    private var playerOpen = false

    private lateinit var root: FrameLayout
    private var grid: GridView? = null
    private var adapter: StationAdapter? = null
    private var alarms: AlarmList? = null
    private var player: PlayerScreen? = null
    private var episodePlayer: EpisodeScreen? = null
    private var overlay: View? = null
    private var podcastList: PodcastList? = null
    private var podcastShown: String? = null
    private var scoreList: ScoreList? = null
    private var scoreShown: String? = null
    private var scoreSub: String? = null
    private var scoreWords = ""
    private var musicList: MusicList? = null
    private var musicShown: String? = null
    private var musicWords = ""
    private var alarmHint: TextView? = null
    private var alarmChip: LinearLayout? = null

    private var mini: LinearLayout? = null
    private lateinit var miniLogo: ImageView
    private lateinit var miniTitle: TextView
    private lateinit var miniSub: TextView
    private lateinit var miniToggle: ImageButton
    private lateinit var miniNext: ImageButton
    private var miniPodcast = false
    private var miniPlaying: Boolean? = null
    private var heardCache: Heard? = null
    private var justCreated = false
    private lateinit var miniBar: ProgressBar
    private var miniSpinner: ProgressBar? = null
    private lateinit var miniSpinnerBg: View
    private var miniShown: Any? = null
    private var scrolledTo = -1
    private var ticks = 0

    private val pickFolderLauncher = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { res ->
        if (res.resultCode == RESULT_OK) SettingsActivity.useFolder(this, res.data)
    }

    private val requestNotificationsLauncher = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        alarms?.refresh()
    }

    private val backCallback = object : OnBackPressedCallback(false) {
        override fun handleOnBackPressed() {
            when {
                playerOpen -> openPlayer(false)
                tab == TAB_PODCASTS && podcastShown != null -> showPodcast(null)
                tab == TAB_SCORE && scoreWords.isNotEmpty() -> showScore(scoreShown, scoreSub)
                tab == TAB_SCORE && scoreShown != null -> showScore(if (scoreSub == null) null else scoreShown, null)
                tab == TAB_MUSIC && (musicShown != null || musicWords.isNotEmpty()) -> {
                    musicShown = when {
                        musicWords.isNotEmpty() -> musicShown
                        musicShown?.startsWith(Music.ARTIST) == true -> MusicList.ARTISTS
                        else -> null
                    }
                    musicWords = ""
                    buildScreen()
                }
                tab != TAB_RADIO -> showTab(TAB_RADIO)
                else -> {
                    isEnabled = false
                    onBackPressedDispatcher.onBackPressed()
                }
            }
            syncBackEnabled()
        }
    }

    private fun syncBackEnabled() {
        backCallback.isEnabled = playerOpen ||
            (tab == TAB_PODCASTS && podcastShown != null) ||
            (tab == TAB_SCORE && (scoreShown != null || scoreWords.isNotEmpty())) ||
            (tab == TAB_MUSIC && (musicShown != null || musicWords.isNotEmpty())) ||
            tab != TAB_RADIO
    }

    private val conn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            service = (binder as RadioService.LocalBinder).get()
        }

        override fun onServiceDisconnected(name: ComponentName) {
            service = null
        }
    }

    private val refresh = object : Runnable {
        override fun run() {
            try {
                update()
            } catch (e: RuntimeException) {
                AppLog.e("update", e)
            }
            handler.postDelayed(this, 250)
        }
    }

    private fun dp(v: Float): Int = Ui.dp(this, v)

    private fun isRadioList(): Boolean =
        getSharedPreferences(RadioService.PREFS, MODE_PRIVATE).getBoolean(PREF_RADIO_LIST, false)

    private fun toggleRadioList() {
        getSharedPreferences(RadioService.PREFS, MODE_PRIVATE).edit()
            .putBoolean(PREF_RADIO_LIST, !isRadioList())
            .apply()
        buildScreen()
    }

    // ------------------------------------------------------------------------------------------ screens
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        onBackPressedDispatcher.addCallback(this, backCallback)
        if (savedInstanceState != null) {
            tab = savedInstanceState.getInt("tab", TAB_RADIO)
            playerOpen = savedInstanceState.getBoolean("player", false)
            podcastShown = savedInstanceState.getString("podcast")
            scoreShown = savedInstanceState.getString("scoreGroup")
            scoreSub = savedInstanceState.getString("scoreSub")
            scoreWords = savedInstanceState.getString("scoreWords", "")
            musicShown = savedInstanceState.getString("music")
            musicWords = savedInstanceState.getString("musicWords", "")
        }
        if (ACTION_SHOW_ALARMS == intent.action) tab = TAB_ALARMS
        justCreated = true
        buildScreen()
        askForNotifications()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putInt("tab", tab)
        outState.putBoolean("player", playerOpen)
        outState.putString("podcast", podcastShown)
        outState.putString("scoreGroup", scoreShown)
        outState.putString("scoreSub", scoreSub)
        outState.putString("scoreWords", scoreWords)
        outState.putString("music", musicShown)
        outState.putString("musicWords", musicWords)
    }

    private fun askForNotifications() {
        if ((anyPack() || Alarms.list(this).isNotEmpty()) &&
            Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            requestNotificationsLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    private fun anyPack(): Boolean =
        stations.isNotEmpty() || podcasts.isNotEmpty() || scores.isNotEmpty() || music.songs.isNotEmpty()

    /** The whole screen for the current station list; called again when packs come or go. */
    private fun buildScreen() {
        grid = null
        adapter = null
        alarms = null
        mini = null
        miniShown = null
        player = null
        episodePlayer = null
        overlay = null
        podcastList = null
        scoreList = null
        musicList = null
        miniPodcast = false
        alarmChip = null
        scrolledTo = -1

        val cat = PackStore.get(this)
        stations = cat.stations
        podcasts = cat.podcasts
        scores = cat.scores
        music = cat.music()

        root = FrameLayout(this).apply { setBackgroundColor(Ui.NIGHT) }
        val main = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        root.addView(main)
        val low = resources.configuration.screenHeightDp < 480

        val head = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(20f), dp(if (low) 4f else 14f), dp(8f), dp(if (low) 2f else 8f))
        }
        val titles = LinearLayout(this).apply {
            orientation = if (low) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
            gravity = Gravity.CENTER_VERTICAL or Gravity.START
        }
        val headline = Ui.display(
            this,
            getString(
                when (tab) {
                    TAB_ALARMS -> R.string.tab_alarms
                    TAB_PODCASTS -> R.string.tab_podcasts
                    TAB_SCORE -> R.string.tab_score
                    TAB_MUSIC -> R.string.tab_music
                    else -> R.string.app_name
                }
            ),
            if (low) 26f else 34f,
            Ui.TEXT
        ).apply { includeFontPadding = true }
        titles.addView(headline)

        if (tab == TAB_RADIO) {
            val chip = LinearLayout(this).apply {
                gravity = Gravity.CENTER_VERTICAL
                setPadding(if (low) dp(20f) else 0, dp(4f), dp(12f), dp(4f))
                background = Ui.ripple(null, ColorDrawable(Color.WHITE))
                isClickable = true
                isFocusable = true
                setOnClickListener { showTab(TAB_ALARMS) }
                visibility = View.GONE
            }
            val bell = ImageView(this).apply {
                setImageResource(R.drawable.ic_alarm)
                setColorFilter(Ui.SUN)
            }
            chip.addView(bell, LinearLayout.LayoutParams(dp(16f), dp(16f)))
            val hint = Ui.text(this, "", 13f, Ui.MUTED).apply { setPadding(dp(6f), 0, 0, 0) }
            alarmHint = hint
            chip.addView(hint)
            alarmChip = chip
            titles.addView(chip)
        }
        head.addView(titles, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        if (tab == TAB_RADIO && stations.isNotEmpty()) {
            val listMode = isRadioList()
            val toggleView = Ui.icon(
                this,
                if (listMode) R.drawable.ic_grid else R.drawable.ic_list,
                getString(if (listMode) R.string.act_view_grid else R.string.act_view_list),
                48,
                Ui.TEXT
            ).apply {
                setOnClickListener { toggleRadioList() }
            }
            head.addView(toggleView, LinearLayout.LayoutParams(dp(48f), dp(48f)))
        }
        val menu = Ui.icon(this, R.drawable.ic_more, getString(R.string.act_menu), 48, Ui.TEXT).apply {
            setOnClickListener { showMenu() }
        }
        head.addView(menu, LinearLayout.LayoutParams(dp(48f), dp(48f)))
        main.addView(head)

        val fill = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f)
        when {
            tab == TAB_ALARMS -> {
                alarms = AlarmList(this).also { main.addView(it, fill) }
            }
            tab == TAB_MUSIC && anyPack() -> {
                musicList = MusicList(this, music, musicShown, musicWords, object : MusicList.Actions {
                    override fun show(view: String?) {
                        musicShown = view
                        musicWords = ""
                        buildScreen()
                    }
                    override fun searched(words: String) {
                        musicWords = words
                        syncBackEnabled()
                    }
                    override fun play(queue: String, index: Int) {
                        playEpisode(queue, index)
                    }
                }).also { main.addView(it, fill) }
            }
            tab == TAB_SCORE && anyPack() -> {
                val at = Catalog.indexOf(scores, scoreShown)
                if (at < 0) {
                    scoreShown = null
                    scoreSub = null
                }
                scoreList = ScoreList(
                    this, scores, if (at < 0) null else scores[at], scoreSub, scoreWords,
                    object : ScoreList.Actions {
                        override fun show(group: String?, sub: String?) = showScore(group, sub)
                        override fun searched(words: String) {
                            scoreWords = words
                            syncBackEnabled()
                        }
                        override fun play(group: String, piece: Int) = playEpisode(group, piece)
                    }
                ).also { main.addView(it, fill) }
            }
            tab == TAB_PODCASTS && anyPack() -> {
                val at = Catalog.indexOf(podcasts, podcastShown)
                if (at < 0) podcastShown = null
                podcastList = PodcastList(
                    this, podcasts, if (at < 0) null else podcasts[at],
                    object : PodcastList.Actions {
                        override fun show(podcast: String?) = showPodcast(podcast)
                        override fun play(podcast: String, episode: Int) = playEpisode(podcast, episode)
                    }
                ).also { main.addView(it, fill) }
            }
            stations.isEmpty() -> {
                main.addView(buildSetup(), fill)
            }
            else -> {
                val listMode = isRadioList()
                val gv = GridView(this).apply {
                    numColumns = if (listMode) 1 else columns()
                    stretchMode = GridView.STRETCH_COLUMN_WIDTH
                    horizontalSpacing = if (listMode) 0 else dp(8f)
                    verticalSpacing = dp(if (listMode) 8f else 10f)
                    setPadding(dp(12f), dp(2f), dp(12f), dp(12f))
                    clipToPadding = false
                    selector = ColorDrawable(Color.TRANSPARENT)
                    isVerticalScrollBarEnabled = false
                    isVerticalFadingEdgeEnabled = true
                    setFadingEdgeLength(dp(18f))
                    setOnItemClickListener { _, _, pos, _ -> play(pos) }
                }
                val ad = StationAdapter(listMode)
                gv.adapter = ad
                grid = gv
                adapter = ad
                main.addView(gv, fill)
            }
        }
        if (anyPack()) main.addView(buildMini())
        main.addView(buildTabs(low))

        if (stations.isNotEmpty()) {
            player = PlayerScreen(this, low, object : PlayerScreen.Actions {
                override fun close() = openPlayer(false)
                override fun toggle() = this@MainActivity.toggle()
                override fun skip(delta: Int) = this@MainActivity.skip(delta)
                override fun sleep() = showSleepSheet()
                override fun content() = showContent()
                override fun alarm() {
                    val st = shownStation()
                    AlarmEditActivity.open(this@MainActivity, 0, st?.name)
                }
            }).apply {
                visibility = View.GONE
                root.addView(this)
            }
        }
        if (podcasts.isNotEmpty() || scores.isNotEmpty() || music.songs.isNotEmpty()) {
            episodePlayer = EpisodeScreen(this, low, object : EpisodeScreen.Actions {
                override fun close() = openPlayer(false)
                override fun toggle() = this@MainActivity.toggle()
                override fun jump(seconds: Int) = this@MainActivity.jump(seconds)
                override fun seek(seconds: Double) {
                    if (service?.isPodcast() != true) return
                    startService(
                        Intent(this@MainActivity, RadioService::class.java)
                            .setAction(RadioService.ACTION_SEEK)
                            .putExtra(RadioService.EXTRA_SECONDS, seconds)
                    )
                }
                override fun skip(delta: Int) = command(if (delta < 0) RadioService.ACTION_PREV else RadioService.ACTION_NEXT)
                override fun sleep() = showSleepSheet()
                override fun shuffle() = command(RadioService.ACTION_SHUFFLE)
                override fun repeat() = command(RadioService.ACTION_REPEAT)
                override fun layers() = ScoreLayerActivity.open(this@MainActivity)
                override fun stems() = ScoreStemsActivity.open(this@MainActivity)
                override fun episodes(podcast: String) {
                    openPlayer(false)
                    when {
                        podcast.startsWith(Music.PREFIX) -> {
                            tab = TAB_MUSIC
                            val list = Music.listOf(podcast)
                            musicShown = when {
                                list == Music.ALL -> MusicList.SONGS
                                list.startsWith(Music.SEARCH) -> null
                                else -> list
                            }
                            musicWords = if (list.startsWith(Music.SEARCH)) list.substring(Music.SEARCH.length) else ""
                        }
                        Catalog.indexOf(scores, podcast) >= 0 -> {
                            tab = TAB_SCORE
                            scoreShown = podcast
                            scoreSub = if (service != null && podcast == service!!.stationName) service!!.artist else null
                            scoreWords = ""
                        }
                        else -> {
                            tab = TAB_PODCASTS
                            podcastShown = podcast
                        }
                    }
                    buildScreen()
                }
            }).apply {
                visibility = View.GONE
                root.addView(this)
            }
        }

        overlay = if (playerOpen) wantedPlayer() else null
        if (overlay != null) overlay!!.visibility = View.VISIBLE else playerOpen = false
        syncBackEnabled()
        Ui.applySystemInsets(main)
        player?.let { Ui.applySystemInsets(it) }
        episodePlayer?.let { Ui.applySystemInsets(it) }
        setContentView(root)
        update()
    }

    private fun demandOn(): Library.Station? {
        val s = service
        if (s == null || s.state == RadioService.STOPPED || !s.isPodcast()) return null
        if (s.isMusic()) return PackStore.get(this).onDemand(s.stationName)
        var i = Catalog.indexOf(podcasts, s.stationName)
        if (i >= 0) return podcasts[i]
        i = Catalog.indexOf(scores, s.stationName)
        return if (i < 0) null else scores[i]
    }

    private fun wantedPlayer(): View? = when {
        demandOn() != null && episodePlayer != null -> episodePlayer
        podcastArea() || scoreArea() || musicArea() -> null
        else -> player
    }

    private fun showPodcast(name: String?) {
        podcastShown = name
        buildScreen()
    }

    private fun showScore(group: String?, sub: String?) {
        scoreShown = group
        scoreSub = if (group == null) null else sub
        scoreWords = ""
        buildScreen()
    }

    private fun showTab(which: Int) {
        if (tab == which) return
        tab = which
        buildScreen()
    }

    private fun buildTabs(low: Boolean): View {
        val h = dp(if (low) 48f else 68f)
        return LinearLayout(this).apply {
            setBackgroundColor(Ui.SURFACE)
            addView(tabButton(TAB_RADIO, R.drawable.ic_radio, R.string.tab_radio, low), LinearLayout.LayoutParams(0, h, 1f))
            addView(tabButton(TAB_MUSIC, R.drawable.ic_music, R.string.tab_music, low), LinearLayout.LayoutParams(0, h, 1f))
            addView(tabButton(TAB_PODCASTS, R.drawable.ic_podcast, R.string.tab_podcasts, low), LinearLayout.LayoutParams(0, h, 1f))
            addView(tabButton(TAB_SCORE, R.drawable.ic_score, R.string.tab_score, low), LinearLayout.LayoutParams(0, h, 1f))
            addView(tabButton(TAB_ALARMS, R.drawable.ic_alarm, R.string.tab_alarms, low), LinearLayout.LayoutParams(0, h, 1f))
        }
    }

    private fun tabButton(which: Int, icon: Int, label: Int, low: Boolean): View {
        val on = tab == which
        val narrow = resources.configuration.screenWidthDp < 380
        return LinearLayout(this).apply {
            orientation = if (low) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            background = Ui.ripple(null, ColorDrawable(Color.WHITE))
            isClickable = true
            isFocusable = true
            isSelected = on
            contentDescription = getString(label)
            setOnClickListener { showTab(which) }

            val i = ImageView(this@MainActivity).apply {
                setImageResource(icon)
                setColorFilter(if (on) Ui.SUN else Ui.MUTED)
                setPadding(dp(16f), dp(4f), dp(16f), dp(4f))
                if (on) background = Ui.rounded(this@MainActivity, Ui.RAISED, 16f)
            }
            addView(i, LinearLayout.LayoutParams(dp(56f), dp(32f)))
            val n = Ui.oneLine(Ui.strong(this@MainActivity, getString(label), if (narrow) 11f else 12f, if (on) Ui.TEXT else Ui.MUTED)).apply {
                setPadding(if (low) dp(6f) else 0, if (low) 0 else dp(3f), 0, 0)
            }
            addView(n, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        }
    }

    private fun resumable(): Library.Station? {
        if (podcasts.isEmpty()) return null
        val i = Catalog.indexOf(podcasts, Heard(this).lastShow())
        return if (i < 0) null else podcasts[i]
    }

    private fun podcastArea(): Boolean = tab == TAB_PODCASTS && (service == null || service!!.state == RadioService.STOPPED)
    private fun musicArea(): Boolean = tab == TAB_MUSIC && (service == null || service!!.state == RadioService.STOPPED)
    private fun scoreArea(): Boolean = tab == TAB_SCORE && (service == null || service!!.state == RadioService.STOPPED)

    private fun buildMini(): View {
        val bar = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            Ui.clip(this, 20f)
            isClickable = true
            isFocusable = true
            setOnClickListener {
                val p = if (podcastArea()) resumable() else null
                if (p != null) showPodcast(p.name) else openPlayer(true)
            }
        }
        mini = bar
        miniPlaying = null
        miniShown = null
        miniPodcast = false

        val line = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(10f), dp(9f), dp(4f), dp(7f))
        }
        val logoWrap = FrameLayout(this)
        miniLogo = Ui.SquareImage(this, 12f)
        logoWrap.addView(miniLogo, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        miniSpinnerBg = View(this).apply {
            background = Ui.rounded(this@MainActivity, 0x88000000.toInt(), 12f)
            visibility = View.GONE
        }
        logoWrap.addView(miniSpinnerBg, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        miniSpinner = ProgressBar(this).apply {
            isIndeterminate = true
            indeterminateTintList = ColorStateList.valueOf(Color.WHITE)
            visibility = View.GONE
        }
        logoWrap.addView(miniSpinner, FrameLayout.LayoutParams(dp(26f), dp(26f), Gravity.CENTER))
        line.addView(logoWrap, LinearLayout.LayoutParams(dp(48f), dp(48f)))

        val col = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(12f), 0, dp(4f), 0)
        }
        miniTitle = Ui.oneLine(Ui.strong(this, "", 15f, Color.WHITE))
        miniSub = Ui.oneLine(Ui.text(this, "", 12f, 0xCCFFFFFF.toInt()))
        col.addView(miniTitle)
        col.addView(miniSub)
        line.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))

        miniToggle = Ui.icon(this, R.drawable.ic_play, getString(R.string.act_play), 48, Color.WHITE).apply {
            setOnClickListener { toggle() }
        }
        line.addView(miniToggle, LinearLayout.LayoutParams(dp(48f), dp(48f)))

        miniNext = Ui.icon(this, R.drawable.ic_next, getString(R.string.act_next), 48, Color.WHITE).apply {
            setOnClickListener {
                val on = demandOn()
                if (on != null && on.score == null && !on.music) jump(RadioService.FORWARD_SECONDS) else skip(1)
            }
        }
        line.addView(miniNext, LinearLayout.LayoutParams(dp(48f), dp(48f)))
        bar.addView(line)

        miniBar = ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 1000
            progressDrawable = Ui.progressLine(this@MainActivity, 0x33FFFFFF, Color.WHITE)
        }
        val bp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(3f)).apply {
            setMargins(dp(14f), 0, dp(14f), dp(1f))
        }
        bar.addView(miniBar, bp)
        bar.layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            setMargins(dp(10f), dp(4f), dp(10f), dp(8f))
        }
        return bar
    }

    private fun openPlayer(open: Boolean) {
        if (open == playerOpen || (open && wantedPlayer() == null)) return
        playerOpen = open
        syncBackEnabled()
        if (open) {
            overlay = wantedPlayer()
            val v = overlay ?: return
            v.animate().cancel()
            v.visibility = View.VISIBLE
            v.translationY = root.height.toFloat()
            v.animate().translationY(0f).setDuration(240).setInterpolator(DecelerateInterpolator()).start()
            update()
        } else {
            val v = overlay
            if (v != null) {
                v.animate().cancel()
                v.animate().translationY(root.height.toFloat()).setDuration(200).withEndAction {
                    if (!playerOpen || overlay !== v) v.visibility = View.GONE
                }.start()
            }
        }
    }

    private fun switchPlayer() {
        val want = wantedPlayer()
        if (want === overlay) return
        val over = overlay != null && overlay === episodePlayer && (service == null || service!!.state == RadioService.STOPPED)
        if (want == null || over) {
            openPlayer(false)
            return
        }
        overlay?.apply {
            animate().cancel()
            visibility = View.GONE
        }
        overlay = want
        want.animate().cancel()
        want.translationY = 0f
        want.visibility = View.VISIBLE
    }

    override fun onStationsChanged() {
        val top = grid?.firstVisiblePosition ?: 0
        buildScreen()
        grid?.setSelection(top)
        askForNotifications()
        handleVoice(intent)
    }

    private fun columns(): Int = max(3, min(8, resources.configuration.screenWidthDp / 118))

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        val top = grid?.firstVisiblePosition ?: 0
        buildScreen()
        grid?.setSelection(top)
    }

    private fun buildSetup(): View {
        val setup = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(dp(32f), dp(16f), dp(32f), dp(32f))
        }
        val ico = ImageView(this).apply {
            setImageResource(R.drawable.logo)
            Ui.clip(this, 30f)
            elevation = dp(10f).toFloat()
        }
        setup.addView(ico, LinearLayout.LayoutParams(dp(128f), dp(128f)))
        val chosen = PackStore.folder(this) != null
        val head = Ui.display(this, getString(if (chosen) R.string.folder_empty_title else R.string.setup_title), 30f, Ui.TEXT).apply {
            includeFontPadding = true
            gravity = Gravity.CENTER
            setPadding(0, dp(20f), 0, dp(8f))
        }
        setup.addView(head)
        val msg = Ui.text(
            this,
            if (chosen) getString(R.string.folder_empty, PackStore.folderName(this)) else getString(R.string.setup_hint),
            15f,
            Ui.MUTED
        ).apply {
            gravity = Gravity.CENTER
            setLineSpacing(0f, 1.15f)
            setPadding(0, 0, 0, dp(24f))
        }
        setup.addView(msg)
        val wrong = ArrayList(PackStore.get(this).problems)
        if (PackStore.error.isNotEmpty()) wrong.add(0, getString(R.string.folder_error, PackStore.error))
        if (wrong.isNotEmpty()) {
            val err = Ui.text(this, TextUtils.join("\n", wrong.subList(0, min(5, wrong.size))), 13f, Ui.WARN).apply {
                gravity = Gravity.CENTER
                setPadding(0, 0, 0, dp(16f))
            }
            setup.addView(err)
        }
        val pick = Ui.button(this, getString(R.string.choose_folder), !chosen).apply {
            setOnClickListener { pickFolder() }
        }
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT)
        if (chosen) {
            val again = Ui.button(this, getString(R.string.menu_reload), true).apply {
                setOnClickListener { reload() }
            }
            setup.addView(again, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            lp.topMargin = dp(12f)
        }
        setup.addView(pick, lp)
        return ScrollView(this).apply {
            isFillViewport = true
            addView(setup)
        }
    }

    // ------------------------------------------------------------------------------------------ lifecycle
    private fun handleVoice(inIntent: Intent?) {
        if (inIntent == null || "android.media.action.MEDIA_PLAY_FROM_SEARCH" != inIntent.action) return
        inIntent.action = Intent.ACTION_MAIN
        if (stations.isEmpty()) return
        val q = inIntent.getStringExtra(SearchManager.QUERY) ?: ""
        startForegroundService(
            Intent(this, RadioService::class.java)
                .setAction(RadioService.ACTION_PLAY)
                .putExtra(RadioService.EXTRA_QUERY, q)
        )
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (ACTION_SHOW_ALARMS == intent.action) {
            playerOpen = false
            tab = TAB_ALARMS
            buildScreen()
        }
        handleVoice(intent)
    }

    override fun onStart() {
        super.onStart()
        bound = bindService(Intent(this, RadioService::class.java), conn, Context.BIND_AUTO_CREATE)
        PackStore.addListener(this)
        Installer.attach(this)
        Updates.onStart(this)
        val now = PackStore.get(this)
        if (stations !== now.stations || podcasts !== now.podcasts || scores !== now.scores) buildScreen()
        else alarms?.refresh()
        if (justCreated) justCreated = false else PackStore.refresh(this, null)
        ticks = 0
        handler.post(refresh)
        handleVoice(intent)
        if (AlarmService.running != null) startActivity(Intent(this, AlarmActivity::class.java))
    }

    override fun onStop() {
        handler.removeCallbacks(refresh)
        PackStore.removeListener(this)
        Installer.detach(this)
        if (bound) {
            try {
                unbindService(conn)
            } catch (_: IllegalArgumentException) {
            }
            bound = false
        }
        service = null
        super.onStop()
    }

    // ------------------------------------------------------------------------------------------ commands
    private fun playEpisode(podcast: String, episode: Int) {
        android.util.Log.d("AWCRadio", "MainActivity.playEpisode($podcast, $episode) bound=$bound service=${service != null}")
        startForegroundService(
            Intent(this, RadioService::class.java)
                .setAction(RadioService.ACTION_EPISODE)
                .putExtra(RadioService.EXTRA_STATION, podcast)
                .putExtra(RadioService.EXTRA_EPISODE, episode)
        )
    }

    private fun jump(seconds: Int) {
        if (service?.isPodcast() != true) return
        startService(
            Intent(this, RadioService::class.java)
                .setAction(RadioService.ACTION_JUMP)
                .putExtra(RadioService.EXTRA_SECONDS, seconds)
        )
    }

    private fun play(index: Int) {
        if (index !in stations.indices) return
        android.util.Log.d("AWCRadio", "MainActivity.play($index: ${stations[index].name}) bound=$bound service=${service != null}")
        startForegroundService(
            Intent(this, RadioService::class.java)
                .setAction(RadioService.ACTION_PLAY)
                .putExtra(RadioService.EXTRA_STATION, stations[index].name)
        )
    }

    private fun command(action: String) {
        if (service == null || service!!.state == RadioService.STOPPED) return
        startService(Intent(this, RadioService::class.java).setAction(action))
    }

    private fun toggle() {
        when {
            service != null && service!!.state != RadioService.STOPPED -> command(RadioService.ACTION_TOGGLE)
            tab == TAB_SCORE || tab == TAB_MUSIC -> return
            tab == TAB_PODCASTS -> resumable()?.let { p -> playEpisode(p.name, max(0, Heard(this).resumeAt(p))) }
            stations.isNotEmpty() -> play(max(0, lastIndex()))
        }
    }

    private fun skip(delta: Int) {
        if (service != null && service!!.state != RadioService.STOPPED) {
            command(if (delta < 0) RadioService.ACTION_PREV else RadioService.ACTION_NEXT)
        } else if (stations.isNotEmpty()) {
            val n = stations.size
            play(((max(0, lastIndex()) + delta) % n + n) % n)
        }
    }

    private fun lastIndex(): Int =
        Catalog.indexOf(stations, getSharedPreferences(RadioService.PREFS, MODE_PRIVATE).getString(RadioService.PREF_LAST, "") ?: "")

    private fun shownStation(): Library.Station? {
        if (stations.isEmpty()) return null
        var i = if (service != null && service!!.state != RadioService.STOPPED) Catalog.indexOf(stations, service!!.stationName) else -1
        if (i < 0) i = max(0, lastIndex())
        return stations[i]
    }

    private fun setSleep(minutes: Int) {
        if (service == null || service!!.state == RadioService.STOPPED) {
            Toast.makeText(this, R.string.sleep_needs_play, Toast.LENGTH_SHORT).show()
            return
        }
        startService(
            Intent(this, RadioService::class.java)
                .setAction(RadioService.ACTION_SLEEP)
                .putExtra(RadioService.EXTRA_MINUTES, minutes)
        )
        Toast.makeText(
            this,
            if (minutes > 0) getString(R.string.sleep_set, minutes) else getString(R.string.sleep_cleared),
            Toast.LENGTH_SHORT
        ).show()
    }

    private fun showContent() {
        val st = shownStation()
        if (st != null && st.hasMore()) Content.sheet(this, st)
    }

    // ------------------------------------------------------------------------------------------ menu and dialogs
    private fun showMenu() {
        val m = ArrayList<Ui.Choice>()
        if (tab == TAB_RADIO && stations.isNotEmpty()) {
            var avail = 0
            for (st in stations) avail = avail or st.available()
            if (avail != 0) {
                m.add(
                    Ui.Choice(getString(R.string.content_title), null, false, Content.detail(this, avail)) {
                        Content.sheet(this, avail)
                    }
                )
            }
        }
        m.add(Ui.Choice(getString(R.string.menu_sleep), null, false) { showSleepSheet() })
        m.add(Ui.Choice(getString(R.string.settings), null, false) { startActivity(Intent(this, SettingsActivity::class.java)) })
        Ui.sheet(this, getString(R.string.app_name), m)
    }

    private fun showSleepSheet() {
        val off = service == null || service!!.sleepAt <= System.currentTimeMillis()
        val out = SLEEP_MINUTES.map { min ->
            Ui.Choice(
                if (min == 0) getString(R.string.sleep_off) else getString(R.string.sleep_minutes, min),
                null,
                min == 0 && off
            ) { setSleep(min) }
        }
        Ui.sheet(this, getString(R.string.sleep_title), out)
    }

    private fun pickFolder() {
        try {
            pickFolderLauncher.launch(SettingsActivity.folderPicker())
        } catch (e: RuntimeException) {
            AppLog.e("folder picker", e)
            Toast.makeText(this, getString(R.string.folder_error, e.message), Toast.LENGTH_LONG).show()
        }
    }

    private fun reload() {
        PackStore.refresh(this) {
            val c = PackStore.get(this)
            Toast.makeText(this, getString(R.string.reloaded, c.stations.size, c.podcasts.size, c.problems.size), Toast.LENGTH_SHORT).show()
        }
    }

    // ------------------------------------------------------------------------------------------ refresh
    private fun update() {
        ticks++
        if (ticks % 20 == 0) alarms?.tick()
        alarmChip?.let { chip ->
            if (ticks == 1 || ticks % 20 == 0) {
                val at = Alarms.nextAt(this)
                chip.visibility = if (at == 0L) View.GONE else View.VISIBLE
                if (at != 0L) alarmHint?.let { set(it, getString(R.string.alarm_chip, Ui.until(this, at, System.currentTimeMillis()))) }
            }
        }
        podcastList?.update(service)
        scoreList?.update(service)
        musicList?.update(service)
        if (!anyPack()) return

        val s = service
        val state = s?.state ?: RadioService.STOPPED
        val active = s != null && state != RadioService.STOPPED
        val playing = active && state == RadioService.PLAYING
        val on = demandOn()
        val demand = on != null
        val pod = demand && on.score == null && !on.music
        val cur = if (active && !demand) Catalog.indexOf(stations, s.stationName) else -1
        val area = podcastArea()
        val st = when {
            demand -> on
            area -> resumable()
            scoreArea() || musicArea() -> null
            else -> shownStation()
        }
        val look = if (demand) on.coverOf(s!!.episodeIndex()) else st

        mini?.let { bar ->
            bar.visibility = if (st == null) View.GONE else View.VISIBLE
            miniNext.visibility = if (area) View.GONE else View.VISIBLE
            if (st != null && look != null) {
                if (look !== miniShown) {
                    miniShown = look
                    miniLogo.setImageBitmap(Logos.get(look, 128))
                    val bg = Ui.rounded(this, Logos.color(look).tint, 20f)
                    bar.background = Ui.ripple(bg, Ui.rounded(this, Color.WHITE, 20f))
                }
                val name = Ui.nameOf(this, st)
                val mixTotal = if (active) s.mixTotal() else 0
                val mixing = mixTotal > 0
                miniSpinner?.visibility = if (mixing) View.VISIBLE else View.GONE
                miniSpinnerBg.visibility = if (mixing) View.VISIBLE else View.GONE
                set(miniTitle, if (!active) name else if (s.title.isEmpty()) getString(R.string.loading) else s.title)
                if (area && heardCache == null) heardCache = Heard(this)
                val go = if (area) heardCache!!.resumeAt(st) else -1
                set(
                    miniSub,
                    when {
                        mixing && s != null -> getString(R.string.mixing_stems, s.mixDone(), mixTotal)
                        area -> if (go < 0) getString(R.string.podcast_all_heard) else getString(R.string.podcast_continue, go + 1)
                        !active -> getString(R.string.tap_play)
                        s.artist.isEmpty() -> name
                        else -> "$name • ${s.artist}"
                    }
                )
                if (miniPlaying == null || miniPlaying != playing) {
                    miniPlaying = playing
                    miniToggle.setImageResource(if (playing) R.drawable.ic_pause else R.drawable.ic_play)
                }
                miniToggle.contentDescription = getString(
                    if (playing) R.string.act_pause else if (pod || area) R.string.act_resume else R.string.act_play
                )
                val len = when {
                    demand && s != null -> s.duration()
                    active && s.itemStart > 0 -> max(1.0, s.itemEnd - s.itemStart)
                    else -> 0.0
                }
                val at = when {
                    demand && s != null -> s.position()
                    len > 0 && s != null -> max(0.0, System.currentTimeMillis() / 1000.0 - s.itemStart)
                    else -> 0.0
                }
                miniBar.progress = if (len > 0) min(1000.0, 1000.0 * at / len).toInt() else 0
                miniBar.visibility = if (active) View.VISIBLE else View.INVISIBLE
                if (pod != miniPodcast) {
                    miniPodcast = pod
                    miniNext.setImageResource(if (pod) R.drawable.ic_forward else R.drawable.ic_next)
                    miniNext.contentDescription = getString(if (pod) R.string.act_forward else R.string.act_next)
                }
            }
        }

        if (playerOpen) switchPlayer()
        if (playerOpen && overlay === episodePlayer && demand && st != null && s != null) {
            episodePlayer?.show(st, s)
        } else if (playerOpen && overlay === player) {
            player?.show(shownStation(), s)
        }
        adapter?.let { ad ->
            ad.setCurrent(cur, playing)
            ad.refreshLive()
            val gv = grid
            if (gv != null && cur >= 0 && cur != scrolledTo) {
                if (cur < gv.firstVisiblePosition || cur > gv.lastVisiblePosition) gv.smoothScrollToPosition(cur)
                scrolledTo = cur
            }
        }
    }

    // ------------------------------------------------------------------------------------------ station tiles
    private inner class StationAdapter(private val listMode: Boolean) : BaseAdapter() {
        private var current = -1
        private var playing = false
        private var eq: Ui.EqView? = null
        private var lastLiveMs = 0L
        private var lastContent = -1
        private var lastFade = -1.0
        private val liveNow = Array(stations.size) { "" }
        private val liveNext = Array(stations.size) { "" }

        init {
            if (listMode) refreshLive(force = true)
        }

        fun setCurrent(c: Int, isPlaying: Boolean) {
            if (c != current) {
                current = c
                playing = isPlaying
                notifyDataSetChanged()
            } else if (isPlaying != playing) {
                playing = isPlaying
                eq?.setDancing(isPlaying)
            }
        }

        fun refreshLive(force: Boolean = false) {
            if (!listMode || stations.isEmpty()) return
            val nowMs = System.currentTimeMillis()
            val content = RadioService.content(this@MainActivity)
            val fade = RadioService.crossfade(this@MainActivity)
            val prefsChanged = content != lastContent || fade != lastFade
            if (!force && !prefsChanged && nowMs - lastLiveMs < 2000L) return
            lastLiveMs = nowMs
            lastContent = content
            lastFade = fade
            val now = nowMs / 1000.0
            var changed = false
            for (i in stations.indices) {
                val st = stations[i]
                val items = st.programme(content, fade).itemsFrom(now, 3)
                val cur = items.firstOrNull { now < it.end } ?: items.firstOrNull()
                val nx = if (cur != null) items.firstOrNull { it.start > cur.start + 1e-6 } else null
                val nowStr = formatCurrent(cur, now)
                val nextStr = formatNext(nx)
                if (nowStr != liveNow[i] || nextStr != liveNext[i]) {
                    liveNow[i] = nowStr
                    liveNext[i] = nextStr
                    changed = true
                }
            }
            if (changed && !force) notifyDataSetChanged()
        }

        private fun formatCurrent(it: Schedule.Item?, now: Double): String {
            if (it == null) return ""
            var title = RadioService.itemTitle(this@MainActivity, it)
            var artist = RadioService.itemArtist(this@MainActivity, it)
            if (it.kind == Schedule.SONG && it.track.partStart != null) {
                val k = it.track.partAt(now - it.start)
                if (k >= 0 && it.track.partTitle != null && it.track.partTitle[k].isNotEmpty()) {
                    title = it.track.partTitle[k]
                    artist = it.track.partArtist?.getOrNull(k) ?: artist
                }
            }
            return when {
                title.isEmpty() -> artist
                artist.isEmpty() -> title
                else -> "$title – $artist"
            }
        }

        private fun formatNext(nx: Schedule.Item?): String {
            if (nx == null) return ""
            val summary = when {
                nx.ad -> nx.track.title.ifEmpty { getString(R.string.advert) }
                nx.kind != Schedule.SONG -> RadioService.itemTitle(this@MainActivity, nx)
                nx.track.artist.isEmpty() -> nx.track.title
                else -> "${nx.track.title} – ${nx.track.artist}"
            }
            return if (summary.isEmpty()) "" else getString(R.string.up_next, summary)
        }

        override fun getCount(): Int = stations.size
        override fun getItem(i: Int): Any = stations[i]
        override fun getItemId(i: Int): Long = i.toLong()

        override fun getView(i: Int, convert: View?, parent: ViewGroup): View {
            val st = stations[i]
            val on = i == current
            if (listMode) return buildListRow(i, st, on)
            return buildGridTile(st, on)
        }

        private fun buildListRow(i: Int, st: Library.Station, on: Boolean): View {
            val accent = Logos.color(st).light
            val bg = Ui.rounded(this@MainActivity, if (on) Ui.RAISED else Ui.SURFACE, 16f).apply {
                if (on) setStroke(dp(2f), accent)
            }
            val row = LinearLayout(this@MainActivity).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(dp(10f), dp(10f), dp(14f), dp(10f))
                contentDescription = st.name
                background = Ui.ripple(bg, Ui.rounded(this@MainActivity, Color.WHITE, 16f))
                layoutParams = AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            }
            val logoSize = dp(64f)
            val box = FrameLayout(this@MainActivity)
            box.addView(
                Ui.logo(this@MainActivity, Logos.get(st, 192), 12f),
                FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
            )
            if (on) {
                val badge = FrameLayout(this@MainActivity).apply {
                    background = Ui.rounded(this@MainActivity, 0xE615122A.toInt(), 8f)
                    setPadding(dp(5f), dp(4f), dp(5f), dp(4f))
                }
                val eqView = Ui.EqView(this@MainActivity, accent).apply { setDancing(playing) }
                eq = eqView
                badge.addView(eqView, FrameLayout.LayoutParams(dp(12f), dp(10f)))
                val lp = FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
                    gravity = Gravity.BOTTOM or Gravity.END
                    setMargins(0, 0, dp(4f), dp(4f))
                }
                box.addView(badge, lp)
            }
            row.addView(box, LinearLayout.LayoutParams(logoSize, logoSize))

            val col = LinearLayout(this@MainActivity).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(dp(12f), 0, 0, 0)
            }
            col.addView(Ui.oneLine(Ui.strong(this@MainActivity, st.name, 15f, if (on) accent else Ui.TEXT)))
            val nowText = liveNow[i]
            if (nowText.isNotEmpty()) {
                col.addView(
                    Ui.oneLine(Ui.text(this@MainActivity, nowText, 13f, if (on) Color.WHITE else Ui.TEXT)).apply {
                        setPadding(0, dp(2f), 0, 0)
                    }
                )
            }
            val nextText = liveNext[i]
            if (nextText.isNotEmpty()) {
                col.addView(
                    Ui.oneLine(Ui.text(this@MainActivity, nextText, 12f, Ui.MUTED)).apply {
                        setPadding(0, dp(2f), 0, 0)
                    }
                )
            }
            row.addView(col, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            return row
        }

        private fun buildGridTile(st: Library.Station, on: Boolean): View {
            val tile = LinearLayout(this@MainActivity).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(0, 0, 0, dp(2f))
                contentDescription = st.name
                background = Ui.ripple(null, Ui.rounded(this@MainActivity, Color.WHITE, 20f))
                layoutParams = AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            }
            val box = FrameLayout(this@MainActivity).apply { setPadding(dp(4f), dp(4f), dp(4f), dp(4f)) }
            if (on) {
                val ring = Ui.rounded(this@MainActivity, Color.TRANSPARENT, 20f).apply {
                    setStroke(dp(3f), Logos.color(st).light)
                }
                box.background = ring
            }
            box.addView(
                Ui.logo(this@MainActivity, Logos.get(st, 256), 16f),
                FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            )
            if (on) {
                val badge = FrameLayout(this@MainActivity).apply {
                    background = Ui.rounded(this@MainActivity, 0xE615122A.toInt(), 9f)
                    setPadding(dp(7f), dp(6f), dp(7f), dp(6f))
                }
                val eqView = Ui.EqView(this@MainActivity, Logos.color(st).light).apply { setDancing(playing) }
                eq = eqView
                badge.addView(eqView, FrameLayout.LayoutParams(dp(14f), dp(12f)))
                val lp = FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
                    gravity = Gravity.BOTTOM or Gravity.END
                    setMargins(0, 0, dp(6f), dp(6f))
                }
                box.addView(badge, lp)
            }
            tile.addView(box)

            val name = Ui.strong(this@MainActivity, st.name, 12f, if (on) Logos.color(st).light else Ui.TEXT).apply {
                gravity = Gravity.CENTER_HORIZONTAL
                setLines(2)
                ellipsize = TextUtils.TruncateAt.END
                setPadding(dp(4f), dp(3f), dp(4f), 0)
            }
            tile.addView(name)
            return tile
        }
    }
}
