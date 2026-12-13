package org.awctool.radio

import org.json.JSONObject
import java.io.Closeable
import java.io.FileDescriptor
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.channels.FileChannel
import java.nio.charset.StandardCharsets

/**
 * AWCPACK1 archive reader (.radiopak, .podpak, .scorepak, .playlistpak, .newspak).
 * Positional reads keep FileChannel thread-safe and decoupled from any shared descriptor offset.
 */
internal class Pack(
    private val channel: FileChannel,
    private val fd: FileDescriptor,
    private val owner: Closeable?
) {
    class Entry(
        @JvmField val offset: Long,
        @JvmField val length: Long
    )

    companion object {
        private val MAGIC = "AWCPACK1".toByteArray(StandardCharsets.US_ASCII)
        const val HEADER = 32
    }

    private val files = HashMap<String, Entry>()
    private val stations = ArrayList<Library.Station>()
    private val podcasts = ArrayList<Library.Station>()
    private val scores = ArrayList<Library.Station>()
    private val news = ArrayList<Schedule.Track>()
    private val playlists = ArrayList<Library.Station>()

    @JvmField val created: String
    @JvmField val sig: String

    init {
        try {
            val hdr = ByteBuffer.allocate(HEADER).order(ByteOrder.LITTLE_ENDIAN)
            readFully(hdr, 0)
            for (i in MAGIC.indices) {
                if (hdr.get(i) != MAGIC[i]) throw IOException("not an AWC station pack")
            }
            val version = hdr.getInt(8)
            if (version != 1) throw IOException("unsupported pack version $version")
            val idxOff = hdr.getLong(16)
            val idxLen = hdr.getLong(24)
            val size = channel.size()
            if (idxOff < HEADER || idxLen <= 0 || idxLen > (64L shl 20) || idxOff + idxLen > size) {
                throw IOException("the pack file is incomplete (copy it again)")
            }
            val idx = ByteBuffer.allocate(idxLen.toInt())
            readFully(idx, idxOff)
            val root = JSONObject(String(idx.array(), StandardCharsets.UTF_8))
            created = root.optString("created", "")
            sig = root.optString("sig", "")
            val f = root.getJSONObject("files")
            val it = f.keys()
            while (it.hasNext()) {
                val k = it.next()
                val a = f.getJSONArray(k)
                val off = a.getLong(0)
                val len = a.getLong(1)
                if (off < HEADER || len < 0 || off + len > idxOff) {
                    throw IOException("the pack file is damaged: $k")
                }
                files[k] = Entry(off, len)
            }
            Library.parse(root.getJSONArray("stations"), stations)
            for (st in stations) st.pack = this
            root.optJSONArray("podcasts")?.let { Library.parsePodcasts(it, podcasts) }
            for (p in podcasts) p.pack = this
            root.optJSONArray("scores")?.let { Library.parseScores(it, scores) }
            for (g in scores) g.pack = this
            root.optJSONArray("news")?.let { Library.parseNews(it, news) }
            root.optJSONArray("playlists")?.let { Library.parsePlaylists(it, playlists) }
            for (p in playlists) {
                p.pack = this
                p.fromPlaylistPack = true
            }
        } catch (e: IOException) {
            close()
            throw e
        } catch (e: Exception) {
            close()
            throw IOException("invalid pack: ${e.message}")
        }
    }

    @Throws(IOException::class)
    private fun readFully(buf: ByteBuffer, pos: Long) {
        while (buf.hasRemaining()) {
            val n = channel.read(buf, pos + buf.position())
            if (n < 0) throw IOException("unexpected end of file")
        }
    }

    fun stations(): List<Library.Station> = stations
    fun podcasts(): List<Library.Station> = podcasts
    fun scores(): List<Library.Station> = scores
    fun playlists(): List<Library.Station> = playlists
    fun news(): List<Schedule.Track> = news

    fun entry(path: String): Entry? = files[path]
    fun fd(): FileDescriptor = fd

    @Throws(IOException::class)
    fun readAt(pos: Long, buf: ByteBuffer): Int = channel.read(buf, pos)

    @Throws(IOException::class)
    fun read(path: String): ByteArray {
        val e = files[path]
        if (e == null || e.length > (16 shl 20)) throw IOException("missing: $path")
        val b = ByteBuffer.allocate(e.length.toInt())
        readFully(b, e.offset)
        return b.array()
    }

    fun close() {
        try { channel.close() } catch (_: IOException) {}
        try { owner?.close() } catch (_: IOException) {}
    }
}
