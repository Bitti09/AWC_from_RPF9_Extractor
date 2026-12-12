package org.awctool.radio

import android.app.AlertDialog
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.graphics.Typeface
import android.media.AudioAttributes
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.view.Gravity
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.displayCutoutPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.rememberSliderState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone
import kotlin.math.roundToInt

/**
 * Settings screen built with Jetpack Compose Material 3 (1.5.0) + Edge-to-Edge (API 37).
 * Covers playback, High-Fidelity Media3 audio options, between-the-songs toggles, packs & mix cache,
 * updates, and app info/logs.
 */
class SettingsActivity : ComponentActivity(), PackStore.Listener {

    companion object {
        @JvmStatic
        fun folderPicker(): Intent = Intent(Intent.ACTION_OPEN_DOCUMENT_TREE).apply {
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION)
        }

        @JvmStatic
        fun useFolder(c: Context, data: Intent?) {
            val uri = data?.data ?: return
            try {
                c.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            } catch (_: SecurityException) {
            }
            AppLog.d("folder chosen: $uri")
            PackStore.setFolder(c, uri)
        }
    }

    private lateinit var prefs: SharedPreferences

    private var fadeOn by mutableStateOf(true)
    private var fadeSec by mutableIntStateOf(5)
    private var floatDecode by mutableStateOf(false)
    private var liveMix by mutableStateOf(true)
    private var bitPerfectUsb by mutableStateOf(false)
    private var pureStereo by mutableStateOf(false)
    private var zeroReencodeCache by mutableStateOf(false)
    private var outputLabel by mutableStateOf("")
    private var contentMask by mutableIntStateOf(0)
    private var djOn by mutableStateOf(false)
    private var folderLabel by mutableStateOf("")
    private var cacheLabel by mutableStateOf("")
    private var autoUpdate by mutableStateOf(true)

    private val folderLauncher = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { res ->
        if (res.resultCode == RESULT_OK) {
            useFolder(this, res.data)
            refreshState()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        AppLog.init(this)
        prefs = getSharedPreferences(RadioService.PREFS, MODE_PRIVATE)
        refreshState()

        val colorScheme = darkColorScheme(
            primary = Color(Ui.SUN),
            background = Color(Ui.NIGHT),
            surface = Color(Ui.SURFACE),
            onBackground = Color(Ui.TEXT),
            onSurface = Color(Ui.TEXT),
            onSurfaceVariant = Color(Ui.MUTED)
        )

        setContent {
            MaterialTheme(colorScheme = colorScheme) {
                SettingsScreen()
            }
        }
    }

    override fun onStart() {
        super.onStart()
        PackStore.addListener(this)
        Installer.attach(this)
        refreshState()
    }

    override fun onStop() {
        PackStore.removeListener(this)
        Installer.detach(this)
        super.onStop()
    }

    override fun onStationsChanged() {
        runOnUiThread { refreshState() }
    }

    private fun refreshState() {
        fadeOn = prefs.getBoolean(RadioService.PREF_FADE_ON, true)
        fadeSec = RadioService.fadeSeconds(this)
        floatDecode = AudioConfig.floatDecode(this)
        liveMix = AudioConfig.liveMix(this)
        bitPerfectUsb = AudioConfig.bitPerfectUsb(this)
        pureStereo = AudioConfig.pureStereo(this)
        zeroReencodeCache = AudioConfig.zeroReencodeCache(this)
        outputLabel = AudioConfig.describeActiveOutput(this)
        contentMask = RadioService.content(this)
        djOn = RadioService.dj(this)
        folderLabel = if (PackStore.folder(this) == null) getString(R.string.settings_no_folder) else PackStore.folderName(this)
        val st = MixCache.stats(this)
        val active = MixCache.inFlightCount()
        var txt = getString(R.string.mix_cache_info, st[0], MixCache.formatBytes(st[1]))
        if (active > 0) txt += " ($active…)"
        cacheLabel = txt
        autoUpdate = Updates.automatic(this)
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable
    private fun SettingsScreen() {
        DisposableEffect(Unit) {
            val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager
            val cb = object : AudioDeviceCallback() {
                override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>?) {
                    outputLabel = AudioConfig.describeActiveOutput(this@SettingsActivity)
                    AudioConfig.syncBitPerfectUsb(this@SettingsActivity, AudioAttributes.USAGE_MEDIA)
                }

                override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>?) {
                    outputLabel = AudioConfig.describeActiveOutput(this@SettingsActivity)
                }
            }
            am?.registerAudioDeviceCallback(cb, Handler(Looper.getMainLooper()))
            onDispose {
                am?.unregisterAudioDeviceCallback(cb)
            }
        }
        val night = Color(Ui.NIGHT)
        val surface = Color(Ui.SURFACE)
        val sun = Color(Ui.SUN)
        val text = Color(Ui.TEXT)
        val muted = Color(Ui.MUTED)

        Scaffold(
            containerColor = night,
            topBar = {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .statusBarsPadding()
                        .displayCutoutPadding()
                        .padding(horizontal = 8.dp, vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    TextButton(onClick = { finish() }) {
                        Text("←", color = text, fontSize = 22.sp, fontWeight = FontWeight.Bold)
                    }
                    Text(
                        text = getString(R.string.settings),
                        color = text,
                        fontSize = 24.sp,
                        fontWeight = FontWeight.Bold,
                        modifier = Modifier.padding(start = 4.dp)
                    )
                }
            }
        ) { innerPadding ->
            Column(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(innerPadding)
                    .verticalScroll(rememberScrollState())
                    .padding(horizontal = 16.dp)
                    .navigationBarsPadding()
                    .padding(bottom = 24.dp)
            ) {
                // ---- High-Fidelity Audio (Media3)
                SectionCard(getString(R.string.settings_audio_hifi), surface, sun) {
                    ValueRow(
                        title = getString(R.string.audio_output),
                        value = outputLabel,
                        text = text,
                        accent = sun
                    ) { openBluetoothSettings() }
                    ToggleRow(
                        title = getString(R.string.float_decode),
                        subtitle = getString(R.string.float_decode_what),
                        checked = floatDecode,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        floatDecode = on
                        prefs.edit().putBoolean(AudioConfig.PREF_FLOAT_DECODE, on).apply()
                    }
                    ToggleRow(
                        title = getString(R.string.live_mix),
                        subtitle = getString(R.string.live_mix_what),
                        checked = liveMix,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        liveMix = on
                        prefs.edit().putBoolean(AudioConfig.PREF_LIVE_MIX, on).apply()
                    }
                    if (Build.VERSION.SDK_INT >= 34) {
                        ToggleRow(
                            title = getString(R.string.bit_perfect_usb),
                            subtitle = getString(R.string.bit_perfect_usb_what),
                            checked = bitPerfectUsb,
                            text = text,
                            muted = muted,
                            accent = sun
                        ) { on ->
                            bitPerfectUsb = on
                            prefs.edit().putBoolean(AudioConfig.PREF_BIT_PERFECT_USB, on).apply()
                            AudioConfig.syncBitPerfectUsb(this@SettingsActivity, AudioAttributes.USAGE_MEDIA)
                        }
                    }
                    if (Build.VERSION.SDK_INT >= 32) {
                        ToggleRow(
                            title = getString(R.string.pure_stereo),
                            subtitle = getString(R.string.pure_stereo_what),
                            checked = pureStereo,
                            text = text,
                            muted = muted,
                            accent = sun
                        ) { on ->
                            pureStereo = on
                            prefs.edit().putBoolean(AudioConfig.PREF_PURE_STEREO, on).apply()
                        }
                    }
                    ToggleRow(
                        title = getString(R.string.zero_reencode_cache),
                        subtitle = getString(R.string.zero_reencode_cache_what),
                        checked = zeroReencodeCache,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        zeroReencodeCache = on
                        prefs.edit().putBoolean(AudioConfig.PREF_ZERO_REENCODE_CACHE, on).apply()
                    }
                }

                // ---- Playback
                SectionCard(getString(R.string.settings_playback), surface, sun) {
                    ToggleRow(
                        title = getString(R.string.crossfade),
                        subtitle = getString(R.string.crossfade_what),
                        checked = fadeOn,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        fadeOn = on
                        prefs.edit().putBoolean(RadioService.PREF_FADE_ON, on).apply()
                    }
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .alpha(if (fadeOn) 1f else 0.45f)
                            .padding(horizontal = 18.dp, vertical = 6.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween
                        ) {
                            Text(getString(R.string.crossfade_length), color = text, fontSize = 15.sp)
                            Text(getString(R.string.seconds_short, fadeSec), color = sun, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
                        }
                        val sliderState = rememberSliderState(
                            fadeSec.toFloat(),
                            RadioService.FADE_MAX - 2,
                            1f..RadioService.FADE_MAX.toFloat()
                        )
                        Slider(
                            state = sliderState,
                            onValueChange = {
                                sliderState.value = it
                                fadeSec = it.roundToInt().coerceIn(1, RadioService.FADE_MAX)
                            },
                            onValueChangeFinished = {
                                prefs.edit().putInt(RadioService.PREF_FADE_SEC, fadeSec).apply()
                            },
                            enabled = fadeOn,
                            colors = SliderDefaults.colors(
                                thumbColor = sun,
                                activeTrackColor = sun,
                                inactiveTrackColor = muted.copy(alpha = 0.4f)
                            )
                        )
                        Text(
                            text = getString(R.string.crossfade_sync, Schedule.FADE.toInt()),
                            color = muted,
                            fontSize = 13.sp,
                            lineHeight = 17.sp,
                            modifier = Modifier.padding(bottom = 8.dp)
                        )
                    }
                }

                // ---- Between the songs
                SectionCard(getString(R.string.content_title), surface, sun) {
                    for (i in Content.KINDS.indices) {
                        val kind = Content.KINDS[i]
                        ToggleRow(
                            title = getString(Content.NAMES[i]),
                            subtitle = getString(Content.WHAT[i]),
                            checked = (contentMask and kind) != 0,
                            text = text,
                            muted = muted,
                            accent = sun
                        ) { on ->
                            RadioService.setContent(this@SettingsActivity, kind, on)
                            contentMask = RadioService.content(this@SettingsActivity)
                        }
                    }
                    ToggleRow(
                        title = getString(R.string.dj_switch),
                        subtitle = getString(R.string.dj_what),
                        checked = djOn,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        djOn = on
                        prefs.edit().putBoolean(RadioService.PREF_DJ, on).apply()
                    }
                }

                // ---- Packs & Cache
                SectionCard(getString(R.string.settings_packs), surface, sun) {
                    ValueRow(getString(R.string.settings_folder), folderLabel, text, sun) { pickFolder() }
                    ValueRow(getString(R.string.menu_reload), "", text, sun) { reload() }
                    ValueRow(getString(R.string.rescan_scores), "", text, sun) { rescanScores() }
                    ValueRow(getString(R.string.mix_cache_clear), cacheLabel, text, sun) { clearMixCache() }
                }

                // ---- Updates
                SectionCard(getString(R.string.settings_updates), surface, sun) {
                    ValueRow(getString(R.string.update_check), "", text, sun) { Updates.check(this@SettingsActivity) }
                    ToggleRow(
                        title = getString(R.string.update_auto),
                        subtitle = getString(R.string.update_auto_what),
                        checked = autoUpdate,
                        text = text,
                        muted = muted,
                        accent = sun
                    ) { on ->
                        autoUpdate = on
                        Updates.setAutomatic(this@SettingsActivity, on)
                    }
                }

                // ---- Phone and app
                SectionCard(getString(R.string.settings_more), surface, sun) {
                    ValueRow(getString(R.string.menu_battery), "", text, sun) { openBatterySettings() }
                    ValueRow(getString(R.string.menu_info), "", text, sun) { showInfo() }
                }

                Spacer(modifier = Modifier.height(18.dp))
                Text(
                    text = getString(R.string.settings_version, version()),
                    color = muted,
                    fontSize = 13.sp,
                    textAlign = TextAlign.Center,
                    modifier = Modifier.fillMaxWidth()
                )
            }
        }
    }

    @Composable
    private fun SectionCard(title: String, surface: Color, accent: Color, content: @Composable () -> Unit) {
        Text(
            text = title,
            color = accent,
            fontSize = 13.sp,
            fontWeight = FontWeight.SemiBold,
            modifier = Modifier.padding(start = 8.dp, top = 16.dp, bottom = 8.dp)
        )
        Surface(
            color = surface,
            shape = RoundedCornerShape(24.dp),
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(24.dp))
        ) {
            Column(modifier = Modifier.padding(vertical = 6.dp)) {
                content()
            }
        }
    }

    @Composable
    private fun ValueRow(title: String, value: String, text: Color, accent: Color, onClick: () -> Unit) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clickable(onClick = onClick)
                .padding(horizontal = 18.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(text = title, color = text, fontSize = 15.sp, modifier = Modifier.padding(end = 12.dp))
            if (value.isNotEmpty()) {
                Text(
                    text = value,
                    color = accent,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    textAlign = TextAlign.End,
                    modifier = Modifier.weight(1f)
                )
            }
        }
    }

    @Composable
    private fun ToggleRow(
        title: String,
        subtitle: String,
        checked: Boolean,
        text: Color,
        muted: Color,
        accent: Color,
        onCheckedChange: (Boolean) -> Unit
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clickable { onCheckedChange(!checked) }
                .padding(horizontal = 18.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(
                modifier = Modifier
                    .weight(1f)
                    .padding(end = 12.dp)
            ) {
                Text(text = title, color = text, fontSize = 15.sp)
                Text(text = subtitle, color = muted, fontSize = 13.sp, lineHeight = 17.sp)
            }
            Switch(
                checked = checked,
                onCheckedChange = onCheckedChange,
                colors = SwitchDefaults.colors(
                    checkedThumbColor = Color(Ui.NIGHT),
                    checkedTrackColor = accent
                )
            )
        }
    }

    private fun openBluetoothSettings() {
        try {
            startActivity(Intent(Settings.ACTION_BLUETOOTH_SETTINGS))
        } catch (_: RuntimeException) {
            try {
                startActivity(Intent(Settings.ACTION_SOUND_SETTINGS))
            } catch (_: RuntimeException) {
            }
        }
    }

    private fun pickFolder() {
        try {
            folderLauncher.launch(folderPicker())
        } catch (e: RuntimeException) {
            AppLog.e("folder picker", e)
            Toast.makeText(this, getString(R.string.folder_error, e.message), Toast.LENGTH_LONG).show()
        }
    }

    private fun reload() {
        PackStore.refresh(this) {
            val c = PackStore.get(this)
            Toast.makeText(this, getString(R.string.reloaded, c.stations.size, c.podcasts.size, c.problems.size), Toast.LENGTH_SHORT).show()
            refreshState()
        }
    }

    private fun rescanScores() {
        PackStore.refresh(this) {
            val c = PackStore.get(this)
            val pieces = c.scores.sumOf { it.songs.size }
            Toast.makeText(this, getString(R.string.scores_rescanned, c.scores.size, pieces), Toast.LENGTH_SHORT).show()
            refreshState()
        }
    }

    private fun clearMixCache() {
        val removed = MixCache.clear(this)
        Toast.makeText(this, getString(R.string.mix_cache_cleared, removed), Toast.LENGTH_SHORT).show()
        refreshState()
    }

    private fun openBatterySettings() {
        try {
            startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
        } catch (_: RuntimeException) {
            Toast.makeText(this, R.string.battery_failed, Toast.LENGTH_LONG).show()
        }
    }

    private fun version(): String = try {
        packageManager.getPackageInfo(packageName, 0).versionName ?: "?"
    } catch (_: Exception) {
        "?"
    }

    private fun showInfo() {
        val f = SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.US).apply {
            timeZone = TimeZone.getTimeZone("UTC")
        }
        val c = PackStore.get(this)
        val songs = c.stations.sumOf { it.songs.size }
        val info = StringBuilder(
            getString(
                R.string.info_body, version(), PackStore.folderName(this), c.packCount(),
                c.stations.size, songs, f.format(Date())
            )
        )
        if (c.podcasts.isNotEmpty()) info.append('\n').append(getString(R.string.info_podcasts, c.podcasts.size))
        val pieces = c.scores.sumOf { it.songs.size }
        if (pieces > 0) info.append('\n').append(getString(R.string.info_score, pieces))
        for (p in c.problems) info.append('\n').append(getString(R.string.info_skipped, p))
        val body = info.toString()
        val tv = Ui.text(this, "$body\n\n${AppLog.text()}", 11f, Ui.TEXT).apply {
            typeface = Typeface.MONOSPACE
            setTextIsSelectable(true)
            setPadding(Ui.dp(this@SettingsActivity, 16f), Ui.dp(this@SettingsActivity, 12f), Ui.dp(this@SettingsActivity, 16f), Ui.dp(this@SettingsActivity, 12f))
        }
        val sv = ScrollView(this).apply { addView(tv) }
        val titleRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(
                Ui.dp(this@SettingsActivity, 20f),
                Ui.dp(this@SettingsActivity, 16f),
                Ui.dp(this@SettingsActivity, 8f),
                Ui.dp(this@SettingsActivity, 4f)
            )
            val titleText = Ui.strong(this@SettingsActivity, getString(R.string.info_title), 19f, Ui.TEXT)
            addView(titleText, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            val clearBtn = Ui.icon(
                this@SettingsActivity,
                R.drawable.ic_delete,
                getString(R.string.log_clear),
                44,
                Ui.MUTED
            ).apply {
                setOnClickListener {
                    AppLog.clear()
                    tv.text = "$body\n\n"
                    Toast.makeText(this@SettingsActivity, R.string.log_cleared, Toast.LENGTH_SHORT).show()
                }
            }
            addView(clearBtn, LinearLayout.LayoutParams(Ui.dp(this@SettingsActivity, 44f), Ui.dp(this@SettingsActivity, 44f)))
        }
        AlertDialog.Builder(this, R.style.AppDialog)
            .setCustomTitle(titleRow)
            .setView(sv)
            .setPositiveButton(R.string.info_close, null)
            .setNeutralButton(R.string.info_copy) { _, _ ->
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                val current = "$body\n\n${AppLog.text()}"
                cm.setPrimaryClip(ClipData.newPlainText("AWC-Radio(next) log", current))
                Toast.makeText(this, R.string.info_copied, Toast.LENGTH_SHORT).show()
            }
            .show()
    }
}
