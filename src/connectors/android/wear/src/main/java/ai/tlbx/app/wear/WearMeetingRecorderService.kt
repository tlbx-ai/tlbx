package ai.tlbx.app.wear

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.MediaRecorder
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.CopyOnWriteArraySet

internal data class RecorderUiState(
    val recording: Boolean = false,
    val paused: Boolean = false,
    val startedAtMs: Long = 0L,
    val elapsedMs: Long = 0L,
)

/**
 * High-efficiency background meeting audio recorder for Pixel Watch.
 * Encodes hardware AAC-LC (.m4a, 24 kHz mono, 48 kbps -> ~360 KB/min, ~21 MB/hour)
 * in a foreground microphone service so recordings survive screen-off / Ambient mode.
 * Automatically rolls over at 55 minutes (~19.8 MB) so every file stays below OpenAI's 25 MB limit.
 */
internal class WearMeetingRecorderService : Service() {
    private var recorder: MediaRecorder? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var currentId: String = ""
    private var currentFile: File? = null
    private var segmentStartWallMs: Long = 0L
    private var activeSegmentStartElapsed: Long = 0L
    private var accumulatedElapsedMs: Long = 0L
    private val handler = Handler(Looper.getMainLooper())
    private val rolloverRunnable = Runnable { rolloverSegment() }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_START -> startRecording(intent.getBooleanExtra(EXTRA_FROM_TOGGLE, false))
            ACTION_PAUSE -> pauseRecording()
            ACTION_RESUME -> resumeRecording()
            ACTION_STOP_SAVE -> stopRecording(save = true)
            ACTION_DISCARD -> stopRecording(save = false)
        }
        return START_STICKY
    }

    override fun onDestroy() {
        if (recorder != null) {
            stopRecording(save = true)
        }
        super.onDestroy()
    }

    private fun startForegroundCompat(): Boolean {
        val nm = getSystemService(NotificationManager::class.java)
        if (nm.getNotificationChannel(NOTIF_CHANNEL) == null) {
            nm.createNotificationChannel(
                NotificationChannel(NOTIF_CHANNEL, getString(R.string.rec_notif_title), NotificationManager.IMPORTANCE_LOW)
            )
        }
        val tapIntent = PendingIntent.getActivity(
            this,
            601,
            Intent(this, WearRecorderActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val notif = Notification.Builder(this, NOTIF_CHANNEL)
            .setSmallIcon(R.drawable.ic_note_lines)
            .setContentTitle(getString(R.string.rec_notif_title))
            .setContentText(getString(R.string.rec_notif_text))
            .setContentIntent(tapIntent)
            .setOngoing(true)
            .build()
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
            } else {
                startForeground(NOTIF_ID, notif)
            }
            true
        } catch (_: Exception) {
            false
        }
    }

    private fun acquireWakeLock() {
        if (wakeLock?.isHeld == true) return
        val pm = getSystemService(PowerManager::class.java)
        wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "tlbx:wear-meeting-rec").apply {
            setReferenceCounted(false)
            acquire(2 * 60 * 60 * 1000L) // 2h safety cap
        }
    }

    private fun releaseWakeLock() {
        runCatching { if (wakeLock?.isHeld == true) wakeLock?.release() }
        wakeLock = null
    }

    private fun startRecording(fromWatchFaceToggle: Boolean = false) {
        if (recorder != null) return
        if (!startForegroundCompat()) {
            stopSelf()
            if (fromWatchFaceToggle) {
                WearRecorderToggleActivity.launchStart(applicationContext)
            }
            return
        }
        acquireWakeLock()
        if (!beginMediaRecorderSegment()) {
            releaseWakeLock()
            runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
            stopSelf()
            return
        }
        publishState(
            RecorderUiState(
                recording = true,
                paused = false,
                startedAtMs = segmentStartWallMs,
                elapsedMs = 0L,
            )
        )
        WearStateStore.requestComplicationUpdate(this, TlbxRecorderComplicationService::class.java)
    }

    @Suppress("DEPRECATION")
    private fun beginMediaRecorderSegment(): Boolean {
        val nowMs = System.currentTimeMillis()
        val stamp = SimpleDateFormat("yyyyMMdd_HHmmss_SSS", Locale.US).format(Date(nowMs))
        val id = "watch_$stamp"
        val outFile = File(WearRecordingStore.dir(this), "$id.m4a")

        val mr = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            MediaRecorder(this)
        } else {
            MediaRecorder()
        }
        return try {
            mr.setAudioSource(MediaRecorder.AudioSource.MIC)
            mr.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4)
            mr.setAudioEncoder(MediaRecorder.AudioEncoder.AAC)
            mr.setAudioChannels(1)
            mr.setAudioSamplingRate(24_000)
            mr.setAudioEncodingBitRate(48_000)
            mr.setOutputFile(outFile.absolutePath)
            mr.prepare()
            mr.start()

            recorder = mr
            currentId = id
            currentFile = outFile
            segmentStartWallMs = nowMs
            activeSegmentStartElapsed = SystemClock.elapsedRealtime()
            accumulatedElapsedMs = 0L
            handler.removeCallbacks(rolloverRunnable)
            handler.postDelayed(rolloverRunnable, MAX_SEGMENT_MS)
            true
        } catch (_: Exception) {
            runCatching { mr.release() }
            runCatching { outFile.delete() }
            false
        }
    }

    private fun rolloverSegment() {
        if (recorder == null) return
        val wasPaused = currentState.paused
        finalizeCurrentSegment(save = true)
        if (!wasPaused && beginMediaRecorderSegment()) {
            publishState(
                RecorderUiState(
                    recording = true,
                    paused = false,
                    startedAtMs = segmentStartWallMs,
                    elapsedMs = 0L,
                )
            )
            WearStateStore.requestComplicationUpdate(this, TlbxRecorderComplicationService::class.java)
        } else {
            finishService()
        }
    }

    private fun pauseRecording() {
        val mr = recorder ?: return
        if (currentState.paused) return
        runCatching {
            mr.pause()
            accumulatedElapsedMs += (SystemClock.elapsedRealtime() - activeSegmentStartElapsed).coerceAtLeast(0L)
            handler.removeCallbacks(rolloverRunnable)
            publishState(currentState.copy(paused = true, elapsedMs = accumulatedElapsedMs))
        }
    }

    private fun resumeRecording() {
        val mr = recorder ?: return
        if (!currentState.paused) return
        runCatching {
            mr.resume()
            activeSegmentStartElapsed = SystemClock.elapsedRealtime()
            val remaining = (MAX_SEGMENT_MS - accumulatedElapsedMs).coerceAtLeast(5_000L)
            handler.removeCallbacks(rolloverRunnable)
            handler.postDelayed(rolloverRunnable, remaining)
            publishState(currentState.copy(paused = false, elapsedMs = accumulatedElapsedMs))
        }
    }

    private fun finalizeCurrentSegment(save: Boolean) {
        handler.removeCallbacks(rolloverRunnable)
        val mr = recorder
        recorder = null
        val totalMs = if (currentState.paused) {
            accumulatedElapsedMs
        } else {
            accumulatedElapsedMs + (SystemClock.elapsedRealtime() - activeSegmentStartElapsed).coerceAtLeast(0L)
        }
        val durationSec = (totalMs / 1000L).toInt().coerceAtLeast(1)
        val id = currentId
        val file = currentFile
        currentId = ""
        currentFile = null

        var stoppedOk = false
        if (mr != null) {
            try {
                mr.stop()
                stoppedOk = true
            } catch (_: Exception) {
                stoppedOk = false
            } finally {
                runCatching { mr.release() }
            }
        }

        if (save && stoppedOk && file != null && file.isFile && file.length() > 0L) {
            WearRecordingStore.saveRecordingMeta(this, id, segmentStartWallMs, durationSec)
            WearRecordingStore.uploadPendingAsync(this)
        } else if (file != null) {
            runCatching { file.delete() }
        }
    }

    private fun stopRecording(save: Boolean) {
        finalizeCurrentSegment(save)
        finishService()
    }

    private fun finishService() {
        releaseWakeLock()
        publishState(RecorderUiState())
        WearStateStore.requestComplicationUpdate(this, TlbxRecorderComplicationService::class.java)
        runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
        stopSelf()
    }

    companion object {
        const val ACTION_START = "ai.tlbx.wear.REC_START"
        const val ACTION_PAUSE = "ai.tlbx.wear.REC_PAUSE"
        const val ACTION_RESUME = "ai.tlbx.wear.REC_RESUME"
        const val ACTION_STOP_SAVE = "ai.tlbx.wear.REC_STOP_SAVE"
        const val ACTION_DISCARD = "ai.tlbx.wear.REC_DISCARD"
        const val EXTRA_FROM_TOGGLE = "from_watch_face_toggle"

        private const val NOTIF_CHANNEL = "tlbx_wear_recorder"
        private const val NOTIF_ID = 702
        private const val MAX_SEGMENT_MS = 55L * 60L * 1000L // 55 min (~19.8 MB @ 48 kbps)

        private val mainHandler = Handler(Looper.getMainLooper())
        private val listeners = CopyOnWriteArraySet<(RecorderUiState) -> Unit>()
        @Volatile
        var currentState: RecorderUiState = RecorderUiState()
            private set

        @Volatile
        private var lastActiveStartElapsed: Long = 0L

        val isRecording: Boolean get() = currentState.recording
        val startedAtMs: Long get() = currentState.startedAtMs

        fun currentElapsedMs(): Long {
            val st = currentState
            if (!st.recording) return 0L
            if (st.paused) return st.elapsedMs
            val live = if (lastActiveStartElapsed > 0L) {
                (SystemClock.elapsedRealtime() - lastActiveStartElapsed).coerceAtLeast(0L)
            } else {
                0L
            }
            return st.elapsedMs + live
        }

        fun addListener(listener: (RecorderUiState) -> Unit) {
            listeners.add(listener)
        }

        fun removeListener(listener: (RecorderUiState) -> Unit) {
            listeners.remove(listener)
        }

        private fun publishState(next: RecorderUiState) {
            lastActiveStartElapsed = if (next.recording && !next.paused) SystemClock.elapsedRealtime() else 0L
            currentState = next
            mainHandler.post {
                for (l in listeners) l(next)
            }
        }

        fun start(context: Context, fromWatchFaceToggle: Boolean = false) {
            val intent = Intent(context, WearMeetingRecorderService::class.java)
                .setAction(ACTION_START)
                .putExtra(EXTRA_FROM_TOGGLE, fromWatchFaceToggle)
            context.startForegroundService(intent)
        }

        fun pause(context: Context) {
            context.startService(Intent(context, WearMeetingRecorderService::class.java).setAction(ACTION_PAUSE))
        }

        fun resume(context: Context) {
            context.startService(Intent(context, WearMeetingRecorderService::class.java).setAction(ACTION_RESUME))
        }

        fun stopAndSave(context: Context) {
            context.startService(Intent(context, WearMeetingRecorderService::class.java).setAction(ACTION_STOP_SAVE))
        }

        fun discard(context: Context) {
            context.startService(Intent(context, WearMeetingRecorderService::class.java).setAction(ACTION_DISCARD))
        }
    }
}
