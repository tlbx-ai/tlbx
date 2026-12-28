package ai.tlbx.app

import android.content.Context
import android.util.Base64
import android.util.Log
import com.google.android.gms.tasks.Tasks
import com.google.android.gms.wearable.ChannelClient
import com.google.android.gms.wearable.Wearable
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Full-duplex binary audio & control relay between Pixel Watch (/tlbx/voice/audio)
 * and the phone WebView's live tlbx /ws/voice bridge (window.__tlbxWatchVoice).
 * Frame wire format: [type: 1 byte][length: 4 bytes big-endian][payload: length bytes].
 */
internal object WearVoiceRelay {
    private const val TAG = "TlbxWearVoice"
    private const val FRAME_PCM_UP = 1
    private const val FRAME_PCM_DOWN = 2
    private const val FRAME_JSON = 3
    private const val FRAME_CLEAR_AUDIO = 4

    private val writer = Executors.newSingleThreadExecutor { r -> Thread(r, "tlbx-phone-voice-out") }
    private val active = AtomicBoolean(false)
    @Volatile
    private var appContext: Context? = null
    @Volatile
    private var activeChannel: ChannelClient.Channel? = null
    @Volatile
    private var dataOut: DataOutputStream? = null
    private val outLock = Any()

    val isActive: Boolean get() = active.get()

    fun handleChannel(context: Context, channel: ChannelClient.Channel) {
        val app = context.applicationContext
        appContext = app
        stopActive(notifyWeb = true, closeMessage = null)
        active.set(true)
        activeChannel = channel
        Thread({ runRelayLoop(app, channel) }, "tlbx-phone-voice-in").start()
    }

    private fun runRelayLoop(app: Context, channel: ChannelClient.Channel) {
        val client = Wearable.getChannelClient(app)
        try {
            val rawIn = Tasks.await(client.getInputStream(channel))
            val rawOut = Tasks.await(client.getOutputStream(channel))
            val inp = DataInputStream(BufferedInputStream(rawIn, 16 * 1024))
            val out = DataOutputStream(BufferedOutputStream(rawOut, 16 * 1024))
            dataOut = out

            while (active.get() && activeChannel === channel) {
                val type = inp.readUnsignedByte()
                val len = inp.readInt()
                if (len < 0 || len > 256 * 1024) break
                val payload = ByteArray(len)
                if (len > 0) inp.readFully(payload)

                when (type) {
                    FRAME_PCM_UP -> {
                        if (payload.isNotEmpty()) {
                            val b64 = Base64.encodeToString(payload, Base64.NO_WRAP)
                            WearBridge.sendWatchVoiceAudio(b64)
                        }
                    }
                    FRAME_JSON -> {
                        val obj = runCatching { JSONObject(payload.toString(Charsets.UTF_8)) }.getOrNull() ?: continue
                        when (obj.optString("type")) {
                            "start" -> {
                                val voice = obj.optString("voice", "")
                                val browser = WearBridge.awaitWorkspaceBrowser(app, 15_000L)
                                if (browser == null) {
                                    writeJsonSync(
                                        JSONObject()
                                            .put("type", "error")
                                            .put("message", "tlbx on phone is not connected")
                                    )
                                    break
                                }
                                WearBridge.startWatchVoice(browser, voice)
                            }
                            "tool_confirm_reply" -> {
                                val reqId = obj.optString("requestId")
                                val approved = obj.optBoolean("approved", false)
                                if (reqId.isNotBlank()) {
                                    WearBridge.confirmWatchVoiceTool(reqId, approved)
                                }
                            }
                            "stop" -> {
                                WearBridge.stopWatchVoice()
                                break
                            }
                        }
                    }
                }
            }
        } catch (e: Exception) {
            Log.d(TAG, "Watch voice relay closed: ${e.message}")
        } finally {
            if (activeChannel === channel) {
                stopActive(notifyWeb = true, closeMessage = null)
            } else {
                runCatching { client.close(channel) }
            }
        }
    }

    fun onDownstreamAudio(base64Pcm: String) {
        if (!active.get() || base64Pcm.isBlank()) return
        writer.execute {
            if (!active.get()) return@execute
            val bytes = runCatching { Base64.decode(base64Pcm, Base64.DEFAULT) }.getOrNull() ?: return@execute
            if (bytes.isEmpty()) return@execute
            runCatching { writeFrameSync(FRAME_PCM_DOWN, bytes) }
        }
    }

    fun onDownstreamClearAudio() {
        if (!active.get()) return
        writer.execute {
            if (!active.get()) return@execute
            runCatching { writeFrameSync(FRAME_CLEAR_AUDIO, ByteArray(0)) }
        }
    }

    fun onDownstreamEvent(event: JSONObject) {
        if (!active.get()) return
        val type = event.optString("type")
        val payload = event.toString().toByteArray(Charsets.UTF_8)
        writer.execute {
            if (!active.get()) return@execute
            runCatching { writeFrameSync(FRAME_JSON, payload) }
            if (type == "error" || type == "stopped") {
                stopActive(notifyWeb = false, closeMessage = null)
            }
        }
    }

    fun onWorkspaceDisconnected() {
        if (!active.get()) return
        stopActive(notifyWeb = false, closeMessage = "Phone disconnected from tlbx")
    }

    private fun writeJsonSync(obj: JSONObject) {
        runCatching { writeFrameSync(FRAME_JSON, obj.toString().toByteArray(Charsets.UTF_8)) }
    }

    private fun writeFrameSync(type: Int, payload: ByteArray) {
        val out = dataOut ?: return
        synchronized(outLock) {
            out.writeByte(type)
            out.writeInt(payload.size)
            if (payload.isNotEmpty()) out.write(payload)
            out.flush()
        }
    }

    fun stopActive(notifyWeb: Boolean, closeMessage: String?) {
        val wasActive = active.getAndSet(false)
        if (closeMessage != null && wasActive) {
            writeJsonSync(JSONObject().put("type", "error").put("message", closeMessage))
        }
        val ch = activeChannel
        activeChannel = null
        dataOut = null
        if (ch != null) {
            val ctx = appContext
            if (ctx != null) {
                runCatching { Wearable.getChannelClient(ctx).close(ch) }
            }
        }
        if (notifyWeb && wasActive) {
            WearBridge.stopWatchVoice()
        }
        appContext?.let { HeadlessBrowserPool.touchActivity(it) }
    }
}
