package org.awctool.radio

import kotlin.math.abs

/**
 * On-demand queue controller for podcasts, playlists, and score groups.
 */
internal class Episodes(
    private var list: List<Schedule.Track>,
    private val factory: Factory,
    private val memory: Memory
) {
    interface Player {
        fun isPrepared(): Boolean
        fun isFailed(): Boolean
        fun isFinished(): Boolean
        fun startAt(posSec: Double, volume: Float)
        fun pause()
        fun resume()
        fun seekTo(posSec: Double)
        fun position(): Double
        fun setVolume(volume: Float)
        fun release()
        fun loadingDone(): Int = 0
        fun loadingTotal(): Int = 0
    }

    fun interface Factory {
        fun create(episode: Schedule.Track): Player
    }

    interface Memory {
        fun position(key: String): Double
        fun remember(key: String, position: Double, heard: Boolean)
    }

    companion object {
        const val REPEAT_OFF = 0
        const val REPEAT_ALL = 1
        const val REPEAT_ONE = 2
        const val END_ZONE = 15.0
        private const val SAVE_EVERY = 5.0
    }

    private var repeat = REPEAT_OFF
    private var player: Player? = null
    private var index = -1
    private var wanted = false
    private var started = false
    private var failed = false
    private var ended = false
    private var target = 0.0
    private var saved = 0.0
    private var volume = 1f

    fun index(): Int = index
    fun count(): Int = list.size
    fun current(): Schedule.Track? = if (index < 0) null else list[index]
    fun currentPlayer(): Player? = player
    fun isPlaying(): Boolean = wanted

    fun replacePlayer(newPlayer: Player, startPos: Double) {
        drop()
        target = startPos.coerceIn(0.0, duration())
        saved = target
        started = false
        failed = false
        ended = false
        player = newPlayer
    }
    fun isLoading(): Boolean = wanted && !started && !failed
    fun loadingDone(): Int = if (isLoading()) player?.loadingDone() ?: 0 else 0
    fun loadingTotal(): Int = if (isLoading()) player?.loadingTotal() ?: 0 else 0
    fun hasFailed(): Boolean = failed
    fun hasEnded(): Boolean = ended
    fun duration(): Double = current()?.sec ?: 0.0

    fun position(): Double {
        if (index < 0) return 0.0
        if (ended) return duration()
        val p = if (started && player != null) player!!.position() else target
        return p.coerceIn(0.0, duration())
    }

    fun open(i: Int, play: Boolean) {
        android.util.Log.d("AWCRadio", "Episodes.open($i, play=$play) count=${list.size}")
        save()
        load(i.coerceIn(0, list.size - 1), play)
    }

    private fun load(i: Int, play: Boolean) {
        drop()
        index = i
        val t = list[i]
        target = memory.position(t.key)
        if (target < 0 || target > t.sec - END_ZONE) target = 0.0
        saved = target
        wanted = play
        started = false
        failed = false
        ended = false
        player = factory.create(t)
    }

    fun tick(): Boolean {
        val p = player ?: return false
        if (p.isFailed()) {
            failed = true
            wanted = false
            return false
        }
        if (!started) {
            if (wanted && p.isPrepared()) {
                p.startAt(target, volume)
                started = true
            }
            return false
        }
        if (p.isFinished()) {
            current()?.let { memory.remember(it.key, 0.0, true) }
            if (repeat == REPEAT_ONE) {
                load(index, wanted)
                return true
            }
            if (index + 1 < list.size || repeat == REPEAT_ALL) {
                load((index + 1) % list.size, wanted)
                return true
            }
            ended = true
            wanted = false
            drop()
            return false
        }
        if (abs(position() - saved) >= SAVE_EVERY) save()
        return false
    }

    fun play() {
        if (index < 0) return
        if (ended || failed) {
            load(index, true)
            return
        }
        wanted = true
        if (started) player?.resume()
    }

    fun pause() {
        wanted = false
        if (started) player?.pause()
        save()
    }

    fun seekTo(sec: Double) {
        if (index < 0 || failed) return
        if (ended) load(index, false)
        val to = sec.coerceIn(0.0, maxOf(0.0, duration() - 1.0))
        if (started) player?.seekTo(to) else target = to
        saved = to
        current()?.let { memory.remember(it.key, to, to >= duration() - END_ZONE) }
    }

    fun jump(seconds: Double) {
        seekTo(position() + seconds)
    }

    fun next(): Boolean {
        if (index < 0 || (index + 1 >= list.size && repeat != REPEAT_ALL)) return false
        open((index + 1) % list.size, wanted)
        return true
    }

    fun previous(): Boolean {
        if (index < 0) return false
        if (position() > 3 || (index == 0 && repeat != REPEAT_ALL)) {
            seekTo(0.0)
            return false
        }
        open((index + list.size - 1) % list.size, wanted)
        return true
    }

    fun setRepeat(how: Int) {
        repeat = how
    }

    fun reorder(order: List<Schedule.Track>, at: Int) {
        list = order
        index = at
    }

    fun setVolume(v: Float) {
        volume = v
        if (started) player?.setVolume(v)
    }

    fun save() {
        if (index < 0 || player == null || ended || failed) return
        val p = position()
        val heard = p >= duration() - END_ZONE
        current()?.let { memory.remember(it.key, if (heard) 0.0 else p, heard) }
        saved = p
    }

    private fun drop() {
        player?.release()
        player = null
    }

    fun release() {
        save()
        drop()
        wanted = false
        started = false
    }
}
