package org.awctool.radio

import org.json.JSONArray
import org.json.JSONException
import java.util.Locale
import java.util.regex.Pattern

/** Parses GitHub releases for app updates and changelogs (pure Kotlin). */
internal object Releases {
    const val REPOSITORY = "Albotterin/AWC_from_RPF9_Extractor"
    const val LIST = "https://api.github.com/repos/$REPOSITORY/releases?per_page=30"
    const val PAGE = "https://github.com/$REPOSITORY/releases/tag/"
    private const val DOWNLOADS = "https://github.com/$REPOSITORY/releases/download/"
    private const val APK = "AWC-Radio.apk"
    private val MARKER = Pattern.compile("<!--\\s*awc-app:\\s*([0-9]+(?:\\.[0-9]+)+)\\s*-->")
    private val TITLE = Pattern.compile("(?i)\\bapp\\s+([0-9]+(?:\\.[0-9]+)+)")
    private val LINK = Pattern.compile("\\[([^\\]]*)\\]\\([^)]*\\)")
    private val ITALIC = Pattern.compile("(?<![*\\w])\\*(?!\\s)([^*]+?)\\*(?![*\\w])")
    private val BULLET = Pattern.compile("^(\\s*)[-*] +(.*)$")

    class Release(
        @JvmField val app: String,
        @JvmField val tag: String,
        @JvmField val published: String,
        @JvmField val notes: String,
        @JvmField val apk: String,
        @JvmField val size: Long,
        @JvmField val sha256: String
    ) {
        fun day(): String = if (published.length >= 10) published.substring(0, 10) else published
        fun download(): String = apk.ifEmpty { PAGE + tag }
    }

    class Line(
        @JvmField val heading: Boolean,
        @JvmField val text: String
    )

    @JvmStatic
    @Throws(JSONException::class)
    fun parse(json: String): List<Release> {
        val list = JSONArray(json)
        val out = ArrayList<Release>()
        for (i in 0 until list.length()) {
            val o = list.getJSONObject(i)
            if (o.optBoolean("draft") || o.optBoolean("prerelease")) continue
            val notes = if (o.isNull("body")) "" else o.optString("body")
            val title = if (o.isNull("name")) "" else o.optString("name")
            var found = MARKER.matcher(notes)
            if (!found.find()) {
                found = TITLE.matcher(title)
                if (!found.find()) continue
            }
            var apk = ""
            var sha256 = ""
            var size = 0L
            val assets = o.optJSONArray("assets")
            if (assets != null) {
                for (k in 0 until assets.length()) {
                    val a = assets.getJSONObject(k)
                    val url = a.optString("browser_download_url")
                    if (a.optString("name") == APK && url.startsWith(DOWNLOADS)) {
                        apk = url
                        size = maxOf(0L, a.optLong("size"))
                        val digest = if (a.isNull("digest")) "" else a.optString("digest")
                        sha256 = if (digest.startsWith("sha256:")) digest.substring(7) else ""
                    }
                }
            }
            val tag = o.optString("tag_name")
            if (!tag.matches(Regex("[A-Za-z0-9._-]+"))) continue
            out.add(Release(found.group(1)!!, tag, o.optString("published_at"), notes, apk, size, sha256))
        }
        out.sortWith { a, b ->
            val by = compare(b.app, a.app)
            if (by != 0) by else b.published.compareTo(a.published)
        }
        return out
    }

    @JvmStatic
    fun compare(a: String, b: String): Int {
        val x = a.split(".")
        val y = b.split(".")
        for (i in 0 until maxOf(x.size, y.size)) {
            val by = number(x, i).compareTo(number(y, i))
            if (by != 0) return by
        }
        return 0
    }

    private fun number(parts: List<String>, i: Int): Int {
        if (i >= parts.size) return 0
        val digits = parts[i].replace(Regex("[^0-9].*$"), "")
        return if (digits.isEmpty() || digits.length > 9) 0 else digits.toInt()
    }

    @JvmStatic
    fun newer(all: List<Release>, installed: String): List<Release> =
        all.filter { compare(it.app, installed) > 0 }

    @JvmStatic
    fun of(all: List<Release>, version: String): List<Release> =
        all.filter { compare(it.app, version) == 0 }

    @JvmStatic
    fun changelog(notes: String, german: Boolean): List<Line> {
        val headings = ArrayList<String>().apply { add("") }
        val sections = ArrayList<MutableList<String>>().apply { add(ArrayList()) }
        for (line in notes.replace("\r", "").replace(Regex("(?s)<!--.*?-->"), "").split("\n")) {
            if (line.startsWith("## ")) {
                headings.add(line.substring(3).trim())
                sections.add(ArrayList())
            } else {
                sections[sections.size - 1].add(line)
            }
        }
        val own = german && headings.any { it.startsWith("Was ist neu") }
        val wanted = if (own) arrayOf("Was ist neu", "Aktualisieren") else arrayOf("What's new", "Updating")
        val found = headings.any { it.startsWith(wanted[0]) }
        val out = ArrayList<Line>()
        for (i in headings.indices) {
            val heading = headings[i]
            val take = if (found) heading.startsWith(wanted[0]) || heading.startsWith(wanted[1])
            else !heading.startsWith("Files") && !heading.startsWith("Dateien")
            if (!take) continue
            val body = ArrayList<Line>()
            for (line in sections[i]) {
                if (line.trim().isEmpty() || (!found && line.lowercase(Locale.ROOT).contains("disclaimer"))) continue
                val t = line.trim()
                when {
                    t.startsWith("### ") -> body.add(Line(true, plain(t.substring(4))))
                    t.startsWith("**") && t.endsWith("**") && t.length > 4 && t.indexOf("**", 2) == t.length - 2 ->
                        body.add(Line(true, plain(t)))
                    else -> {
                        val b = BULLET.matcher(line)
                        if (b.matches()) {
                            val indent = if ((b.group(1)?.length ?: 0) >= 2) "    – " else "• "
                            body.add(Line(false, indent + plain(b.group(2) ?: "")))
                        } else {
                            body.add(Line(false, plain(t)))
                        }
                    }
                }
            }
            if (body.isEmpty()) continue
            if (heading.isNotEmpty()) out.add(Line(true, plain(heading)))
            out.addAll(body)
        }
        return out
    }

    private fun plain(s: String): String {
        val cleaned = LINK.matcher(s).replaceAll("$1").replace("**", "").replace("`", "")
        return ITALIC.matcher(cleaned).replaceAll("$1").trim()
    }
}
