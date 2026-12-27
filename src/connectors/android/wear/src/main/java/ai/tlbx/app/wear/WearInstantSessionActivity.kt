package ai.tlbx.app.wear

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.speech.RecognizerIntent
import android.view.Gravity
import android.widget.LinearLayout
import android.widget.Toast

/**
 * Instant Session launcher triggered from the watchface Magic Star ("New") button.
 * Immediately opens Wear OS speech recognition; once the user speaks a prompt,
 * dispatches it to the paired phone to launch a new ACP agent session in the
 * configured Default Agent Start Directory with that spoken prompt.
 */
internal class WearInstantSessionActivity : Activity() {
    private val handler = Handler(Looper.getMainLooper())
    private var speechLaunched = false
    private var awaitingResult = false
    private var finished = false

    private val resultListener: (InstantSessionResult) -> Unit = { res ->
        if (awaitingResult && !finished) {
            awaitingResult = false
            handler.removeCallbacks(timeoutRunnable)
            if (res.ok && res.sessionId.isNotBlank()) {
                vibrateConfirm()
                Toast.makeText(this, R.string.instant_session_started, Toast.LENGTH_SHORT).show()
                startActivity(
                    Intent(this, WearSessionDetailActivity::class.java)
                        .putExtra(WearSessionDetailActivity.EXTRA_SESSION_ID, res.sessionId)
                )
            } else {
                val msg = res.error.ifBlank { getString(R.string.instant_session_failed) }
                Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
            }
            closeSelf()
        }
    }

    private val timeoutRunnable = Runnable {
        if (awaitingResult && !finished) {
            awaitingResult = false
            Toast.makeText(this, R.string.instant_session_dispatched, Toast.LENGTH_SHORT).show()
            closeSelf()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val ui = WearUi(this)
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setBackgroundColor(ui.bgColor)
            setPadding(ui.dp(20), ui.dp(20), ui.dp(20), ui.dp(20))
            addView(ui.label("✦", 28f, ui.actionColor, bold = true, maxLines = 1, center = true))
            addView(
                ui.label(getString(R.string.instant_session_starting), 12f, ui.textSecondary, maxLines = 2, center = true),
                LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                ).apply { topMargin = ui.dp(8) },
            )
        }
        setContentView(root)
    }

    override fun onStart() {
        super.onStart()
        WearStateStore.addInstantSessionListener(resultListener)
        if (!speechLaunched) {
            speechLaunched = true
            launchSpeechRecognizer()
        }
    }

    override fun onStop() {
        WearStateStore.removeInstantSessionListener(resultListener)
        super.onStop()
    }

    override fun onDestroy() {
        finished = true
        handler.removeCallbacks(timeoutRunnable)
        super.onDestroy()
    }

    @Suppress("DEPRECATION")
    private fun launchSpeechRecognizer() {
        val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_PROMPT, getString(R.string.instant_session_speak_prompt))
        }
        try {
            startActivityForResult(intent, REQ_SPEECH)
        } catch (_: ActivityNotFoundException) {
            Toast.makeText(this, R.string.speech_unavailable, Toast.LENGTH_SHORT).show()
            closeSelf()
        }
    }

    @Suppress("DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQ_SPEECH) return
        if (resultCode != RESULT_OK) {
            closeSelf()
            return
        }
        val spoken = data?.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)
            ?.firstOrNull()?.trim().orEmpty()
        if (spoken.isBlank()) {
            closeSelf()
            return
        }

        awaitingResult = true
        vibrateConfirm()
        WearPhoneClient.createInstantSession(this, spoken) { ok ->
            runOnUiThread {
                if (!ok) {
                    awaitingResult = false
                    Toast.makeText(this, R.string.phone_unreachable, Toast.LENGTH_SHORT).show()
                    closeSelf()
                } else {
                    handler.postDelayed(timeoutRunnable, 12_000L)
                }
            }
        }
    }

    private fun closeSelf() {
        finished = true
        finish()
    }

    private fun vibrateConfirm() {
        try {
            val vibrator: Vibrator? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                getSystemService(VibratorManager::class.java)?.defaultVibrator
            } else {
                @Suppress("DEPRECATION")
                getSystemService(Vibrator::class.java)
            }
            if (vibrator != null && vibrator.hasVibrator()) {
                vibrator.vibrate(VibrationEffect.createOneShot(32L, VibrationEffect.DEFAULT_AMPLITUDE))
            }
        } catch (_: Throwable) {
            // ignore haptics failure
        }
    }

    companion object {
        private const val REQ_SPEECH = 402
    }
}
