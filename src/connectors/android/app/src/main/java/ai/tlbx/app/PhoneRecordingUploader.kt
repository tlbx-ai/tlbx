package ai.tlbx.app

import android.content.Context
import android.util.Base64
import android.util.Log
import com.google.android.gms.tasks.Tasks
import com.google.android.gms.wearable.ChannelClient
import com.google.android.gms.wearable.Wearable
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Receives meeting audio files (.m4a) streamed from the Pixel Watch over Wear ChannelClient,
 * ACKs the Watch immediately once safely persisted on the Phone, and uploads them in 256 KB
 * chunks to the tlbx Server via LinkBridge whenever the workspace is connected.
 */
internal object PhoneRecordingUploader {
    private const val TAG = "TlbxWatchRec"
    private const val CHUNK_BYTES = 256 * 1024
    private const val MAX_FILE_BYTES = 24L * 1024L * 1024L

    private val receiverExec = Executors.newSingleThreadExecutor { r -> Thread(r, "tlbx-phone-rec-rx") }
    private val uploadExec = Executors.newSingleThreadExecutor { r -> Thread(r, "tlbx-phone-rec-tx") }
    private val uploading = AtomicBoolean(false)
    val isUploading: Boolean get() = uploading.get()
    private val pendingRpcs = ConcurrentHashMap<String, CompletableFuture<JSONObject>>()
    private val safeIdRegex = Regex("^[A-Za-z0-9_-]{3,80}$")

    private fun storageDir(context: Context): File =
        File(context.applicationContext.filesDir, "watch_recordings").apply { mkdirs() }

    fun handleIncomingChannel(context: Context, channel: ChannelClient.Channel) {
        val app = context.applicationContext
        receiverExec.execute {
            receiveRecording(app, channel)
        }
    }

    private fun receiveRecording(app: Context, channel: ChannelClient.Channel) {
        val client = Wearable.getChannelClient(app)
        val suffix = channel.path.removePrefix(WearBridge.PATH_RECORDING_PREFIX)
        val parts = suffix.split('/')
        val id = parts.getOrNull(0).orEmpty()
        val durationSec = parts.getOrNull(1)?.toIntOrNull()?.coerceAtLeast(1) ?: 1
        val startedAtMs = parts.getOrNull(2)?.toLongOrNull()?.takeIf { it > 0L } ?: System.currentTimeMillis()
        if (!safeIdRegex.matches(id)) {
            Log.w(TAG, "Rejected invalid watch recording id: $id")
            runCatching { client.close(channel) }
            return
        }

        val dir = storageDir(app)
        val partFile = File(dir, "$id.m4a.part")
        val finalFile = File(dir, "$id.m4a")
        val metaFile = File(dir, "$id.json")

        var totalBytes = 0L
        var ok = false
        try {
            val input = Tasks.await(client.getInputStream(channel))
            input.use { stream ->
                FileOutputStream(partFile).use { fos ->
                    val buf = ByteArray(64 * 1024)
                    while (true) {
                        val read = stream.read(buf)
                        if (read <= 0) break
                        totalBytes += read
                        if (totalBytes > MAX_FILE_BYTES) {
                            throw IllegalStateException("Recording exceeds max size")
                        }
                        fos.write(buf, 0, read)
                    }
                    fos.fd.sync()
                }
            }
            if (totalBytes > 0L) {
                if (finalFile.exists()) finalFile.delete()
                if (!partFile.renameTo(finalFile)) {
                    partFile.copyTo(finalFile, overwrite = true)
                    partFile.delete()
                }
                val stamp = SimpleDateFormat("dd.MM. HH:mm", Locale.getDefault()).format(Date(startedAtMs))
                val meta = JSONObject()
                    .put("id", id)
                    .put("title", "Watch $stamp")
                    .put("fileName", "$id.m4a")
                    .put("contentType", "audio/mp4")
                    .put("durationSeconds", durationSec)
                    .put("createdAtMs", startedAtMs)
                    .put("source", "watch")
                metaFile.writeText(meta.toString())
                ok = true
                Log.i(TAG, "Received watch recording $id ($totalBytes bytes, ${durationSec}s)")
            }
        } catch (e: Exception) {
            Log.w(TAG, "Failed receiving watch recording $id: ${e.message}")
            runCatching { partFile.delete() }
        } finally {
            runCatching { client.close(channel) }
        }

        if (ok) {
            WearBridge.sendWatchMessage(app, WearBridge.PATH_ACK_RECORDING, id, channel.nodeId)
            if (WearBridge.isWorkspaceReady()) {
                uploadPendingAsync(app)
            } else {
                // Wake headless WebView in background so the meeting recording uploads immediately
                // even while the phone stays locked in the user's pocket.
                HeadlessBrowserPool.wakeForWatch(app)
            }
        }
    }

