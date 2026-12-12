package org.awctool.radio

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/**
 * Live UTC station playback engine: preloads upcoming items, crossfades overlapping tracks,
 * layers DJ voiceovers with smooth music ducking, and loops music beds under DJ talk.
 */
internal class Engine(
    private val schedule: Schedule,
    private val clock: Clock,
    private val factory: Factory
) {
    fun interface Clock {
        fun now(): Double
    }

    interface Player {
        fun isPrepared(): Boolean
        fun isFailed(): Boolean
        fun isFinished(): Boolean
        fun startAt(posSec: Double, volume: Float)
        fun setVolume(volume: Float)
        fun loop()
        fun release()

        /**
         * Starts the player so its audio begins exactly at [startUtcSec] on the station's UTC
         * timeline, reading from [offsetSec] into the track. Players that cannot schedule
         * sample-accurately fall back to starting immediately at [offsetSec].
         */
        fun startAtAbs(startUtcSec: Double, offsetSec: Double, volume: Float) {
            startAt(offsetSec, volume)
        }
    }

    fun interface Factory {
        fun open(track: Schedule.Track): Player
    }

    companion object {
        const val PRELOAD = 25.0
        const val START_COMPENSATION = 0.08
        const val MAX_TRIES = 3
        const val TAIL = 0.25
        const val DUCK = 0.25f
        const val RAMP = 0.35
        const val VOICE_PRELOAD = 10.0

        private fun back(now: Double, from: Double, to: Double): Double {
            val inp = min(1.0, max(0.0, (now - (from - RAMP)) / RAMP))
            val outp = min(1.0, max(0.0, (to + RAMP - now) / RAMP))
            return inp * outp
        }

        private fun behindTalk(s: Slot, now: Double): Float {
            var most = 0.0
            s.lines?.forEach { l ->
                if (l.started || (!l.over && l.player != null && l.player!!.isPrepared())) {
                    val from = s.item.start + l.voice.at
                    most = max(most, back(now, from, from + l.voice.line.sec))
                }
            }
            s.others?.forEach { span ->
                most = max(most, back(now, s.item.start + span[0], s.item.start + span[1]))
            }
            return (1.0 - (1.0 - DUCK) * most).toFloat()
        }

        @JvmStatic
        fun bedVolume(it: Schedule.Item, now: Double, duck: Float): Float {
            val t = now - it.start
            val inp = min(1.0, max(0.0, t / RAMP))
            val outp = min(1.0, max(0.0, (it.track.sec - t) / RAMP))
            return (DUCK * inp * outp).toFloat() * volume(it, now, duck)
        }

        @JvmStatic
        fun volume(it: Schedule.Item, now: Double, duck: Float): Float {
            var v = 1.0
            val t = now - it.start
            val fadeIn = it.fadeIn
            val fadeOut = it.fadeOut
            if (fadeIn != null && t < fadeIn.at + fadeIn.len) {
                v *= fadeIn.gain(max(0.0, min(1.0, (t - fadeIn.at) / fadeIn.len)))
            }
            if (fadeOut != null && t > fadeOut.at) {
                v *= fadeOut.gain(1.0 - min(1.0, (t - fadeOut.at) / fadeOut.len))
            }
            return (v * duck).toFloat()
        }
    }

    private class Line(val voice: Schedule.Voice) {
        var player: Player? = null
        var started = false
        var over = false
    }

    private class Slot(val item: Schedule.Item, val bed: Schedule.Track?) {
        var player: Player? = null
        var started = false
        var dead = false
        var tries = 1
        var retryAt = 0.0
        var lines: MutableList<Line>? = null
        var others: List<DoubleArray>? = null
        var under: Player? = null
        var underStarted = false
        var underOver = false
    }

    private val slots = ArrayList<Slot>()
    private var duck = 1f
    private var current: Schedule.Item? = null
    private var changed = false
    private var failures = 0
    private var dj = false

    fun setDuck(d: Float) {
        duck = d
    }

    fun setDj(on: Boolean) {
        dj = on
        for (s in slots) {
            s.others = null
            if (!on) silence(s)
        }
    }

    fun schedule(): Schedule = schedule
    fun current(): Schedule.Item? = current

    fun takeChanged(): Boolean {
        val c = changed
        changed = false
        return c
    }

    fun itemAfter(it: Schedule.Item): Schedule.Item? =
        schedule.itemsFrom(it.start + 0.001, 3).firstOrNull { x -> x.start > it.start + 1e-6 }

    fun failures(): Int = failures
    fun openLines(): Int = slots.sumOf { s -> s.lines?.count { it.player != null } ?: 0 }
    fun openBeds(): Int = slots.count { it.under != null }
    fun openPlayers(): Int = slots.count { it.player != null }

    fun resync() {
        releaseAll()
        current = null
        changed = true
    }

    fun stop() {
        releaseAll()
        current = null
    }

    private fun releaseAll() {
        for (s in slots) kill(s)
        slots.clear()
    }

    private fun find(it: Schedule.Item): Slot? =
        slots.firstOrNull { s -> s.item.track.key == it.track.key && abs(s.item.start - it.start) < 1e-6 }

    private fun release(l: Line) {
        l.over = true
        l.player?.let { p ->
            try { p.release() } catch (_: RuntimeException) {}
            l.player = null
        }
    }

    private fun silence(s: Slot) {
        s.lines?.forEach { release(it) }
        s.lines = null
    }

    private fun talk(s: Slot, now: Double): Boolean {
        if (!dj) return false
        if (s.lines == null) {
            s.lines = schedule.voices(s.item).mapTo(ArrayList()) { Line(it) }
        }
        var busy = false
        for (l in s.lines!!) {
            val from = s.item.start + l.voice.at
            val to = from + l.voice.line.sec
            if (l.over || now < from - VOICE_PRELOAD) continue
            if (!l.started && now > to - 1.0) {
                release(l)
                continue
            }
            if (now > from - RAMP - 0.3 && now < to + RAMP + 0.3) busy = true
            if (l.player == null) {
                l.player = try { factory.open(l.voice.line) } catch (_: RuntimeException) { null }
                if (l.player == null) {
                    release(l)
                    continue
                }
            }
            val lp = l.player!!
            when {
                lp.isFailed() -> {
                    failures++
                    release(l)
                }
                !l.started -> {
                    if (lp.isPrepared() && s.started && now + START_COMPENSATION >= from) {
                        lp.startAtAbs(from, max(0.0, now + START_COMPENSATION - from), duck)
                        l.started = true
                    }
                }
                lp.isFinished() || now > to + 0.5 -> {
                    lp.release()
                    l.player = null
                    l.over = true
                }
                else -> lp.setVolume(duck)
            }
        }
        return busy
    }

    private fun others(s: Slot, now: Double): Boolean {
        if (s.others == null) s.others = schedule.talkOver(s.item, dj)
        for (span in s.others!!) {
            val from = s.item.start + span[0]
            val to = s.item.start + span[1]
            if (now > from - RAMP - 0.3 && now < to + RAMP + 0.3) return true
        }
        return false
    }

    private fun releaseBed(s: Slot) {
        s.under?.let { u ->
            try { u.release() } catch (_: RuntimeException) {}
            s.under = null
        }
        s.underStarted = false
    }

    private fun underlay(s: Slot, now: Double): Boolean {
        val bed = s.bed ?: return false
        if (s.underOver) return false
        if (s.under == null) {
            s.under = open(bed)
            if (s.under == null) {
                s.underOver = true
                return false
            }
        }
        val u = s.under!!
        if (u.isFailed()) {
            failures++
            releaseBed(s)
            s.underOver = true
            return false
        }
        val t = now - s.item.start
        if (!s.underStarted) {
            if (u.isPrepared() && s.started && now + START_COMPENSATION >= s.item.start) {
                u.loop()
                u.startAtAbs(
                    s.item.start,
                    max(0.0, now + START_COMPENSATION - s.item.start) % max(1.0, bed.sec),
                    bedVolume(s.item, now, duck)
                )
                s.underStarted = true
            }
        } else {
            u.setVolume(bedVolume(s.item, now, duck))
        }
        return t < RAMP + 0.2 || t > s.item.track.sec - RAMP - 0.2
    }

    private fun kill(s: Slot) {
        s.dead = true
        silence(s)
        releaseBed(s)
        s.player?.let { p ->
            try { p.release() } catch (_: RuntimeException) {}
            s.player = null
        }
    }

    private fun open(track: Schedule.Track): Player? = try {
        factory.open(track)
    } catch (_: RuntimeException) {
        null
    }

    fun tick(): Long {
        val now = clock.now()
        var busy = false
        for (it in schedule.itemsFrom(now, 4)) {
            if (it.start - now > PRELOAD) break
            if (now >= it.end) continue
            if (find(it) == null) {
                val s = Slot(it, schedule.bedOf(it))
                s.player = open(it.track)
                if (s.player == null) {
                    s.dead = true
                    s.retryAt = now + 1.0
                    failures++
                }
                slots.add(s)
            }
        }
        var cur: Slot? = null
        val iter = slots.iterator()
        while (iter.hasNext()) {
            val s = iter.next()
            val it = s.item
            val grace = if (it.fadeOut != null) 0.1 else if (it.end - it.start > it.track.sec - 0.01) TAIL else 0.0
            if (now >= it.end + grace) {
                kill(s)
                iter.remove()
                continue
            }
            if (s.dead) {
                if (s.retryAt > 0 && now >= s.retryAt && s.tries < MAX_TRIES && now < it.end - 2.0) {
                    s.tries++
                    s.started = false
                    s.dead = false
                    s.player = open(it.track)
                    if (s.player == null) {
                        s.dead = true
                        s.retryAt = now + 1.0
                        failures++
                    }
                } else {
                    continue
                }
            }
            val p = s.player ?: continue
            if (p.isFinished()) {
                kill(s)
                s.retryAt = 0.0
                continue
            }
            if (p.isFailed()) {
                failures++
                kill(s)
                s.retryAt = now + 1.0
                continue
            }
            if (talk(s, now)) busy = true
            if (others(s, now)) busy = true
            if (!s.started) {
                if (now + 2.0 >= it.start) busy = true
                if (p.isPrepared() && now + START_COMPENSATION >= it.start) {
                    p.startAtAbs(it.start, max(0.0, now + START_COMPENSATION - it.start), volume(it, now, duck) * behindTalk(s, now))
                    s.started = true
                }
            } else {
                p.setVolume(volume(it, now, duck) * behindTalk(s, now))
                val inEnd = it.fadeIn?.let { f -> f.at + f.len } ?: 0.0
                val goes = it.fadeOut?.let { f -> it.start + f.at } ?: it.end
                if (now - it.start < inEnd + 0.2 || now > goes - 0.2) busy = true
            }
            if (underlay(s, now)) busy = true
            if (s.started && (cur == null || it.start > cur.item.start)) cur = s
        }
        if (cur != null && cur.item !== current) {
            current = cur.item
            changed = true
        }
        return if (busy) 50L else 250L
    }
}
