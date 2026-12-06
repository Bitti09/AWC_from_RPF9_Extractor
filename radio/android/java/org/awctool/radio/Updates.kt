package org.awctool.radio

import android.app.Activity
import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.graphics.Typeface
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.text.style.StyleSpan
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import org.json.JSONException
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.Executors
import kotlin.math.abs

/** Checks GitHub releases for newer versions and displays formatted changelogs. */
internal object Updates {
    private const val PREF_AUTO = "updates_auto"
    private const val PREF_ASKED = "updates_asked"
    private const val PREF_SKIP = "updates_skip"
    private const val DAY = 24L * 60 * 60 * 1000
    private const val LIMIT = 4 * 1024 * 1024

    fun interface Source {
        @Throws(IOException::class)
        fun read(url: String): String
    }

    @JvmField var source: Source = Source { url -> download(url) }
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private var busy = false

    @JvmStatic
    fun automatic(c: Context): Boolean = prefs(c).getBoolean(PREF_AUTO, true)

    @JvmStatic
    fun setAutomatic(c: Context, on: Boolean) {
        prefs(c).edit().putBoolean(PREF_AUTO, on).apply()
    }

    @JvmStatic
    fun prefs(c: Context): SharedPreferences = c.getSharedPreferences(RadioService.PREFS, Context.MODE_PRIVATE)

    @JvmStatic
    fun onStart(a: Activity) {
        if (Installer.resumeAfterRestart(a) && !busy) {
            ask(a) { all, _ ->
                val newer = all?.let { Releases.newer(it, installed(a)) }
                if (!newer.isNullOrEmpty()) Installer.start(a, newer[0])
            }
            return
        }
        if (!automatic(a) || busy || Installer.busy() ||
            abs(System.currentTimeMillis() - prefs(a).getLong(PREF_ASKED, 0L)) < DAY
        ) return
        ask(a) { all, _ ->
            if (all == null) return@ask
            prefs(a).edit().putLong(PREF_ASKED, System.currentTimeMillis()).apply()
            val cur = installed(a)
            val newer = Releases.newer(all, cur)
            if (newer.isEmpty() || newer[0].app == prefs(a).getString(PREF_SKIP, "")) return@ask
            offer(a, cur, newer, true)
        }
    }

    @JvmStatic
    fun check(a: Activity) {
        if (busy) return
        Toast.makeText(a, R.string.update_checking, Toast.LENGTH_SHORT).show()
        ask(a) { all, error ->
            if (all == null) {
                val full = error.contains("HTTP 403") || error.contains("HTTP 429")
                AlertDialog.Builder(a, R.style.AppDialog)
                    .setTitle(R.string.update_failed_title)
                    .setMessage(if (full) R.string.update_busy else R.string.update_failed)
                    .setPositiveButton(R.string.info_close, null)
                    .show()
                return@ask
            }
            prefs(a).edit().putLong(PREF_ASKED, System.currentTimeMillis()).apply()
            val cur = installed(a)
            val newer = Releases.newer(all, cur)
            if (newer.isNotEmpty()) {
                offer(a, cur, newer, false)
                return@ask
            }
            var shown = Releases.of(all, cur)
            val text = SpannableStringBuilder()
            if (shown.isEmpty() && all.isNotEmpty()) {
                shown = Releases.of(all, all[0].app)
                text.append(a.getString(R.string.update_ahead, cur, all[0].app)).append("\n\n")
            }
            if (all.isEmpty()) text.append(a.getString(R.string.update_none))
            changelog(a, text, shown)
            AlertDialog.Builder(a, R.style.AppDialog)
                .setTitle(a.getString(R.string.update_current, cur))
                .setView(scroll(a, text))
                .setPositiveButton(R.string.info_close, null)
                .show()
        }
    }

