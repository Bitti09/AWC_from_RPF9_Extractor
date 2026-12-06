package org.awctool.radio

import android.content.Context

/** Persists podcast playback positions, heard flags, and last-played episode. */
internal class Heard(c: Context) : Episodes.Memory {
    private val prefs = c.applicationContext.getSharedPreferences("podcasts", Context.MODE_PRIVATE)

    override fun position(key: String): Double = prefs.getFloat("at:$key", 0f).toDouble()

    override fun remember(key: String, position: Double, heard: Boolean) {
        val e = prefs.edit().putFloat("at:$key", if (heard) 0f else position.toFloat())
        if (heard) e.putBoolean("done:$key", true)
        e.apply()
    }

    fun done(key: String): Boolean = prefs.getBoolean("done:$key", false)

    fun last(podcast: String): Int = prefs.getInt("last:$podcast", -1)

    fun setLast(podcast: String, episode: Int) {
        prefs.edit().putInt("last:$podcast", episode).putString("show", podcast).apply()
    }

    fun lastShow(): String = prefs.getString("show", "") ?: ""

    fun resumeAt(podcast: Library.Station): Int {
        val last = last(podcast.name)
        val n = podcast.songs.size
        if (last < 0 || last >= n) return -1
        for (k in 0 until n) {
            val i = (last + k) % n
            val key = podcast.songs[i].key
            if (!done(key) || position(key) > 0) return i
        }
        return -1
    }
}
