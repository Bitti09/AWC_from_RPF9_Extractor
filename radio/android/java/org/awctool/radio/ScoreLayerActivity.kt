package org.awctool.radio

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.displayCutoutPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.rememberSliderState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableDoubleStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlin.math.max
import kotlin.math.roundToLong

/**
 * Interactive score layer explorer and mixer:
 * - Lists every stem layer in the currently playing ScoreMix with a live timeline strip
 * - Single-layer Play / Solo button (automatically jumps to the layer's entry if currently silent)
 * - Per-layer Mute toggle and one-tap Full Mix reset
 * - Scrubbable seekbar, jump controls (-15s / +30s), and play/pause
 */
class ScoreLayerActivity : ComponentActivity() {

    companion object {
        @JvmStatic
        fun open(context: Context) {
            context.startActivity(Intent(context, ScoreLayerActivity::class.java))
        }
    }

    private val handler = Handler(Looper.getMainLooper())
    private var service: RadioService? = null
    private var bound = false

    private var trackTitle by mutableStateOf("")
    private var trackArtist by mutableStateOf("")
    private var coverTint by mutableIntStateOf(StationColor.plain().tint)
    private var currentMix by mutableStateOf<ScoreMix?>(null)
    private var layers by mutableStateOf<List<ScoreMix.LayerInfo>>(emptyList())
    private var positionSec by mutableDoubleStateOf(0.0)
    private var durationSec by mutableDoubleStateOf(0.0)
    private var isPlaying by mutableStateOf(false)
    private var soloStems by mutableStateOf<Set<String>>(emptySet())
    private var mutedStems by mutableStateOf<Set<String>>(emptySet())
    private var mixDone by mutableIntStateOf(0)
    private var mixTotal by mutableIntStateOf(0)

