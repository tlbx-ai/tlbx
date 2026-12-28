package ai.tlbx.app.wear

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import java.util.Locale

/**
 * Pixel Watch Meeting Audio Recorder UI.
 * Auto-starts recording when launched from the Watchface Rec button (1-tap record),
 * shows live MM:SS timer, Pause/Resume, Stop & Save (streams to Phone -> tlbx), and pending upload queue.
 */
internal class WearRecorderActivity : Activity() {
    private lateinit var ui: WearUi
    private lateinit var content: LinearLayout
    private var timerView: TextView? = null
    private var pendingAutoStart = false
    private val handler = Handler(Looper.getMainLooper())
    private val stateListener: (RecorderUiState) -> Unit = { render(it) }
    private val storeListener: () -> Unit = { render(WearMeetingRecorderService.currentState) }
    private val tickRunnable = object : Runnable {
        override fun run() {
            if (WearMeetingRecorderService.isRecording) {
                timerView?.text = formatDuration(WearMeetingRecorderService.currentElapsedMs())
                handler.postDelayed(this, 500L)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ui = WearUi(this)
        val (scroll, list) = ui.scrollContainer()
        content = list
        setContentView(scroll)

        if (intent?.getBooleanExtra(EXTRA_AUTO_START, false) == true && !WearMeetingRecorderService.isRecording) {
            ensureMicAndStart()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (intent.getBooleanExtra(EXTRA_AUTO_START, false) && !WearMeetingRecorderService.isRecording) {
            ensureMicAndStart()
        }
    }

    override fun onStart() {
        super.onStart()
        WearMeetingRecorderService.addListener(stateListener)
        WearRecordingStore.addListener(storeListener)
        render(WearMeetingRecorderService.currentState)
    }

    override fun onStop() {
        handler.removeCallbacks(tickRunnable)
        WearMeetingRecorderService.removeListener(stateListener)
        WearRecordingStore.removeListener(storeListener)
        super.onStop()
    }

    private fun ensureMicAndStart() {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            WearMeetingRecorderService.start(this)
        } else {
            pendingAutoStart = true
            requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), REQ_MIC)
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQ_MIC) {
            if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED && pendingAutoStart) {
                pendingAutoStart = false
                WearMeetingRecorderService.start(this)
            } else {
                pendingAutoStart = false
                Toast.makeText(this, R.string.voice_mic_required, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun render(state: RecorderUiState) {
        handler.removeCallbacks(tickRunnable)
        content.removeAllViews()
        timerView = null

        with(ui) {
            content.addItem(label("⏺ ${getString(R.string.rec_title)}", 13.5f, textPrimary, bold = true, maxLines = 1, center = true))

            val statusText = when {
                state.recording && state.paused -> getString(R.string.rec_status_paused)
                state.recording -> getString(R.string.rec_status_recording)
                else -> getString(R.string.rec_status_idle)
            }
            val statusColor = when {
                state.recording && state.paused -> amberColor
                state.recording -> 0xFFFF4D4F.toInt()
                else -> textSecondary
            }
            content.addItem(label(statusText, 11.5f, statusColor, bold = true, maxLines = 1, center = true), topDp = 4)

            val clock = label(formatDuration(WearMeetingRecorderService.currentElapsedMs()), 28f, textPrimary, bold = true, maxLines = 1, center = true)
            timerView = clock
            content.addItem(clock, topDp = 6)

            if (state.recording) {
                handler.postDelayed(tickRunnable, 500L)

                content.addItem(
                    pillButton("⏹ ${getString(R.string.rec_stop_save_btn)}", fill = 0xFF1F5D2B.toInt(), sizeSp = 12f, hPadDp = 10) {
                        WearMeetingRecorderService.stopAndSave(this@WearRecorderActivity)
                        Toast.makeText(this@WearRecorderActivity, R.string.rec_saved_syncing, Toast.LENGTH_SHORT).show()
                    },
                    topDp = 8,
                    sideInsetDp = 8,
                )

                val row = LinearLayout(this@WearRecorderActivity).apply {
                    orientation = LinearLayout.HORIZONTAL
                }
                row.addView(
                    pillButton(
                        if (state.paused) getString(R.string.rec_resume_btn) else getString(R.string.rec_pause_btn),
                        fill = elevatedColor,
                        textColor = textPrimary,
                        stroke = borderColor,
                        sizeSp = 11f,
                        hPadDp = 6,
                        minHeightDp = 34,
                    ) {
                        if (state.paused) WearMeetingRecorderService.resume(this@WearRecorderActivity)
                        else WearMeetingRecorderService.pause(this@WearRecorderActivity)
                    },
                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
                )
                row.addView(
                    pillButton(
                        getString(R.string.rec_discard_btn),
                        fill = dangerBgColor,
                        textColor = dangerColor,
                        sizeSp = 11f,
                        hPadDp = 6,
                        minHeightDp = 34,
                    ) {
                        WearMeetingRecorderService.discard(this@WearRecorderActivity)
                    },
                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(4) },
                )
                content.addItem(row, topDp = 8, sideInsetDp = 14)
            } else {
                content.addItem(
                    pillButton("⏺ ${getString(R.string.rec_start_btn)}", fill = 0xFFC92A2A.toInt(), sizeSp = 12f, hPadDp = 10) {
                        ensureMicAndStart()
                    },
                    topDp = 10,
                    sideInsetDp = 10,
                )
            }

            val pending = WearRecordingStore.listPending(this@WearRecorderActivity)
            if (pending.isNotEmpty()) {
                content.addItem(
                    card(0xFF1A1424.toInt(), 0xFF7C6AE6.toInt()).apply {
                        addItem(
                            label(
                                getString(R.string.rec_pending_fmt, pending.size),
                                11.5f,
                                0xFFC4B5FD.toInt(),
                                bold = true,
                                maxLines = 1,
                                center = true,
                            )
                        )
                        addItem(
                            pillButton(getString(R.string.rec_sync_btn), fill = elevatedColor, textColor = textPrimary, stroke = borderColor) {
                                WearRecordingStore.uploadPendingAsync(this@WearRecorderActivity) { ok ->
                                    Toast.makeText(
                                        this@WearRecorderActivity,
                                        if (ok) R.string.sent_to_phone else R.string.phone_unreachable,
                                        Toast.LENGTH_SHORT,
                                    ).show()
                                }
                            },
                            topDp = 6,
                        )
                    },
                    topDp = 10,
                )
            }
        }
    }

    private fun formatDuration(ms: Long): String {
        val totalSec = (ms / 1000L).coerceAtLeast(0L)
        val hours = totalSec / 3600L
        val mins = (totalSec % 3600L) / 60L
        val secs = totalSec % 60L
        return if (hours > 0L) {
            String.format(Locale.US, "%d:%02d:%02d", hours, mins, secs)
        } else {
            String.format(Locale.US, "%02d:%02d", mins, secs)
        }
    }

    companion object {
        const val EXTRA_AUTO_START = "auto_start"
        private const val REQ_MIC = 402
    }
}
