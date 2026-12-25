package ai.tlbx.app.wear

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.AudioTrack
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.NoiseSuppressor
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import com.google.android.gms.tasks.Tasks
import com.google.android.gms.wearable.ChannelClient
import com.google.android.gms.wearable.Wearable
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.atomic.AtomicBoolean

internal data class VoiceTranscriptLine(val role: String, val text: String)

internal data class VoiceToolConfirm(val requestId: String, val tool: String, val summary: String)

internal data class VoiceUiState(
    val active: Boolean = false,
    val status: String = "",
    val muted: Boolean = false,
    val lines: List<VoiceTranscriptLine> = emptyList(),
    val pendingConfirm: VoiceToolConfirm? = null,
)

/**
 * Full-duplex live tlbx Voice Session service on Wear OS.
 * Streams 24 kHz 16-bit mono PCM over a Wear OS ChannelClient socket to the paired phone,
 * which relays directly into tlbx's /ws/voice orchestrator and returns assistant speech + events.
 */
internal class WearVoiceService : Service() {
    private val running = AtomicBoolean(false)
    private var workerThread: Thread? = null
    private var readThread: Thread? = null
    private var channel: ChannelClient.Channel? = null
    private var dataOut: DataOutputStream? = null
    private val outLock = Any()
    private var audioRecord: AudioRecord? = null
    private var audioTrack: AudioTrack? = null
    private var aec: AcousticEchoCanceler? = null
    private var ns: NoiseSuppressor? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopSession()
                return START_NOT_STICKY
            }
            ACTION_TOGGLE_MUTE -> {
                val nextMuted = !currentState.muted
                publishState(currentState.copy(muted = nextMuted))
                return START_STICKY
            }
            ACTION_CONFIRM_TOOL -> {
                val reqId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
                val approved = intent.getBooleanExtra(EXTRA_APPROVED, false)
                if (reqId.isNotBlank()) {
                    sendControlJson(
                        JSONObject()
                            .put("type", "tool_confirm_reply")
                            .put("requestId", reqId)
                            .put("approved", approved)
                    )
                    publishState(currentState.copy(pendingConfirm = null))
                }
                return START_STICKY
            }
            else -> {
                if (running.compareAndSet(false, true)) {
                    startForegroundCompat()
                    publishState(VoiceUiState(active = true, status = getString(R.string.voice_connecting)))
                    WearStateStore.requestComplicationUpdate(this, TlbxVoiceComplicationService::class.java)
                    workerThread = Thread({ runVoiceLoop() }, "tlbx-wear-voice").apply { start() }
                }
                return START_STICKY
            }
        }
    }

    override fun onDestroy() {
        stopSession()
        super.onDestroy()
    }

    private fun startForegroundCompat() {
        val nm = getSystemService(NotificationManager::class.java)
        if (nm.getNotificationChannel(NOTIF_CHANNEL) == null) {
            nm.createNotificationChannel(
                NotificationChannel(NOTIF_CHANNEL, getString(R.string.voice_notif_title), NotificationManager.IMPORTANCE_LOW)
            )
        }
        val tapIntent = PendingIntent.getActivity(
            this,
            501,
            Intent(this, WearVoiceSessionActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val notif = Notification.Builder(this, NOTIF_CHANNEL)
            .setSmallIcon(R.drawable.ic_tlbx_mono)
            .setContentTitle(getString(R.string.voice_notif_title))
            .setContentText(getString(R.string.voice_notif_text))
            .setContentIntent(tapIntent)
            .setOngoing(true)
            .build()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
        } else {
            startForeground(NOTIF_ID, notif)
        }
    }

    @SuppressLint("MissingPermission")
    private fun runVoiceLoop() {
        try {
            val nodes = Tasks.await(Wearable.getNodeClient(this).connectedNodes)
            val target = nodes.firstOrNull { it.isNearby } ?: nodes.firstOrNull()
            if (target == null) {
                publishState(VoiceUiState(active = false, status = getString(R.string.phone_unreachable)))
                stopSession()
                return
            }

            val client = Wearable.getChannelClient(this)
            val ch = Tasks.await(client.openChannel(target.id, WearPhoneClient.PATH_VOICE_CHANNEL))
            channel = ch

            val rawOut = Tasks.await(client.getOutputStream(ch))
            val rawIn = Tasks.await(client.getInputStream(ch))
            val out = DataOutputStream(BufferedOutputStream(rawOut, 16 * 1024))
            val inp = DataInputStream(BufferedInputStream(rawIn, 16 * 1024))
            dataOut = out

            // Prepare low-latency speaker playback (24 kHz 16-bit mono PCM)
            val minOutBuf = AudioTrack.getMinBufferSize(
                SAMPLE_RATE,
                AudioFormat.CHANNEL_OUT_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
            ).coerceAtLeast(CHUNK_BYTES * 3)
            val track = AudioTrack.Builder()
                .setAudioAttributes(
                    AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
                        .build()
                )
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(SAMPLE_RATE)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_MONO)
                        .build()
                )
                .setBufferSizeInBytes(minOutBuf)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .apply {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                        setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                    }
                }
                .build()
            audioTrack = track
            track.play()

            // Start reader thread for incoming assistant PCM + JSON events
            readThread = Thread({ readDownstream(inp, track) }, "tlbx-wear-voice-in").apply { start() }

            // Tell phone bridge to start tlbx /ws/voice
            sendControlJson(JSONObject().put("type", "start"))

            // Capture watch mic with hardware AEC + NoiseSuppressor
            val minInBuf = AudioRecord.getMinBufferSize(
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
            ).coerceAtLeast(CHUNK_BYTES * 2)
            val rec = AudioRecord(
                MediaRecorder.AudioSource.VOICE_COMMUNICATION,
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                minInBuf,
            )
            if (rec.state != AudioRecord.STATE_INITIALIZED) {
                rec.release()
                publishState(VoiceUiState(active = false, status = getString(R.string.voice_mic_required)))
                stopSession()
                return
            }
            audioRecord = rec
            if (AcousticEchoCanceler.isAvailable()) {
                aec = runCatching { AcousticEchoCanceler.create(rec.audioSessionId)?.apply { enabled = true } }.getOrNull()
            }
            if (NoiseSuppressor.isAvailable()) {
                ns = runCatching { NoiseSuppressor.create(rec.audioSessionId)?.apply { enabled = true } }.getOrNull()
            }
            rec.startRecording()

            val pcmBuf = ByteArray(CHUNK_BYTES)
            while (running.get()) {
                val read = rec.read(pcmBuf, 0, pcmBuf.size)
                if (read <= 0) {
                    if (read < 0) break
                    continue
                }
                if (currentState.muted) continue
                writeFrame(FRAME_PCM_UP, pcmBuf, read)
            }
        } catch (e: Exception) {
            if (running.get()) {
                publishState(currentState.copy(active = false, status = e.message ?: getString(R.string.phone_unreachable)))
            }
        } finally {
            stopSession()
        }
    }

    private fun readDownstream(inp: DataInputStream, track: AudioTrack) {
        try {
            while (running.get()) {
                val type = inp.readUnsignedByte()
                val len = inp.readInt()
                if (len < 0 || len > 256 * 1024) break
                val payload = ByteArray(len)
                if (len > 0) inp.readFully(payload)

                when (type) {
                    FRAME_PCM_DOWN -> {
                        if (running.get() && payload.isNotEmpty()) {
                            track.write(payload, 0, payload.size)
                        }
                    }
                    FRAME_CLEAR_AUDIO -> {
                        runCatching {
                            track.pause()
                            track.flush()
                            track.play()
                        }
                    }
                    FRAME_JSON -> {
                        val obj = runCatching { JSONObject(payload.toString(Charsets.UTF_8)) }.getOrNull() ?: continue
                        handleControlEvent(obj)
                    }
                }
            }
        } catch (_: Exception) {
            // Channel closed
        } finally {
            if (running.get()) {
                stopSession()
            }
        }
    }

    private fun handleControlEvent(obj: JSONObject) {
        when (obj.optString("type")) {
            "ready" -> publishState(currentState.copy(active = true, status = getString(R.string.voice_listening)))
            "status" -> {
                val st = obj.optString("status").ifBlank { getString(R.string.voice_listening) }
                publishState(currentState.copy(status = st))
            }
            "transcript", "chat" -> {
                val role = obj.optString("role", "assistant")
                val delta = obj.optString("content")
                if (delta.isBlank()) return
                val list = currentState.lines.toMutableList()
                if (obj.optString("type") == "transcript" && list.isNotEmpty() && list.last().role == role) {
                    val last = list.removeAt(list.lastIndex)
                    list.add(last.copy(text = (last.text + delta).takeLast(600)))
                } else {
                    list.add(VoiceTranscriptLine(role, delta.take(600)))
                    if (list.size > 16) list.removeAt(0)
                }
                publishState(currentState.copy(lines = list))
            }
            "tool_confirm" -> {
                val reqId = obj.optString("requestId")
                val tool = obj.optString("tool")
                val summary = obj.optString("summary", tool)
                if (reqId.isNotBlank()) {
                    publishState(currentState.copy(pendingConfirm = VoiceToolConfirm(reqId, tool, summary)))
                }
            }
            "error" -> {
                val msg = obj.optString("message", "Voice error")
                publishState(currentState.copy(active = false, status = msg))
                stopSession()
            }
            "stopped" -> {
                val st = obj.optString("status", "")
                publishState(currentState.copy(active = false, status = st))
                stopSession()
            }
        }
    }

    private fun sendControlJson(obj: JSONObject) {
        val bytes = obj.toString().toByteArray(Charsets.UTF_8)
        runCatching { writeFrame(FRAME_JSON, bytes, bytes.size) }
    }

    private fun writeFrame(type: Int, payload: ByteArray, length: Int) {
        val out = dataOut ?: return
        synchronized(outLock) {
            out.writeByte(type)
            out.writeInt(length)
            if (length > 0) out.write(payload, 0, length)
            out.flush()
        }
    }

    private fun stopSession() {
        val wasRunning = running.getAndSet(false)
        runCatching { sendControlJson(JSONObject().put("type", "stop")) }
        runCatching { aec?.release() }; aec = null
        runCatching { ns?.release() }; ns = null
        runCatching { audioRecord?.stop() }
        runCatching { audioRecord?.release() }; audioRecord = null
        runCatching { audioTrack?.pause(); audioTrack?.flush(); audioTrack?.release() }; audioTrack = null
        val ch = channel
        channel = null
        dataOut = null
        if (ch != null) {
            runCatching { Wearable.getChannelClient(this).close(ch) }
        }
        if (wasRunning || currentState.active) {
            publishState(currentState.copy(active = false, muted = false, pendingConfirm = null))
            WearStateStore.requestComplicationUpdate(this, TlbxVoiceComplicationService::class.java)
        }
        runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
        stopSelf()
    }

    companion object {
        const val ACTION_START = "ai.tlbx.wear.VOICE_START"
        const val ACTION_STOP = "ai.tlbx.wear.VOICE_STOP"
        const val ACTION_TOGGLE_MUTE = "ai.tlbx.wear.VOICE_TOGGLE_MUTE"
        const val ACTION_CONFIRM_TOOL = "ai.tlbx.wear.VOICE_CONFIRM_TOOL"
        const val EXTRA_REQUEST_ID = "request_id"
        const val EXTRA_APPROVED = "approved"

        private const val NOTIF_CHANNEL = "tlbx_wear_voice"
        private const val NOTIF_ID = 701
        private const val SAMPLE_RATE = 24_000
        private const val CHUNK_BYTES = 4_800 // 100 ms @ 24 kHz 16-bit mono
        private const val FRAME_PCM_UP = 1
        private const val FRAME_PCM_DOWN = 2
        private const val FRAME_JSON = 3
        private const val FRAME_CLEAR_AUDIO = 4

        private val mainHandler = Handler(Looper.getMainLooper())
        private val listeners = CopyOnWriteArraySet<(VoiceUiState) -> Unit>()
        @Volatile
        var currentState: VoiceUiState = VoiceUiState()
            private set

        val isRunning: Boolean get() = currentState.active

        fun addListener(listener: (VoiceUiState) -> Unit) {
            listeners.add(listener)
        }

        fun removeListener(listener: (VoiceUiState) -> Unit) {
            listeners.remove(listener)
        }

        private fun publishState(next: VoiceUiState) {
            currentState = next
            mainHandler.post {
                for (l in listeners) l(next)
            }
        }

        fun start(context: Context) {
            val intent = Intent(context, WearVoiceService::class.java).setAction(ACTION_START)
            context.startForegroundService(intent)
        }

        fun stop(context: Context) {
            val intent = Intent(context, WearVoiceService::class.java).setAction(ACTION_STOP)
            context.startService(intent)
        }

        fun toggleMute(context: Context) {
            val intent = Intent(context, WearVoiceService::class.java).setAction(ACTION_TOGGLE_MUTE)
            context.startService(intent)
        }

        fun confirmTool(context: Context, requestId: String, approved: Boolean) {
            val intent = Intent(context, WearVoiceService::class.java)
                .setAction(ACTION_CONFIRM_TOOL)
                .putExtra(EXTRA_REQUEST_ID, requestId)
                .putExtra(EXTRA_APPROVED, approved)
            context.startService(intent)
        }
    }
}
