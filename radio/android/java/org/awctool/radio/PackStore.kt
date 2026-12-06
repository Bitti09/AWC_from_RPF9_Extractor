package org.awctool.radio

import android.content.Context
import android.content.SharedPreferences
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import java.io.Closeable
import java.io.FileInputStream
import java.io.IOException
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors

/**
 * Manages the user-selected SAF pack folder, background scanning, caching, and change notifications.
 */
internal object PackStore {
    private const val PREFS = "pack"
    private const val KEY_FOLDER = "folder"

    fun interface Listener {
        fun onStationsChanged()
    }

    private val listeners = CopyOnWriteArrayList<Listener>()
    private val main = Handler(Looper.getMainLooper())
    private val worker = Executors.newSingleThreadExecutor()
    private var catalog: Catalog? = null

    @JvmField
    @Volatile
    var error: String = ""

    @Volatile
    private var ready = false

    @JvmStatic
    fun addListener(l: Listener) {
        if (!listeners.contains(l)) listeners.add(l)
    }

    @JvmStatic
    fun removeListener(l: Listener) {
        listeners.remove(l)
    }

    private fun prefs(ctx: Context): SharedPreferences =
        ctx.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    @JvmStatic
    fun folder(ctx: Context): Uri? = prefs(ctx).getString(KEY_FOLDER, null)?.let { Uri.parse(it) }

    @JvmStatic
    fun folderName(ctx: Context): String {
        val u = folder(ctx) ?: return "-"
        return try {
            val id = DocumentsContract.getTreeDocumentId(u)
            val c = id.indexOf(':')
            if (c >= 0 && c + 1 < id.length) id.substring(c + 1) else id
        } catch (_: RuntimeException) {
            u.toString()
        }
    }

    @JvmStatic
    @Synchronized
    fun get(ctx: Context): Catalog {
        val cur = catalog ?: scan(ctx.applicationContext, null).also { catalog = it }
        ready = true
        return cur
    }

    @JvmStatic
    fun whenLoaded(ctx: Context, done: Runnable) {
        if (ready) done.run() else reload(ctx, false, done)
    }

    @JvmStatic
    fun setFolder(ctx: Context, tree: Uri) {
        prefs(ctx).edit().putString(KEY_FOLDER, tree.toString()).apply()
        reload(ctx, true, null)
    }

    @JvmStatic
    fun refresh(ctx: Context, done: Runnable?) {
        reload(ctx, false, done)
    }

    private fun reload(ctx: Context, fresh: Boolean, done: Runnable?) {
        val app = ctx.applicationContext
        worker.execute {
            val old = synchronized(this) { catalog }
            val next = try {
                scan(app, if (fresh) null else old)
            } catch (e: RuntimeException) {
                AppLog.e("reading the folder", e)
                old ?: Catalog.empty()
            }
            main.post {
                synchronized(this) {
                    ready = true
                    val changed = fresh || catalog == null || !next.sameAs(catalog)
                    val before = catalog
                    catalog = next
                    if (changed) {
                        Logos.clear()
                        for (l in listeners) l.onStationsChanged()
                    }
                    if (before != null && before !== next) before.closeUnused(next)
                }
                done?.run()
            }
        }
    }

    private fun scan(ctx: Context, old: Catalog?): Catalog {
        val tree = folder(ctx)
        if (tree == null) {
            error = ""
            return Catalog.empty()
        }
        val files = ArrayList<Catalog.Source>()
        try {
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(
                tree, DocumentsContract.getTreeDocumentId(tree)
            )
            val columns = arrayOf(
                Document.COLUMN_DOCUMENT_ID,
                Document.COLUMN_DISPLAY_NAME,
                Document.COLUMN_SIZE,
                Document.COLUMN_LAST_MODIFIED
            )
            ctx.contentResolver.query(children, columns, null, null, null).use { c ->
                if (c == null) throw IllegalStateException("no answer from the file system")
                while (c.moveToNext()) {
                    val name = c.getString(1)
                    if (Catalog.isPack(name)) {
                        files.add(Catalog.Source(c.getString(0), name, c.getLong(2), c.getLong(3)))
                    }
                }
            }
            error = ""
        } catch (e: RuntimeException) {
            error = e.message.toString()
            AppLog.d("folder cannot be read: $e")
            return old ?: Catalog.empty()
        }
        val result = Catalog.load(files, old) { source ->
            open(ctx, DocumentsContract.buildDocumentUriUsingTree(tree, source.id))
        }
        if (result.scores.isNotEmpty()) MixCache.pruneStale(ctx, result.scores)
        if (old == null || !result.sameAs(old)) {
            AppLog.d(
                "folder read: ${files.size} pack file(s), ${result.stations.size} station(s), " +
                    "${result.podcasts.size} podcast(s), ${result.scores.size} score group(s), " +
                    "${result.playlists.size} playlist(s)"
            )
            for (p in result.problems) AppLog.d("skipped $p")
        }
        return result
    }

    @Throws(Exception::class)
    private fun open(ctx: Context, uri: Uri): Pack {
        val pfd = ctx.contentResolver.openFileDescriptor(uri, "r") ?: throw IOException("cannot open the file")
        val fis = FileInputStream(pfd.fileDescriptor)
        return try {
            // Retain strong reference to both fis and pfd so GC cannot finalize fis and close its FileChannel.
            val owner = Closeable {
                try { fis.close() } catch (_: IOException) {}
                try { pfd.close() } catch (_: IOException) {}
            }
            Pack(fis.channel, pfd.fileDescriptor, owner)
        } catch (e: Exception) {
            try { fis.close() } catch (_: IOException) {}
            try { pfd.close() } catch (_: IOException) {}
            throw e
        }
    }
}