    fun onJsResult(data: JSONObject) {
        val reqId = data.optString("reqId")
        if (reqId.isBlank()) return
        pendingRpcs.remove(reqId)?.complete(data)
    }

    fun uploadPendingAsync(context: Context) {
        val app = context.applicationContext
        if (!WearBridge.isWorkspaceReady()) return
        if (!uploading.compareAndSet(false, true)) return
        uploadExec.execute {
            try {
                val dir = storageDir(app)
                val metas = dir.listFiles { f -> f.isFile && f.name.endsWith(".json") }
                    ?.sortedBy { it.lastModified() }
                    ?: return@execute
                for (metaFile in metas) {
                    val browser = WearBridge.currentReadyBrowser() ?: break
                    HeadlessBrowserPool.touchActivity(app)
                    val meta = runCatching { JSONObject(metaFile.readText()) }.getOrNull()
                    if (meta == null) {
                        runCatching { metaFile.delete() }
                        continue
                    }
                    val id = meta.optString("id")
                    val audioFile = File(dir, "$id.m4a")
                    if (id.isBlank() || !audioFile.isFile || audioFile.length() <= 0L) {
                        runCatching { metaFile.delete() }
                        runCatching { audioFile.delete() }
                        continue
                    }
                    if (uploadSingle(browser, meta, audioFile)) {
                        runCatching { audioFile.delete() }
                        runCatching { metaFile.delete() }
                        Log.i(TAG, "Uploaded watch recording $id to tlbx server")
                    } else {
                        break // retry on next workspace ready
                    }
                }
            } finally {
                uploading.set(false)
            }
        }
    }

    private fun uploadSingle(browser: LinkBrowser, meta: JSONObject, audioFile: File): Boolean {
        val startRes = awaitRpc { reqId ->
            WearBridge.postToMain { browser.bridge.recordingUploadStart(reqId, meta) }
        } ?: return false
        if (!startRes.optBoolean("ok", false)) return false
        if (startRes.optBoolean("alreadyExists", false)) return true
        val uploadId = startRes.optString("uploadId")
        if (uploadId.isBlank()) return false

        val buf = ByteArray(CHUNK_BYTES)
        FileInputStream(audioFile).use { fis ->
            while (true) {
                val read = fis.read(buf)
                if (read <= 0) break
                val b64 = Base64.encodeToString(buf, 0, read, Base64.NO_WRAP)
                val chunkRes = awaitRpc { reqId ->
                    WearBridge.postToMain { browser.bridge.recordingUploadChunk(reqId, uploadId, b64) }
                } ?: return false
                if (!chunkRes.optBoolean("ok", false)) return false
            }
        }

        val doneRes = awaitRpc { reqId ->
            WearBridge.postToMain { browser.bridge.recordingUploadComplete(reqId, uploadId) }
        } ?: return false
        return doneRes.optBoolean("ok", false)
    }

    private fun awaitRpc(dispatch: (String) -> Unit): JSONObject? {
        val reqId = UUID.randomUUID().toString()
        val future = CompletableFuture<JSONObject>()
        pendingRpcs[reqId] = future
        return try {
            dispatch(reqId)
            future.get(20, TimeUnit.SECONDS)
        } catch (_: Exception) {
            null
        } finally {
            pendingRpcs.remove(reqId)
        }
    }
}
