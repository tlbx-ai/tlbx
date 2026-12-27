package ai.tlbx.app.wear

import android.Manifest
import android.app.Activity
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.widget.Toast

/**
 * Direct 1-tap toggle invoked from the Watch Face neutral notepad complication.
 * - Off -> On: starts background recording immediately without leaving the watch face.
 * - On -> Off: stops recording, persists locally, queues background upload to tlbx,
 *   and immediately resets the icon so the next recording can start right away.
 */
internal class WearRecorderToggleReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action != ACTION_TOGGLE) return
        val app = context.applicationContext
        if (WearMeetingRecorderService.isRecording) {
            WearMeetingRecorderService.stopAndSave(app)
            vibrateToggleFeedback(app, started = false)
            return
        }

        val hasMic = app.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        if (!hasMic) {
            WearRecorderToggleActivity.launchStart(app)
            return
        }

        val startedDirect = runCatching {
            WearMeetingRecorderService.start(app, fromWatchFaceToggle = true)
            true
        }.getOrDefault(false)

        if (startedDirect) {
            vibrateToggleFeedback(app, started = true)
        } else {
            WearRecorderToggleActivity.launchStart(app)
        }
    }

    companion object {
        const val ACTION_TOGGLE = "ai.tlbx.wear.ACTION_TOGGLE_RECORDING"
    }
}

/**
 * Translucent, zero-animation fallback trampoline used only when RECORD_AUDIO permission
 * still needs to be granted or when Wear OS requires foreground Activity context for
 * starting a microphone foreground service. Finishes immediately so the watch face stays visible.
 */
internal class WearRecorderToggleActivity : Activity() {
    private var handled = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        suppressTransitions()
    }

    override fun onResume() {
        super.onResume()
        if (handled) return
        handled = true
        if (WearMeetingRecorderService.isRecording) {
            WearMeetingRecorderService.stopAndSave(applicationContext)
            vibrateToggleFeedback(applicationContext, started = false)
            finishNoAnim()
            return
        }

        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            WearMeetingRecorderService.start(applicationContext, fromWatchFaceToggle = false)
            vibrateToggleFeedback(applicationContext, started = true)
            finishNoAnim()
        } else {
            requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), REQ_MIC)
        }
    }

    override fun onRequestPermissionsResult(
        requestCode: Int,
        permissions: Array<out String>,
        grantResults: IntArray,
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQ_MIC) {
            if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) {
                WearMeetingRecorderService.start(applicationContext, fromWatchFaceToggle = false)
                vibrateToggleFeedback(applicationContext, started = true)
            } else {
                Toast.makeText(this, R.string.voice_mic_required, Toast.LENGTH_SHORT).show()
            }
        }
        finishNoAnim()
    }

    private fun finishNoAnim() {
        finish()
        suppressTransitions()
    }

    @Suppress("DEPRECATION")
    private fun suppressTransitions() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            overrideActivityTransition(OVERRIDE_TRANSITION_OPEN, 0, 0)
            overrideActivityTransition(OVERRIDE_TRANSITION_CLOSE, 0, 0)
        } else {
            overridePendingTransition(0, 0)
        }
    }

    companion object {
        private const val REQ_MIC = 411

        fun launchStart(context: Context) {
            val intent = Intent(context, WearRecorderToggleActivity::class.java).apply {
                addFlags(
                    Intent.FLAG_ACTIVITY_NEW_TASK or
                        Intent.FLAG_ACTIVITY_NO_ANIMATION or
                        Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS
                )
            }
            try {
                context.startActivity(intent)
            } catch (_: Throwable) {
                // ignore activity launch failure
            }
        }
    }
}

private fun vibrateToggleFeedback(context: Context, started: Boolean) {
    try {
        val vibrator: Vibrator? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            context.getSystemService(VibratorManager::class.java)?.defaultVibrator
        } else {
            @Suppress("DEPRECATION")
            context.getSystemService(Vibrator::class.java)
        }
        if (vibrator == null || !vibrator.hasVibrator()) return
        val effect = if (started) {
            VibrationEffect.createOneShot(35L, VibrationEffect.DEFAULT_AMPLITUDE)
        } else {
            VibrationEffect.createWaveform(longArrayOf(0L, 28L, 55L, 28L), -1)
        }
        vibrator.vibrate(effect)
    } catch (_: Throwable) {
        // ignore haptics failure
    }
}
