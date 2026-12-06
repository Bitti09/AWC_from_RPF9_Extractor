package org.awctool.radio

import android.app.Activity
import android.app.AlertDialog
import android.app.PendingIntent
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.Toast
import androidx.core.content.IntentCompat
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.FilterInputStream
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.security.NoSuchAlgorithmException
import java.util.Locale
import java.util.concurrent.Executors
import kotlin.math.abs

/**
 * Downloads, verifies (size + SHA-256 + package name + longVersionCode), and hands APK updates
 * to Android's PackageInstaller. Zero deprecated APIs (uses longVersionCode & IntentCompat).
 */
internal object Installer {
    private const val PREF_WAITING = "updates_waiting"
    private const val WAIT = 10L * 60 * 1000
    private const val LIMIT = 64L * 1024 * 1024

    fun interface Source {
        @Throws(IOException::class)
        fun open(url: String): InputStream
    }

    private class Job(val release: Releases.Release) {
        @Volatile var cancelled = false
        var percent = 0
        var file: File? = null
        var handing = false
    }

    private class Failure(val msgRes: Int, detail: String) : Exception(detail)

    @JvmField var source: Source = Source { url -> open(url) }
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private var screen: Activity? = null
    private var job: Job? = null
    private var asked: Releases.Release? = null
    private var progress: AlertDialog? = null
    private var bar: ProgressBar? = null

    @JvmStatic
    fun start(a: Activity, release: Releases.Release) {
        screen = a
        when {
            release.apk.isEmpty() -> Updates.open(a, release.download())
            job != null -> go(a)
            !allowed(a) -> askToAllow(a, release)
            else -> load(a.applicationContext, release)
        }
    }

    @JvmStatic
    fun attach(a: Activity) {
        screen = a
        val pending = asked
        if (pending != null) {
            asked = null
            waiting(a, false)
            if (allowed(a)) start(a, pending)
            else Toast.makeText(a, R.string.update_not_allowed, Toast.LENGTH_LONG).show()
        } else if (job != null) {
            go(a)
        }
    }

    @JvmStatic
    fun detach(a: Activity) {
        if (screen !== a) return
        dismiss()
        screen = null
    }

    @JvmStatic
    fun resumeAfterRestart(c: Context): Boolean {
        val since = Updates.prefs(c).getLong(PREF_WAITING, 0L)
        if (since == 0L || asked != null) return false
        waiting(c, false)
        return abs(System.currentTimeMillis() - since) < WAIT && allowed(c) && job == null
    }

    @JvmStatic
    fun busy(): Boolean = job != null

    private fun allowed(c: Context): Boolean = c.packageManager.canRequestPackageInstalls()

    private fun waiting(c: Context, on: Boolean) {
        Updates.prefs(c).edit().putLong(PREF_WAITING, if (on) System.currentTimeMillis() else 0L).commit()
    }