    private val conn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            service = (binder as RadioService.LocalBinder).get()
            poll()
        }

        override fun onServiceDisconnected(name: ComponentName) {
            service = null
        }
    }

    private val ticker = object : Runnable {
        override fun run() {
            poll()
            handler.postDelayed(this, 150)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()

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
                LayerScreen()
            }
        }
    }

    override fun onStart() {
        super.onStart()
        bound = bindService(Intent(this, RadioService::class.java), conn, Context.BIND_AUTO_CREATE)
        handler.post(ticker)
    }

    override fun onStop() {
        handler.removeCallbacks(ticker)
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

    private fun poll() {
        val s = service ?: return
        val mix = s.currentScoreMix()
        if (mix !== currentMix) {
            currentMix = mix
            layers = mix?.layers().orEmpty()
        }
        trackTitle = s.title
        trackArtist = s.artist
        coverTint = s.currentScoreCoverColor()
        positionSec = s.position()
        durationSec = s.duration()
        isPlaying = s.state == RadioService.PLAYING
        soloStems = s.soloStems()
        mutedStems = s.mutedStems()
        mixDone = s.mixDone()
        mixTotal = s.mixTotal()
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable
    private fun LayerScreen() {
        val night = Color(Ui.NIGHT)
        val surface = Color(Ui.SURFACE)
        val raised = Color(Ui.RAISED)
        val sun = Color(Ui.SUN)
        val text = Color(Ui.TEXT)
        val muted = Color(Ui.MUTED)
        val tint = Color(coverTint)

        val curFrame = (positionSec * ScoreMix.RATE).roundToLong()
        val totalFrames = currentMix?.totalFrames ?: max(1L, (durationSec * ScoreMix.RATE).roundToLong())
        val hasFilter = soloStems.isNotEmpty() || mutedStems.isNotEmpty()
        val mixing = mixTotal > 0

        var dragging by remember { mutableStateOf(false) }
        var dragPos by remember { mutableDoubleStateOf(0.0) }
        val shownPos = if (dragging) dragPos else positionSec

        Scaffold(
            containerColor = night,
            topBar = {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .background(
                            Brush.verticalGradient(
                                colors = listOf(tint.copy(alpha = 0.55f), night)
                            )
                        )
                        .statusBarsPadding()
                        .displayCutoutPadding()
                        .padding(horizontal = 8.dp, vertical = 8.dp)
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        IconButton(onClick = { finish() }) {
                            Icon(
                                painter = painterResource(R.drawable.ic_back),
                                contentDescription = getString(R.string.act_back),
                                tint = Color.White
                            )
                        }
                        Column(
                            modifier = Modifier
                                .weight(1f)
                                .padding(horizontal = 4.dp)
                        ) {
                            Text(
                                text = trackTitle.ifEmpty { getString(R.string.layers_title) },
                                color = Color.White,
                                fontSize = 18.sp,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = if (trackArtist.isNotEmpty()) {
                                    "$trackArtist • ${getString(R.string.layers_count, layers.size)}"
                                } else {
                                    getString(R.string.layers_count, layers.size)
                                },
                                color = Color.White.copy(alpha = 0.78f),
                                fontSize = 12.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        Surface(
                            color = if (hasFilter) sun else Color.White.copy(alpha = 0.14f),
                            shape = RoundedCornerShape(16.dp),
                            modifier = Modifier
                                .padding(end = 6.dp)
                                .clip(RoundedCornerShape(16.dp))
                                .clickable {
                                    service?.clearStemFilters()
                                    poll()
                                }
                        ) {
                            Text(
                                text = getString(R.string.layers_full_mix),
                                color = if (hasFilter) night else Color.White,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp)
                            )
                        }
                    }

                    if (mixing) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 6.dp)
                        ) {
                            Text(
                                text = getString(R.string.mixing_stems, mixDone, mixTotal),
                                color = sun,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.Medium
                            )
                            Spacer(modifier = Modifier.height(4.dp))
                            LinearProgressIndicator(
                                progress = { (mixDone.toFloat() / max(1, mixTotal).toFloat()).coerceIn(0f, 1f) },
                                color = sun,
                                trackColor = Color.White.copy(alpha = 0.18f),
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(4.dp)
                                    .clip(RoundedCornerShape(2.dp))
                            )
                        }
                    }
                }
            },
            bottomBar = {
                Surface(
                    color = surface,
                    tonalElevation = 6.dp,
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .navigationBarsPadding()
                            .padding(horizontal = 16.dp, vertical = 10.dp)
                    ) {
                        val sliderState = rememberSliderState(0f, 0, 0f..1f)
                        if (!dragging) {
                            sliderState.value = if (durationSec > 0) {
                                (positionSec / durationSec).toFloat().coerceIn(0f, 1f)
                            } else 0f
                        }

                        Slider(
                            state = sliderState,
                            onValueChange = { frac ->
                                dragging = true
                                sliderState.value = frac
                                dragPos = durationSec * frac
                            },
                            onValueChangeFinished = {
                                dragging = false
                                service?.seek(dragPos)
                                poll()
                            },
                            colors = SliderDefaults.colors(
                                thumbColor = sun,
                                activeTrackColor = sun,
                                inactiveTrackColor = muted.copy(alpha = 0.35f)
                            ),
                            modifier = Modifier.fillMaxWidth()
                        )

                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 4.dp),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = Ui.fmt(shownPos),
                                color = muted,
                                fontSize = 12.sp
                            )
                            val soloLabel = if (soloStems.size == 1) {
                                val key = soloStems.first()
                                layers.firstOrNull { it.key == key }?.label ?: key
                            } else null
                            Text(
                                text = when {
                                    soloLabel != null -> getString(R.string.layers_solo_badge, soloLabel)
                                    soloStems.size > 1 -> getString(R.string.layers_selected_count, soloStems.size)
                                    mutedStems.isNotEmpty() -> getString(R.string.layers_muted_count, mutedStems.size)
                                    else -> getString(R.string.layers_full_mix)
                                },
                                color = if (hasFilter) sun else muted,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.padding(horizontal = 8.dp)
                            )
                            Text(
                                text = "-${Ui.fmt(max(0.0, durationSec - shownPos))}",
                                color = muted,
                                fontSize = 12.sp
                            )
                        }

                        Spacer(modifier = Modifier.height(6.dp))

                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceEvenly,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            IconButton(
                                onClick = {
                                    service?.jump(-RadioService.BACK_SECONDS)
                                    poll()
                                },
                                modifier = Modifier.size(48.dp)
                            ) {
                                Icon(
                                    painter = painterResource(R.drawable.ic_rewind),
                                    contentDescription = getString(R.string.act_rewind),
                                    tint = text,
                                    modifier = Modifier.size(28.dp)
                                )
                            }

                            Surface(
                                color = Color.White,
                                shape = CircleShape,
                                modifier = Modifier
                                    .size(56.dp)
                                    .clip(CircleShape)
                                    .clickable {
                                        val selected = if (soloStems.isNotEmpty()) {
                                            layers.filter { it.key in soloStems }
                                        } else emptyList()
                                        service?.playSelectedLayers(selected, curFrame)
                                        poll()
                                    }
                            ) {
                                Box(contentAlignment = Alignment.Center) {
                                    Icon(
                                        painter = painterResource(if (isPlaying) R.drawable.ic_pause else R.drawable.ic_play),
                                        contentDescription = getString(if (isPlaying) R.string.act_pause else R.string.act_play),
                                        tint = night,
                                        modifier = Modifier.size(28.dp)
                                    )
                                }
                            }

                            IconButton(
                                onClick = {
                                    service?.jump(RadioService.FORWARD_SECONDS)
                                    poll()
                                },
                                modifier = Modifier.size(48.dp)
                            ) {
                                Icon(
                                    painter = painterResource(R.drawable.ic_forward),
                                    contentDescription = getString(R.string.act_forward),
                                    tint = text,
                                    modifier = Modifier.size(28.dp)
                                )
                            }
                        }
                    }
                }
            }
        ) { innerPadding ->
            if (layers.isEmpty()) {
                Box(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(innerPadding)
                        .padding(24.dp),
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = getString(R.string.layers_empty),
                        color = muted,
                        fontSize = 15.sp
                    )
                }
            } else {
                LazyColumn(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(innerPadding),
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 10.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    items(layers, key = { it.key }) { layer ->
                        val isSelected = layer.key in soloStems
                        val isOnlySolo = isSelected && soloStems.size == 1
                        val isMuted = layer.key in mutedStems
                        val audible = if (soloStems.isNotEmpty()) isSelected else !isMuted
                        val activeNow = layer.isActiveAt(curFrame)

                        LayerCard(
                            layer = layer,
                            totalFrames = totalFrames,
                            curFrame = curFrame,
                            isSelected = isSelected,
                            isOnlySolo = isOnlySolo,
                            isMuted = isMuted,
                            audible = audible,
                            activeNow = activeNow,
                            isPlaying = isPlaying,
                            surface = surface,
                            raised = raised,
                            sun = sun,
                            text = text,
                            muted = muted,
                            night = night,
                            onToggleSelect = {
                                service?.toggleSelectLayer(layer.key)
                                poll()
                            },
                            onPlaySingle = {
                                if (isOnlySolo) {
                                    service?.toggle()
                                } else {
                                    service?.playSingleLayer(
                                        layer.key,
                                        layer.firstFrame / ScoreMix.RATE.toDouble(),
                                        activeNow
                                    )
                                }
                                poll()
                            },
                            onToggleMute = {
                                service?.toggleMuteStem(layer.key)
                                poll()
                            },
                            onSeekTo = { sec ->
                                service?.seek(sec)
                                poll()
                            }
                        )
                    }
                }
            }
        }
    }

    @Composable
    private fun LayerCard(
        layer: ScoreMix.LayerInfo,
        totalFrames: Long,
        curFrame: Long,
        isSelected: Boolean,
        isOnlySolo: Boolean,
        isMuted: Boolean,
        audible: Boolean,
        activeNow: Boolean,
        isPlaying: Boolean,
        surface: Color,
        raised: Color,
        sun: Color,
        text: Color,
        muted: Color,
        night: Color,
        onToggleSelect: () -> Unit,
        onPlaySingle: () -> Unit,
        onToggleMute: () -> Unit,
        onSeekTo: (Double) -> Unit
    ) {
        val cardColor = if (isSelected) raised else surface
        val border = if (isSelected) BorderStroke(1.5.dp, sun) else null

        Surface(
            color = cardColor,
            shape = RoundedCornerShape(18.dp),
            border = border,
            modifier = Modifier
                .fillMaxWidth()
                .clip(RoundedCornerShape(18.dp))
                .clickable(onClick = onToggleSelect)
                .alpha(if (audible) 1f else 0.55f)
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 12.dp, vertical = 10.dp)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    // Single-layer Play / Pause button
                    Surface(
                        color = if (isOnlySolo) sun else Color.White.copy(alpha = 0.14f),
                        shape = CircleShape,
                        modifier = Modifier
                            .size(40.dp)
                            .clip(CircleShape)
                            .clickable(onClick = onPlaySingle)
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            val showPause = isOnlySolo && isPlaying
                            Icon(
                                painter = painterResource(if (showPause) R.drawable.ic_pause else R.drawable.ic_play),
                                contentDescription = getString(
                                    if (showPause) R.string.act_pause else R.string.layers_play_single
                                ),
                                tint = if (isOnlySolo) night else Color.White,
                                modifier = Modifier.size(20.dp)
                            )
                        }
                    }

                    Spacer(modifier = Modifier.width(12.dp))

                    Column(modifier = Modifier.weight(1f)) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            if (activeNow && audible) {
                                Box(
                                    modifier = Modifier
                                        .size(8.dp)
                                        .clip(CircleShape)
                                        .background(sun)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                            }
                            Text(
                                text = layer.label,
                                color = if (isSelected) sun else text,
                                fontSize = 15.sp,
                                fontWeight = FontWeight.SemiBold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        val startStr = Ui.fmt(layer.firstFrame / ScoreMix.RATE.toDouble())
                        val endStr = Ui.fmt(layer.lastFrame / ScoreMix.RATE.toDouble())
                        Text(
                            text = "$startStr – $endStr • ${layer.clips.size}x",
                            color = muted,
                            fontSize = 12.sp,
                            maxLines = 1
                        )
                    }

                    // Multi-select check toggle
                    Surface(
                        color = if (isSelected) sun else Color.White.copy(alpha = 0.10f),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier
                            .clip(RoundedCornerShape(10.dp))
                            .clickable(onClick = onToggleSelect)
                    ) {
                        Box(
                            contentAlignment = Alignment.Center,
                            modifier = Modifier.padding(horizontal = 8.dp, vertical = 6.dp)
                        ) {
                            Icon(
                                painter = painterResource(R.drawable.ic_check),
                                contentDescription = getString(R.string.layers_select),
                                tint = if (isSelected) night else muted,
                                modifier = Modifier.size(16.dp)
                            )
                        }
                    }

                    Spacer(modifier = Modifier.width(6.dp))

                    // Mute toggle chip
                    Surface(
                        color = if (isMuted) Color(Ui.WARN).copy(alpha = 0.25f) else Color.White.copy(alpha = 0.10f),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier
                            .clip(RoundedCornerShape(10.dp))
                            .clickable(onClick = onToggleMute)
                    ) {
                        Text(
                            text = getString(if (isMuted) R.string.layers_muted else R.string.layers_mute),
                            color = if (isMuted) Color(Ui.WARN) else muted,
                            fontSize = 12.sp,
                            fontWeight = FontWeight.Bold,
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                        )
                    }
                }

                Spacer(modifier = Modifier.height(10.dp))

                // Interactive clip timeline strip with live playhead
                val trackBg = Color.White.copy(alpha = 0.10f)
                val segColor = when {
                    isSelected -> sun
                    audible -> Color.White.copy(alpha = 0.65f)
                    else -> muted.copy(alpha = 0.35f)
                }
                val durTotal = totalFrames / ScoreMix.RATE.toDouble()
                Canvas(
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(14.dp)
                        .clip(RoundedCornerShape(7.dp))
                        .pointerInput(totalFrames, durTotal) {
                            detectTapGestures { offset ->
                                if (size.width > 0 && durTotal > 0.0) {
                                    val frac = (offset.x / size.width.toFloat()).coerceIn(0f, 1f)
                                    onSeekTo(durTotal * frac)
                                }
                            }
                        }
                ) {
                    val w = size.width
                    val h = size.height
                    val radius = CornerRadius(h / 2f, h / 2f)
                    drawRoundRect(color = trackBg, size = Size(w, h), cornerRadius = radius)

                    if (totalFrames > 0L) {
                        for (c in layer.clips) {
                            val x0 = (c.startFrame.toFloat() / totalFrames.toFloat()).coerceIn(0f, 1f) * w
                            val x1 = (c.endFrame().toFloat() / totalFrames.toFloat()).coerceIn(0f, 1f) * w
                            val segW = max(3f, x1 - x0)
                            drawRoundRect(
                                color = segColor,
                                topLeft = Offset(x0, 2f),
                                size = Size(segW, h - 4f),
                                cornerRadius = CornerRadius(4f, 4f)
                            )
                        }
                        val px = (curFrame.toFloat() / totalFrames.toFloat()).coerceIn(0f, 1f) * w
                        drawLine(
                            color = Color.White,
                            start = Offset(px, 0f),
                            end = Offset(px, h),
                            strokeWidth = 3f
                        )
                    }
                }
            }
        }
    }
}
