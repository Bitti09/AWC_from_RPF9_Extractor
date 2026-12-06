package org.awctool.radio

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSpec
import java.io.FileInputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.channels.FileChannel

/**
 * Media3 BaseDataSource that reads a byte-range entry directly from an AWCPACK1 file
 * via positional FileChannel.read(ByteBuffer, pos) — zero temp copies, thread-safe, seekable.
 */
@UnstableApi
internal class PackDataSource(
    private val pack: Pack,
    private val entry: Pack.Entry
) : BaseDataSource(/* isNetwork = */ false) {

    private var uri: Uri? = null
    private var channel: FileChannel? = null
    private var fis: FileInputStream? = null
    private var readPos: Long = 0L
    private var bytesRemaining: Long = 0L
    private var opened = false

    override fun open(dataSpec: DataSpec): Long {
        uri = dataSpec.uri
        transferInitializing(dataSpec)
        val start = dataSpec.position
        if (start < 0 || start > entry.length) {
            throw IOException("Position $start outside pack entry (${entry.length})")
        }
        val stream = FileInputStream(pack.fd())
        fis = stream
        channel = stream.channel
        readPos = entry.offset + start
        bytesRemaining = if (dataSpec.length != C.LENGTH_UNSET.toLong()) {
            minOf(dataSpec.length, entry.length - start)
        } else {
            entry.length - start
        }
        opened = true
        transferStarted(dataSpec)
        return bytesRemaining
    }

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (length == 0) return 0
        if (bytesRemaining <= 0L) return C.RESULT_END_OF_INPUT
        val ch = channel ?: return C.RESULT_END_OF_INPUT
        val toRead = minOf(length.toLong(), bytesRemaining).toInt()
        val bb = ByteBuffer.wrap(buffer, offset, toRead)
        val n = ch.read(bb, readPos)
        if (n <= 0) return C.RESULT_END_OF_INPUT
        readPos += n
        bytesRemaining -= n
        bytesTransferred(n)
        return n
    }

    override fun getUri(): Uri? = uri

    override fun close() {
        uri = null
        channel = null
        // Do NOT close pack.fd() — FileInputStream(FileDescriptor) only wraps the shared fd;
        // closing it would close the underlying descriptor on some Android versions.
        fis = null
        if (opened) {
            opened = false
            transferEnded()
        }
    }

    class Factory(private val pack: Pack, private val entry: Pack.Entry) : DataSource.Factory {
        override fun createDataSource(): DataSource = PackDataSource(pack, entry)
    }
}