    private fun askToAllow(a: Activity, release: Releases.Release) {
        AlertDialog.Builder(a, R.style.AppDialog)
            .setTitle(R.string.update_allow_title)
            .setMessage(R.string.update_allow)
            .setPositiveButton(R.string.update_allow_open) { _, _ ->
                try {
                    a.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${a.packageName}")))
                    asked = release
                    waiting(a, true)
                } catch (e: ActivityNotFoundException) {
                    AppLog.e("setting for unknown apps", e)
                    Updates.open(a, release.download())
                } catch (e: SecurityException) {
                    AppLog.e("setting for unknown apps", e)
                    Updates.open(a, release.download())
                }
            }
            .setNeutralButton(R.string.update_browser) { _, _ -> Updates.open(a, release.download()) }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    private fun go(a: Activity) {
        val cur = job ?: return
        if (cur.file == null) show(a) else hand(a.applicationContext, cur)
    }

    private fun show(a: Activity) {
        dismiss()
        val mine = job ?: return
        val box = LinearLayout(a).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(Ui.dp(a, 24f), Ui.dp(a, 12f), Ui.dp(a, 24f), 0)
        }
        val pb = ProgressBar(a, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 100
            progress = mine.percent
            progressDrawable = Ui.progressLine(a, Ui.RAISED, Ui.SUN)
        }
        bar = pb
        box.addView(pb, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, Ui.dp(a, 6f)))
        val then = Ui.text(a, a.getString(R.string.update_closes), 14f, Ui.MUTED).apply {
            setPadding(0, Ui.dp(a, 16f), 0, 0)
        }
        box.addView(then)
        progress = AlertDialog.Builder(a, R.style.AppDialog)
            .setTitle(a.getString(R.string.update_loading, mine.release.app))
            .setView(box)
            .setCancelable(false)
            .setNegativeButton(android.R.string.cancel) { _, _ ->
                mine.cancelled = true
                if (job === mine) job = null
            }
            .show()
    }

    private fun dismiss() {
        try { progress?.dismiss() } catch (_: IllegalArgumentException) {}
        progress = null
        bar = null
    }

    private fun place(c: Context): File = File(c.cacheDir, "update.apk")

    private fun load(c: Context, release: Releases.Release) {
        val mine = Job(release)
        job = mine
        screen?.let { show(it) }
        val from = source
        worker.execute {
            val file = place(c)
            var failed: Failure? = null
            try {
                fetch(from, mine, file)
                check(c, file)
            } catch (e: Failure) {
                failed = e
            } catch (e: IOException) {
                failed = Failure(R.string.update_load_failed, e.message.toString())
            } catch (e: NoSuchAlgorithmException) {
                failed = Failure(R.string.update_load_failed, e.message.toString())
            } catch (e: RuntimeException) {
                failed = Failure(R.string.update_load_failed, e.message.toString())
            }
            val why = failed
            if (why != null || mine.cancelled) file.delete()
            main.post {
                if (job !== mine || mine.cancelled) return@post
                if (why != null) {
                    AppLog.d("update ${mine.release.app}: ${why.message}")
                    job = null
                    dismiss()
                    failed(c, c.getString(why.msgRes), mine.release.download())
                    return@post
                }
                mine.file = file
                if (screen != null) hand(c, mine)
            }
        }
    }

    @Throws(IOException::class, NoSuchAlgorithmException::class, Failure::class)
    private fun fetch(from: Source, mine: Job, to: File) {
        val r = mine.release
        val sha = MessageDigest.getInstance("SHA-256")
        var done = 0L
        from.open(r.apk).use { inp ->
            FileOutputStream(to).use { out ->
                val block = ByteArray(16384)
                while (true) {
                    val n = inp.read(block)
                    if (n <= 0) break
                    if (mine.cancelled) return
                    done += n
                    if (done > LIMIT || (r.size > 0 && done > r.size)) {
                        throw Failure(R.string.update_broken, "longer than listed")
                    }
                    out.write(block, 0, n)
                    sha.update(block, 0, n)
                    val pct = if (r.size > 0) (done * 100 / r.size).toInt() else 0
                    if (pct != mine.percent) {
                        mine.percent = pct
                        main.post { if (job === mine) bar?.progress = pct }
                    }
                }
            }
        }
        if (r.size > 0 && done != r.size) {
            throw Failure(R.string.update_load_failed, "only $done of ${r.size} bytes")
        }
        if (r.sha256.isNotEmpty()) {
            val hex = sha.digest().joinToString("") { String.format(Locale.ROOT, "%02x", it.toInt() and 255) }
            if (!r.sha256.equals(hex, ignoreCase = true)) {
                throw Failure(R.string.update_broken, "checksum differs")
            }
        }
    }

    @Throws(Failure::class)
    private fun check(c: Context, file: File) {
        val found = c.packageManager.getPackageArchiveInfo(file.absolutePath, 0)
        if (found == null || found.packageName != c.packageName) {
            throw Failure(R.string.update_broken, "not this app")
        }
        try {
            val installed = c.packageManager.getPackageInfo(c.packageName, 0)
            if (found.longVersionCode < installed.longVersionCode) {
                throw Failure(R.string.update_broken, "an older build: ${found.versionName}")
            }
        } catch (_: PackageManager.NameNotFoundException) {
            throw Failure(R.string.update_broken, "own package unknown")
        }
    }

    private fun hand(c: Context, mine: Job) {
        dismiss()
        if (mine.handing) return
        mine.handing = true
        worker.execute {
            var error: String? = null
            try {
                session(c, mine)
            } catch (e: IOException) {
                AppLog.e("install ${mine.release.app}", e)
                error = e.message.toString()
            } catch (e: RuntimeException) {
                AppLog.e("install ${mine.release.app}", e)
                error = e.message.toString()
            }
            mine.file?.delete()
            val why = error
            main.post {
                if (job === mine) job = null
                if (why != null) failed(c, c.getString(R.string.update_refused, why), mine.release.download())
            }
        }
    }

    @Throws(IOException::class)
    private fun session(c: Context, mine: Job) {
        val file = mine.file ?: return
        val installer = c.packageManager.packageInstaller
        for (old in installer.mySessions) {
            try { installer.abandonSession(old.sessionId) } catch (_: RuntimeException) {}
        }
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName(c.packageName)
            setSize(file.length())
        }
        val id = installer.createSession(params)
        var committed = false
        try {
            installer.openSession(id).use { session ->
                FileInputStream(file).use { inp ->
                    session.openWrite("app.apk", 0, file.length()).use { out ->
                        val block = ByteArray(65536)
                        while (true) {
                            val n = inp.read(block)
                            if (n <= 0) break
                            out.write(block, 0, n)
                        }
                        session.fsync(out)
                    }
                }
                val answer = Intent(c, InstallReceiver::class.java).putExtra(InstallReceiver.EXTRA_PAGE, mine.release.download())
                val flags = PendingIntent.FLAG_UPDATE_CURRENT or if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
                session.commit(PendingIntent.getBroadcast(c, id, answer, flags).intentSender)
                committed = true
            }
        } finally {
            if (!committed) {
                try { installer.abandonSession(id) } catch (_: RuntimeException) {}
            }
        }
    }

    @JvmStatic
    fun answered(c: Context, answer: Intent, page: String?) {
        if (!answer.hasExtra(PackageInstaller.EXTRA_STATUS)) return
        val status = answer.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        when {
            status == PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                val question = IntentCompat.getParcelableExtra(answer, Intent.EXTRA_INTENT, Intent::class.java)
                try {
                    if (question != null) {
                        val s = screen
                        if (s != null) s.startActivity(question)
                        else c.startActivity(question.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    }
                } catch (e: RuntimeException) {
                    AppLog.e("question to install", e)
                    failed(c, c.getString(R.string.update_refused, e.message.toString()), page ?: "")
                }
            }
            status == PackageInstaller.STATUS_FAILURE_ABORTED ->
                Toast.makeText(c, R.string.update_aborted, Toast.LENGTH_LONG).show()
            status != PackageInstaller.STATUS_SUCCESS -> {
                val why = answer.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
                AppLog.d("install refused: $status $why")
                failed(c, c.getString(R.string.update_refused, if (why.isNullOrEmpty()) status.toString() else why), page ?: "")
            }
        }
    }

    private fun failed(c: Context, message: String, page: String) {
        val a = screen
        if (a == null || a.isFinishing || a.isDestroyed) {
            Toast.makeText(c, message, Toast.LENGTH_LONG).show()
            return
        }
        AlertDialog.Builder(a, R.style.AppDialog)
            .setTitle(R.string.update_not_done)
            .setMessage(message)
            .setPositiveButton(R.string.update_browser) { _, _ -> Updates.open(a, page) }
            .setNegativeButton(R.string.info_close, null)
            .show()
    }

    @Throws(IOException::class)
    private fun open(url: String): InputStream {
        val c = URL(url).openConnection() as HttpURLConnection
        var opened = false
        try {
            c.connectTimeout = 15_000
            c.readTimeout = 30_000
            c.setRequestProperty("User-Agent", "AWC-Radio-next")
            val code = c.responseCode
            if (code != 200) throw IOException("HTTP $code")
            if (c.url.protocol != "https") throw IOException("not a secure address")
            val inp = object : FilterInputStream(c.inputStream) {
                override fun close() {
                    try { super.close() } finally { c.disconnect() }
                }
            }
            opened = true
            return inp
        } finally {
            if (!opened) c.disconnect()
        }
    }
}
