package org.awctool.radio

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.media.AudioAttributes
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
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
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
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
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlin.math.max

/**
 * Standalone raw stem browser & player for the currently active score piece.
 * Lists every unique raw audio stem inside the .scorepak used by the piece and plays
 * them individually with a seekbar, prev/next, and loop toggle.
 */
class ScoreStemsActivity : ComponentActivity() {

    companion object {
        @JvmStatic
        fun open(context: Context) {
            context.startActivity(Intent(context, ScoreStemsActivity::class.java))
        }
    }

    private val handler = Handler(Looper.getMainLooper())
    private var service: RadioService? = null
    private var bound = false
    private var pack: Pack? = null
    private var previewPlayer: Media3PackPlayer? = null
    private var previewStarted = false
    private var previewWanted = false

    private var trackTitle by mutableStateOf("")
    private var trackArtist by mutableStateOf("")
    private var coverTint by mutableIntStateOf(StationColor.plain().tint)
    private var stems by mutableStateOf<List<ScoreMix.StemInfo>>(emptyList())
    private var activeIdx by mutableIntStateOf(-1)
    private var isPlaying by mutableStateOf(false)
    private var loopOn by mutableStateOf(true)
    private var posSec by mutableDoubleStateOf(0.0)
    private var durSec by mutableDoubleStateOf(0.0)

