package ai.tlbx.app.wear

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Bundle
import android.view.Gravity
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Toast

/**
 * Interactive UI for a live full-duplex tlbx Voice Session on Pixel Watch.
 * Displays live status, rolling transcript, tool confirmations, Mute, and End controls.
 */
internal class WearVoiceSessionActivity : Activity() {
    private lateinit var ui: WearUi
    private lateinit var scroll: ScrollView
    private lateinit var content: LinearLayout
    private lateinit var controls: LinearLayout
    private var pendingAutoStart = false
    private val listener: (VoiceUiState) -> Unit = { render(it) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ui = WearUi(this)
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(ui.bgColor)
        }
        scroll = ScrollView(this).apply {
            isFillViewport = true
            isVerticalScrollBarEnabled = false
        }
        val side = ui.roundSideInsetPx()
        content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(side, ui.dp(30), side, ui.dp(10))
        }
        scroll.addView(content, MATCH_PARENT, WRAP_CONTENT)
        root.addView(scroll, LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f))

        controls = ui.bottomActionBar()
        root.addView(controls, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        setContentView(root)

        if (intent?.getBooleanExtra(EXTRA_AUTO_START, false) == true && !WearVoiceService.isRunning) {
            ensureMicAndStart()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (intent.getBooleanExtra(EXTRA_AUTO_START, false) && !WearVoiceService.isRunning) {
            ensureMicAndStart()
        }
    }

    override fun onStart() {
        super.onStart()
        WearVoiceService.addListener(listener)
        render(WearVoiceService.currentState)
    }

    override fun onStop() {
        WearVoiceService.removeListener(listener)
        super.onStop()
    }

    private fun ensureMicAndStart() {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            WearVoiceService.start(this)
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
                WearVoiceService.start(this)
            } else {
                pendingAutoStart = false
                Toast.makeText(this, R.string.voice_mic_required, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun render(state: VoiceUiState) {
        content.removeAllViews()
        controls.removeAllViews()
        with(ui) {
            val statusColor = when {
                state.active && state.muted -> amberColor
                state.active -> onlineColor
                else -> textSecondary
            }
            content.addItem(label("🎙 ${getString(R.string.voice_title)}", 14f, textPrimary, bold = true, maxLines = 1, center = true))
            val statusText = when {
                state.active && state.muted -> getString(R.string.voice_muted)
                state.status.isNotBlank() -> state.status
                state.active -> getString(R.string.voice_listening)
                else -> getString(R.string.voice_btn_idle)
            }
            content.addItem(label(statusText, 11.5f, statusColor, bold = true, maxLines = 2, center = true), topDp = 3)

            // Interactive tool confirmation prompt on wrist
            state.pendingConfirm?.let { confirm ->
                content.addItem(
                    card(amberBgColor, amberColor).apply {
                        addItem(label("⚠ ${confirm.tool}", 12f, amberColor, bold = true, maxLines = 1))
                        addItem(label(confirm.summary, 11.5f, textPrimary, maxLines = 3), topDp = 2)
                        val row = LinearLayout(this@WearVoiceSessionActivity).apply {
                            orientation = LinearLayout.HORIZONTAL
                        }
                        row.addView(
                            pillButton(getString(R.string.approve_btn), fill = 0xFF1F5D2B.toInt()) {
                                WearVoiceService.confirmTool(this@WearVoiceSessionActivity, confirm.requestId, true)
                            },
                            LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
                        )
                        row.addView(
                            pillButton(getString(R.string.deny_btn), fill = dangerBgColor, textColor = dangerColor) {
                                WearVoiceService.confirmTool(this@WearVoiceSessionActivity, confirm.requestId, false)
                            },
                            LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(4) },
                        )
                        addItem(row, topDp = 6)
                    },
                    topDp = 8,
                )
            }

            // Rolling live transcript
            for (line in state.lines) {
                val isUser = line.role == "user"
                val bubble = card(
                    if (isUser) 0xFF0E2038.toInt() else surfaceColor,
                    if (isUser) 0xFF2F6DB5.toInt() else borderColor,
                ).apply {
                    setPadding(dp(10), dp(6), dp(10), dp(6))
                    addItem(label(if (isUser) getString(R.string.session_you_label) else "tlbx", 9.5f, if (isUser) actionColor else textSecondary, bold = true, maxLines = 1))
                    addItem(label(line.text, 11.5f, textPrimary, maxLines = 8), topDp = 2)
                }
                content.addItem(bubble, topDp = 6)
            }
            if (state.lines.isNotEmpty()) {
                scroll.post { scroll.fullScroll(ScrollView.FOCUS_DOWN) }
            }

            // Bottom controls (round-safe inset bar, single-line labels)
            if (state.active) {
                controls.addView(
                    pillButton(
                        if (state.muted) getString(R.string.voice_unmute_btn) else getString(R.string.voice_mute_btn),
                        fill = if (state.muted) amberBgColor else elevatedColor,
                        textColor = if (state.muted) amberColor else textPrimary,
                        stroke = if (state.muted) amberColor else borderColor,
                        sizeSp = 11f,
                        hPadDp = 6,
                        minHeightDp = 34,
                    ) {
                        WearVoiceService.toggleMute(this@WearVoiceSessionActivity)
                    },
                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
                )
                controls.addView(
                    pillButton(
                        getString(R.string.voice_end_btn),
                        fill = dangerBgColor,
                        textColor = dangerColor,
                        stroke = 0xFFFF4D4F.toInt(),
                        sizeSp = 11f,
                        hPadDp = 6,
                        minHeightDp = 34,
                    ) {
                        WearVoiceService.stop(this@WearVoiceSessionActivity)
                        finish()
                    },
                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(4) },
                )
            } else {
                controls.addView(
                    pillButton(
                        "🎙 ${getString(R.string.voice_start_btn)}",
                        fill = accentColor,
                        sizeSp = 12f,
                        hPadDp = 10,
                        minHeightDp = 36,
                    ) {
                        ensureMicAndStart()
                    },
                    LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT),
                )
            }
        }
    }

    companion object {
        const val EXTRA_AUTO_START = "auto_start"
        private const val REQ_MIC = 401
    }
}
