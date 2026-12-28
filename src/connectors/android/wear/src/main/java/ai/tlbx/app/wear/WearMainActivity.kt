package ai.tlbx.app.wear

import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.view.Gravity
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.LinearLayout
import android.widget.Toast

/**
 * Primary Pixel Watch tlbx app:
 * - Host status + consistent {total} {active} {idle} counts
 * - Quick actions: Live Voice Session, Meeting Recorder, Sync
 * - Conditional pending approvals banner (hidden when 0)
 * - Real live sessions list -> tap any session to inspect messages & speak prompts
 */
internal class WearMainActivity : Activity() {
    private lateinit var ui: WearUi
    private lateinit var content: LinearLayout
    private val listener: (WearState) -> Unit = { render(it) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ui = WearUi(this)
        val (scroll, list) = ui.scrollContainer()
        content = list
        setContentView(scroll)

        val focusId = intent?.getStringExtra(EXTRA_FOCUS_SESSION).orEmpty()
        if (focusId.isNotBlank()) {
            openSessionDetail(focusId)
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        val focusId = intent.getStringExtra(EXTRA_FOCUS_SESSION).orEmpty()
        if (focusId.isNotBlank()) {
            openSessionDetail(focusId)
        } else {
            render(WearStateStore.load(this))
        }
    }

    override fun onStart() {
        super.onStart()
        WearStateStore.addListener(listener)
        render(WearStateStore.load(this))
        WearPhoneClient.requestRefresh(this)
        WearRecordingStore.uploadPendingAsync(this)
    }

    override fun onStop() {
        WearStateStore.removeListener(listener)
        super.onStop()
    }

    private fun openSessionDetail(sessionId: String) {
        startActivity(
            Intent(this, WearSessionDetailActivity::class.java).apply {
                putExtra(WearSessionDetailActivity.EXTRA_SESSION_ID, sessionId)
            }
        )
    }

    private fun render(state: WearState) {
        content.removeAllViews()
        with(ui) {
            val statusDot = if (state.connected) "●" else "○"
            content.addItem(
                label(
                    "$statusDot ${state.hostName}",
                    12.5f,
                    if (state.connected) onlineColor else textSecondary,
                    bold = true,
                    maxLines = 1,
                    center = true,
                )
            )

            // Compact {total} {active green} {idle red} metrics row
            val metricsRow = LinearLayout(this@WearMainActivity).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER
            }
            fun metricBox(value: String, title: String, color: Int): LinearLayout =
                card().apply {
                    gravity = Gravity.CENTER_HORIZONTAL
                    setPadding(dp(6), dp(5), dp(6), dp(5))
                    addItem(label(value, 16f, color, bold = true, maxLines = 1, center = true))
                    addItem(label(title, 9.5f, textSecondary, maxLines = 1, center = true))
                }
            metricsRow.addView(
                metricBox("${state.totalSessions}", getString(R.string.metric_total), textPrimary),
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(3) },
            )
            metricsRow.addView(
                metricBox("${state.activeSessions}", getString(R.string.metric_active), onlineColor),
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(2); marginEnd = dp(2) },
            )
            metricsRow.addView(
                metricBox("${state.inactiveSessions}", getString(R.string.metric_ready), dangerColor),
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(3) },
            )
            content.addItem(metricsRow, topDp = 6, sideInsetDp = 6)

            // Quick action row: Voice Session | Audio Record | Sync
            val quickRow = LinearLayout(this@WearMainActivity).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER
            }
            val voiceLive = WearVoiceService.isRunning
            val recActive = WearMeetingRecorderService.isRecording
            quickRow.addView(
                pillButton(
                    if (voiceLive) "Live" else getString(R.string.voice_btn_idle),
                    fill = if (voiceLive) 0xFF0E2A1A.toInt() else 0xFF0E1D33.toInt(),
                    textColor = if (voiceLive) onlineColor else actionColor,
                    stroke = if (voiceLive) onlineColor else accentColor,
                    sizeSp = 11.5f,
                    hPadDp = 8,
                ) {
                    startActivity(
                        Intent(this@WearMainActivity, WearVoiceSessionActivity::class.java).apply {
                            if (!voiceLive) putExtra(WearVoiceSessionActivity.EXTRA_AUTO_START, true)
                        }
                    )
                },
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
            )
            quickRow.addView(
                pillButton(
                    if (recActive) "⏹ REC" else "⏺ Rec",
                    fill = if (recActive) 0xFF3A0F14.toInt() else 0xFF241115.toInt(),
                    textColor = dangerColor,
                    stroke = if (recActive) 0xFFFF4D4F.toInt() else 0xFFA63A42.toInt(),
                    sizeSp = 11.5f,
                    hPadDp = 8,
                ) {
                    startActivity(
                        Intent(this@WearMainActivity, WearRecorderActivity::class.java).apply {
                            if (!recActive) putExtra(WearRecorderActivity.EXTRA_AUTO_START, true)
                        }
                    )
                },
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(2); marginEnd = dp(2) },
            )
            quickRow.addView(
                iconCircleButton("↻", fill = elevatedColor, textColor = textPrimary, stroke = borderColor, sizeDp = 36) {
                    WearPhoneClient.requestRefresh(this@WearMainActivity) { ok ->
                        runOnUiThread {
                            Toast.makeText(
                                this@WearMainActivity,
                                if (ok) R.string.sync_requested else R.string.phone_unreachable,
                                Toast.LENGTH_SHORT,
                            ).show()
                        }
                    }
                },
                LinearLayout.LayoutParams(dp(36), dp(36)).apply { marginStart = dp(4) },
            )
            content.addItem(quickRow, topDp = 8)

            // Pending approvals banner (only shown when > 0)
            if (state.approvals.isNotEmpty()) {
                val first = state.approvals.first()
                content.addItem(
                    card(amberBgColor, amberColor).apply {
                        addItem(
                            label(
                                "⚠ ${getString(R.string.approvals_count_fmt, state.approvals.size)}",
                                12f,
                                amberColor,
                                bold = true,
                                maxLines = 1,
                            )
                        )
                        addItem(
                            label(
                                "${first.label}: ${first.purpose.ifBlank { first.command }}",
                                11.5f,
                                textPrimary,
                                maxLines = 2,
                            ),
                            topDp = 3,
                        )
                        setOnClickListener {
                            startActivity(Intent(this@WearMainActivity, WearApprovalsActivity::class.java))
                        }
                    },
                    topDp = 8,
                )
            }

            // Pending watch recordings chip (only when unsynced files exist)
            val pendingRecs = WearRecordingStore.pendingCount(this@WearMainActivity)
            if (pendingRecs > 0) {
                content.addItem(
                    card(0xFF1A1424.toInt(), 0xFF7C6AE6.toInt()).apply {
                        addItem(
                            label(
                                "⏺ ${getString(R.string.rec_pending_fmt, pendingRecs)}",
                                11.5f,
                                0xFFC4B5FD.toInt(),
                                bold = true,
                                maxLines = 1,
                            )
                        )
                        setOnClickListener {
                            startActivity(Intent(this@WearMainActivity, WearRecorderActivity::class.java))
                        }
                    },
                    topDp = 6,
                )
            }

            // Real live sessions list
            if (state.sessions.isNotEmpty()) {
                content.addItem(
                    label(getString(R.string.sessions_heading), 11f, textSecondary, bold = true, maxLines = 1),
                    topDp = 10,
                )
                for (session in state.sessions) {
                    val dotColor = when {
                        session.needsAttention -> amberColor
                        session.active -> onlineColor
                        else -> dangerColor
                    }
                    val stateLabel = when {
                        session.needsAttention -> getString(R.string.action_needs_input)
                        session.active -> getString(R.string.action_working)
                        else -> getString(R.string.action_ready)
                    }
                    val metaText = buildString {
                        append("● ")
                        append(stateLabel)
                        if (session.profile.isNotBlank()) {
                            append(" · ")
                            append(session.profile)
                        }
                    }
                    val sessionCard = card(surfaceColor, if (session.needsAttention) amberColor else borderColor).apply {
                        addItem(label(metaText, 10.5f, dotColor, bold = true, maxLines = 1))
                        addItem(label(session.topic, 12.5f, textPrimary, bold = true, maxLines = 2), topDp = 2)
                        if (session.isAcp && session.output.isNotBlank()) {
                            addItem(label(session.output, 11f, textSecondary, maxLines = 2), topDp = 3)
                        }
                        setOnClickListener { openSessionDetail(session.id) }
                    }
                    content.addItem(sessionCard, topDp = 6)
                }
            } else {
                content.addItem(
                    card().apply {
                        addItem(label(getString(R.string.open_phone_hint), 11.5f, textSecondary, maxLines = 3, center = true))
                    },
                    topDp = 10,
                )
            }

            // Footer: open on phone (extra horizontal inset to stay clear of the round bottom bezel)
            content.addItem(
                pillButton(getString(R.string.open_on_phone), fill = elevatedColor, textColor = textSecondary, stroke = borderColor) {
                    WearPhoneClient.openOnPhone(this@WearMainActivity) { ok ->
                        runOnUiThread {
                            Toast.makeText(
                                this@WearMainActivity,
                                if (ok) R.string.opening_on_phone else R.string.phone_unreachable,
                                Toast.LENGTH_SHORT,
                            ).show()
                        }
                    }
                },
                topDp = 10,
                sideInsetDp = 14,
            )
        }
    }

    companion object {
        const val EXTRA_FOCUS_SESSION = "focus_session_id"
    }
}