    private val conn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            val s = (binder as RadioService.LocalBinder).get()
            service = s
            val mix = s.currentScoreMix()
            pack = s.currentScorePack()
            trackTitle = s.title
            trackArtist = s.artist
            coverTint = s.currentScoreCoverColor()
            stems = mix?.stemInfos().orEmpty()
        }

        override fun onServiceDisconnected(name: ComponentName) {
            service = null
        }
    }

    private val ticker = object : Runnable {
        override fun run() {
            tickPreview()
            handler.postDelayed(this, 100)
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
                StemsScreen()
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
        stopPreview()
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

    private fun stopPreview() {
        previewPlayer?.release()
        previewPlayer = null
        previewStarted = false
        previewWanted = false
        isPlaying = false
    }

    private fun playStem(index: Int) {
        val pk = pack ?: return
        if (index !in stems.indices) return
        val stem = stems[index]
        service?.pauseIfPlaying()
        stopPreview()
        activeIdx = index
        durSec = stem.durationSec
        posSec = 0.0
        previewWanted = true
        previewStarted = false
        isPlaying = true
        previewPlayer = Media3PackPlayer(this, pk, stem.stemPath, AudioAttributes.USAGE_MEDIA)
    }

    private fun togglePlayPause() {
        val p = previewPlayer
        if (p == null) {
            if (stems.isNotEmpty()) playStem(if (activeIdx in stems.indices) activeIdx else 0)
            return
        }
        if (previewWanted) {
            previewWanted = false
            isPlaying = false
            if (previewStarted) p.pause()
        } else {
            service?.pauseIfPlaying()
            if (p.isFinished()) {
                p.seekTo(0.0)
                posSec = 0.0
            }
            previewWanted = true
            isPlaying = true
            if (previewStarted) p.resume()
        }
    }

    private fun seekPreview(sec: Double) {
        val target = sec.coerceIn(0.0, max(0.0, durSec))
        posSec = target
        previewPlayer?.seekTo(target)
    }

    private fun skipStem(delta: Int) {
        if (stems.isEmpty()) return
        val cur = if (activeIdx in stems.indices) activeIdx else 0
        val next = ((cur + delta) % stems.size + stems.size) % stems.size
        playStem(next)
    }

    private fun tickPreview() {
        val p = previewPlayer ?: return
        if (p.isFailed()) {
            stopPreview()
            return
        }
        if (!previewStarted) {
            if (previewWanted && p.isPrepared()) {
                p.startAt(posSec, 1f)
                previewStarted = true
            }
            return
        }
        if (p.isFinished()) {
            if (loopOn && previewWanted) {
                p.seekTo(0.0)
                p.resume()
                posSec = 0.0
            } else {
                previewWanted = false
                isPlaying = false
                posSec = durSec
            }
            return
        }
        posSec = p.position().coerceIn(0.0, max(0.0, durSec))
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable
    private fun StemsScreen() {
        val night = Color(Ui.NIGHT)
        val surface = Color(Ui.SURFACE)
        val raised = Color(Ui.RAISED)
        val sun = Color(Ui.SUN)
        val text = Color(Ui.TEXT)
        val muted = Color(Ui.MUTED)
        val tint = Color(coverTint)

        var dragging by remember { mutableStateOf(false) }
        var dragPos by remember { mutableDoubleStateOf(0.0) }
        val shownPos = if (dragging) dragPos else posSec
        val activeStem = if (activeIdx in stems.indices) stems[activeIdx] else null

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
                                text = trackTitle.ifEmpty { getString(R.string.stems_title) },
                                color = Color.White,
                                fontSize = 18.sp,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = if (trackArtist.isNotEmpty()) {
                                    "$trackArtist • ${getString(R.string.stems_count, stems.size)}"
                                } else {
                                    getString(R.string.stems_count, stems.size)
                                },
                                color = Color.White.copy(alpha = 0.78f),
                                fontSize = 12.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        Surface(
                            color = if (loopOn) sun else Color.White.copy(alpha = 0.14f),
                            shape = RoundedCornerShape(16.dp),
                            modifier = Modifier
                                .padding(end = 6.dp)
                                .clip(RoundedCornerShape(16.dp))
                                .clickable { loopOn = !loopOn }
                        ) {
                            Text(
                                text = getString(if (loopOn) R.string.stems_loop_on else R.string.stems_loop_off),
                                color = if (loopOn) night else Color.White,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp)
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
                            sliderState.value = if (durSec > 0) {
                                (posSec / durSec).toFloat().coerceIn(0f, 1f)
                            } else 0f
                        }

                        Slider(
                            state = sliderState,
                            onValueChange = { frac ->
                                dragging = true
                                sliderState.value = frac
                                dragPos = durSec * frac
                            },
                            onValueChangeFinished = {
                                dragging = false
                                seekPreview(dragPos)
                            },
                            enabled = activeStem != null,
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
                            Text(
                                text = activeStem?.label ?: getString(R.string.stems_tap_hint),
                                color = if (activeStem != null) sun else muted,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.padding(horizontal = 8.dp)
                            )
                            Text(
                                text = Ui.fmt(durSec),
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
                                onClick = { skipStem(-1) },
                                modifier = Modifier.size(48.dp)
                            ) {
                                Icon(
                                    painter = painterResource(R.drawable.ic_prev),
                                    contentDescription = getString(R.string.act_prev_piece),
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
                                    .clickable { togglePlayPause() }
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
                                onClick = { skipStem(1) },
                                modifier = Modifier.size(48.dp)
                            ) {
                                Icon(
                                    painter = painterResource(R.drawable.ic_next),
                                    contentDescription = getString(R.string.act_next_piece),
                                    tint = text,
                                    modifier = Modifier.size(28.dp)
                                )
                            }
                        }
                    }
                }
            }
        ) { innerPadding ->
            if (stems.isEmpty()) {
                Box(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(innerPadding)
                        .padding(24.dp),
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = getString(R.string.stems_empty),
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
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    itemsIndexed(stems, key = { _, s -> s.stemPath }) { idx, stem ->
                        val active = idx == activeIdx
                        Surface(
                            color = if (active) raised else surface,
                            shape = RoundedCornerShape(16.dp),
                            border = if (active) BorderStroke(1.5.dp, sun) else null,
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(RoundedCornerShape(16.dp))
                                .clickable {
                                    if (active) togglePlayPause() else playStem(idx)
                                }
                        ) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Surface(
                                    color = if (active) sun else Color.White.copy(alpha = 0.14f),
                                    shape = CircleShape,
                                    modifier = Modifier.size(40.dp)
                                ) {
                                    Box(contentAlignment = Alignment.Center) {
                                        val showPause = active && isPlaying
                                        Icon(
                                            painter = painterResource(if (showPause) R.drawable.ic_pause else R.drawable.ic_play),
                                            contentDescription = getString(if (showPause) R.string.act_pause else R.string.act_play),
                                            tint = if (active) night else Color.White,
                                            modifier = Modifier.size(20.dp)
                                        )
                                    }
                                }

                                Spacer(modifier = Modifier.width(12.dp))

                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = stem.label,
                                        color = if (active) sun else text,
                                        fontSize = 15.sp,
                                        fontWeight = FontWeight.SemiBold,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    val meta = buildString {
                                        append(Ui.fmt(stem.durationSec))
                                        append(" • ")
                                        append(stem.clipCount)
                                        append("x")
                                        if (stem.loops) append(" • Loop")
                                        append(" • @")
                                        append(Ui.fmt(stem.firstSec))
                                    }
                                    Text(
                                        text = meta,
                                        color = muted,
                                        fontSize = 12.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }

                                Text(
                                    text = stem.stemPath.substringAfterLast('/'),
                                    color = muted.copy(alpha = 0.7f),
                                    fontSize = 11.sp,
                                    maxLines = 1
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}
