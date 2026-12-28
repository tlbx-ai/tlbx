package ai.tlbx.app.wear

import android.content.Context
import android.net.Uri
import android.os.Handler
import android.os.Looper
import com.google.android.gms.tasks.Tasks
import com.google.android.gms.wearable.Wearable
import org.json.JSONObject
import java.io.File
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

internal data class PendingWatchRecording(
    val id: String,
    val file: File,
    val startedAtMs: Long,
    val durationSec: Int,
)

/**
 * Durable local queue for Watch meeting recordings (.m4a) waiting to stream to the paired Phone
 * via Wear OS ChannelClient.sendFile() (zero-copy, O(1) RAM, survives offline meetings).
 */
internal object WearRecordingStore {
    private val io = Executors.newSingleThreadExecutor { r -> Thread(r, "tlbx-wear-rec-upload") }
    private val uploading = AtomicBoolean(false)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<() -> Unit>()

    fun dir(context: Context): File = File(context.applicationContext.filesDir, "recordings").apply { mkdirs() }

    fun addListener(listener: () -> Unit) {
        listeners.add(listener)
    }

    fun removeListener(listener: () -> Unit) {
        listeners.remove(listener)
    }

    private fun notifyChanged(context: Context) {
        WearStateStore.requestComplicationUpdate(context, TlbxRecorderComplicationService::class.java)
        mainHandler.post {
            for (l in listeners) l()
        }
    }

    fun saveRecordingMeta(context: Context, id: String, startedAtMs: Long, durationSec: Int) {
        val metaFile = File(dir(context), "$id.json")
        val json = JSONObject()
            .put("id", id)
            .put("startedAtMs", startedAtMs)
            .put("durationSec", durationSec)
            .toString()
        runCatching { metaFile.writeText(json) }
        notifyChanged(context)
    }

    fun listPending(context: Context): List<PendingWatchRecording> {
        val root = dir(context)
        val metas = root.listFiles { f -> f.isFile && f.name.endsWith(".json") } ?: return emptyList()
        return metas.mapNotNull { meta ->
            val obj = runCatching { JSONObject(meta.readText()) }.getOrNull() ?: return@mapNotNull null
            val id = obj.optString("id")
            if (id.isBlank()) return@mapNotNull null
            val audio = File(root, "$id.m4a")
            if (!audio.isFile || audio.length() <= 0L) {
                runCatching { meta.delete() }
                return@mapNotNull null
            }
            PendingWatchRecording(
                id = id,
                file = audio,
                startedAtMs = obj.optLong("startedAtMs", audio.lastModified()),
                durationSec = obj.optInt("durationSec", 0),
            )
        }.sortedByDescending { it.startedAtMs }
    }

    fun pendingCount(context: Context): Int = listPending(context).size

    fun markUploaded(context: Context, id: String) {
        val root = dir(context)
        runCatching { File(root, "$id.m4a").delete() }
        runCatching { File(root, "$id.json").delete() }
        notifyChanged(context)
    }

    fun uploadPendingAsync(context: Context, onDone: ((Boolean) -> Unit)? = null) {
        val app = context.applicationContext
        if (!uploading.compareAndSet(false, true)) {
            onDone?.invoke(true)
            return
        }
        io.execute {
            var allSent = true
            try {
                val pending = listPending(app)
                if (pending.isEmpty()) {
                    onDone?.invoke(true)
                    return@execute
                }
                val nodes = Tasks.await(Wearable.getNodeClient(app).connectedNodes)
                val target = nodes.firstOrNull { it.isNearby } ?: nodes.firstOrNull()
                if (target == null) {
                    allSent = false
                    return@execute
                }
                val client = Wearable.getChannelClient(app)
                for (item in pending) {
                    if (!item.file.isFile) continue
                    try {
                        val path = "${WearPhoneClient.PATH_RECORDING_PREFIX}${item.id}/${item.durationSec}/${item.startedAtMs}"
                        val ch = Tasks.await(client.openChannel(target.id, path))
                        try {
                            Tasks.await(client.sendFile(ch, Uri.fromFile(item.file)))
                        } finally {
                            // sendFile closes the channel when transfer finishes on Wear OS
                        }
                    } catch (_: Exception) {
                        allSent = false
                    }
                }
            } catch (_: Exception) {
                allSent = false
            } finally {
                uploading.set(false)
                notifyChanged(app)
                mainHandler.post { onDone?.invoke(allSent) }
            }
        }
    }
}
