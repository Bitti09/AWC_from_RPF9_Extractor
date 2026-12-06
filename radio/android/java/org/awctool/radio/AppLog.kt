package org.awctool.radio

import android.content.Context
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.PrintWriter
import java.io.RandomAccessFile
import java.io.StringWriter
import java.text.SimpleDateFormat
import java.util.ArrayDeque
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/**
 * Small rolling log kept in memory and in device-protected files/log.txt for the "Info & log" screen,
 * including crash traces and Direct Boot alarm logs.
 */
internal object AppLog {
    private const val MAX_LINES = 300
    private const val MAX_FILE = 100L * 1024L
    private val lines = ArrayDeque<String>()
    private var file: File? = null

    @JvmStatic
    @Synchronized
    fun init(ctx: Context) {
        if (file != null) return
        val dir = ctx.createDeviceProtectedStorageContext().filesDir
        var f = File(dir, "log.txt")
        if (f.length() > MAX_FILE) {
            val old = File(dir, "log.old.txt")
            old.delete()
            f.renameTo(old)
            f = File(dir, "log.txt")
        }
        file = f
    }

    @JvmStatic
    @Synchronized
    fun d(msg: String) {
        val f = SimpleDateFormat("HH:mm:ss.SSS", Locale.US).apply {
            timeZone = TimeZone.getTimeZone("UTC")
        }
        val line = "${f.format(Date())}  $msg"
        lines.addLast(line)
        while (lines.size > MAX_LINES) lines.removeFirst()
        file?.let { target ->
            try {
                FileOutputStream(target, true).use { out ->
                    out.write("$line\n".toByteArray(Charsets.UTF_8))
                }
            } catch (_: IOException) {
            }
        }
    }

    @JvmStatic
    @Synchronized
    fun e(msg: String, t: Throwable) {
        val sw = StringWriter()
        t.printStackTrace(PrintWriter(sw))
        d("ERROR $msg: ${sw.toString().replace("\n", "\n    ")}")
    }

    @JvmStatic
    @Synchronized
    fun text(): String {
        val sb = StringBuilder()
        val target = file
        if (target != null && target.exists()) {
            try {
                val b = ByteArray(minOf(target.length(), 24L * 1024L).toInt())
                RandomAccessFile(target, "r").use { raf ->
                    raf.seek(maxOf(0L, target.length() - b.size))
                    raf.readFully(b)
                }
                sb.append(String(b, Charsets.UTF_8))
            } catch (_: IOException) {
            }
        }
        if (sb.isEmpty()) {
            for (l in lines) sb.append(l).append('\n')
        }
        return sb.toString()
    }

    @JvmStatic
    @Synchronized
    fun clear() {
        lines.clear()
        val target = file ?: return
        try {
            if (target.exists()) FileOutputStream(target, false).close()
            File(target.parentFile, "log.old.txt").delete()
        } catch (_: IOException) {
        }
    }
}