    private fun offer(a: Activity, installed: String, newer: List<Releases.Release>, unasked: Boolean) {
        val latest = newer[0]
        val text = SpannableStringBuilder(a.getString(R.string.update_installed, installed)).append("\n\n")
        changelog(a, text, newer)
        val b = AlertDialog.Builder(a, R.style.AppDialog)
            .setTitle(a.getString(R.string.update_available, latest.app))
            .setView(scroll(a, text))
            .setPositiveButton(R.string.update_install) { _, _ -> Installer.start(a, latest) }
            .setNegativeButton(if (unasked) R.string.update_later else R.string.info_close, null)
        if (unasked) {
            b.setNeutralButton(R.string.update_skip) { _, _ ->
                prefs(a).edit().putString(PREF_SKIP, latest.app).apply()
            }
        }
        b.show()
    }

    private fun changelog(c: Context, text: SpannableStringBuilder, releases: List<Releases.Release>) {
        val german = c.resources.configuration.locales[0].language == "de"
        for (r in releases) {
            heading(text, c.getString(R.string.update_version, r.app, r.day()), Ui.SUN)
            for (line in Releases.changelog(r.notes, german)) {
                if (line.heading) heading(text, line.text, Ui.TEXT)
                else text.append(line.text).append('\n')
            }
            text.append('\n')
        }
    }

    private fun heading(text: SpannableStringBuilder, s: String, color: Int) {
        val from = text.length
        text.append(s)
        text.setSpan(StyleSpan(Typeface.BOLD), from, text.length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
        text.setSpan(ForegroundColorSpan(color), from, text.length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
        text.append('\n')
    }

    private fun scroll(c: Context, text: CharSequence): ScrollView {
        val t = Ui.text(c, "", 14f, Ui.TEXT).apply {
            this.text = text
            setLineSpacing(0f, 1.15f)
            setPadding(Ui.dp(c, 24f), Ui.dp(c, 8f), Ui.dp(c, 24f), Ui.dp(c, 8f))
        }
        return ScrollView(c).apply { addView(t) }
    }

    @JvmStatic
    fun open(a: Activity, url: String) {
        try {
            a.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addCategory(Intent.CATEGORY_BROWSABLE))
            Toast.makeText(a, R.string.update_install_hint, Toast.LENGTH_LONG).show()
        } catch (e: ActivityNotFoundException) {
            AppLog.e("open $url", e)
            Toast.makeText(a, a.getString(R.string.update_open_failed, url), Toast.LENGTH_LONG).show()
        } catch (e: SecurityException) {
            AppLog.e("open $url", e)
            Toast.makeText(a, a.getString(R.string.update_open_failed, url), Toast.LENGTH_LONG).show()
        }
    }

    @JvmStatic
    fun installed(c: Context): String = try {
        c.packageManager.getPackageInfo(c.packageName, 0).versionName ?: "0"
    } catch (_: Exception) {
        "0"
    }

    private fun ask(a: Activity, answer: (List<Releases.Release>?, String) -> Unit) {
        busy = true
        val from = source
        worker.execute {
            var all: List<Releases.Release>? = null
            var error = ""
            try {
                all = Releases.parse(from.read(Releases.LIST))
            } catch (e: IOException) {
                error = e.message.toString()
                AppLog.d("looking for updates: $e")
            } catch (e: JSONException) {
                error = e.message.toString()
                AppLog.d("looking for updates: $e")
            } catch (e: RuntimeException) {
                error = e.message.toString()
                AppLog.d("looking for updates: $e")
            }
            val found = all
            val why = error
            main.post {
                busy = false
                if (!a.isFinishing && !a.isDestroyed) answer(found, why)
            }
        }
    }

    @Throws(IOException::class)
    private fun download(url: String): String {
        val c = URL(url).openConnection() as HttpURLConnection
        try {
            c.connectTimeout = 10_000
            c.readTimeout = 15_000
            c.setRequestProperty("Accept", "application/vnd.github+json")
            c.setRequestProperty("User-Agent", "AWC-Radio-next")
            val code = c.responseCode
            if (code != 200) throw IOException("HTTP $code")
            c.inputStream.use { inp ->
                val out = ByteArrayOutputStream()
                val block = ByteArray(16384)
                while (true) {
                    val n = inp.read(block)
                    if (n <= 0) break
                    out.write(block, 0, n)
                    if (out.size() > LIMIT) throw IOException("the answer is too long")
                }
                return out.toString(Charsets.UTF_8.name())
            }
        } finally {
            c.disconnect()
        }
    }
}
