package ai.tlbx.app.wear

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.graphics.Typeface
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.speech.RecognizerIntent
import android.view.Gravity
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Toast

/**
 * Real tlbx Session viewer on Wear OS:
 * - Fetches live recent ACP chat history or Terminal tail on demand from Phone
 * - Displays actual conversation turns / terminal output in a scrollable feed
 * - Replaces the text prompt box with a prominent Voice Button (speak directly into this session)
 */
internal class WearSessionDetailActivity : Activity() {
    private lateinit var ui: WearUi
    private lateinit var scroll: ScrollView
    private lateinit var feed: LinearLayout
    private lateinit var bottomBar: LinearLayout
    private var sessionId: String = ""
    private var lastSnapshotAt: Long = 0L
    private val handler = Handler(Looper.getMainLooper())

    private val stateListener: (WearState) -> Unit = { render() }
    private val historyListener: (SessionHistorySnapshot) -> Unit = { snap ->
        if (snap.sessionId == sessionId) {
            val shouldScrollBottom = snap.updatedAt > lastSnapshotAt
            lastSnapshotAt = snap.updatedAt
            render()
            if (shouldScrollBottom) {
                scroll.post { scroll.fullScroll(ScrollView.FOCUS_DOWN) }
            }
        }
    }
    private val pollRunnable = object : Runnable {
        override fun run() {
            if (sessionId.isNotBlank()) {
                WearPhoneClient.requestSessionHistory(this@WearSessionDetailActivity, sessionId)
            }
            handler.postDelayed(this, 4000L)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        sessionId = intent?.getStringExtra(EXTRA_SESSION_ID).orEmpty()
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
        feed = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(side, ui.dp(30), side, ui.dp(10))
        }
        scroll.addView(feed, MATCH_PARENT, WRAP_CONTENT)
        root.addView(scroll, LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f))

        bottomBar = ui.bottomActionBar()
        root.addView(bottomBar, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        setContentView(root)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        val nextId = intent.getStringExtra(EXTRA_SESSION_ID).orEmpty()
        if (nextId.isNotBlank()) {
            sessionId = nextId
            lastSnapshotAt = 0L
            WearPhoneClient.requestSessionHistory(this, sessionId)
            render()
        }
    }

    override fun onStart() {
        super.onStart()
        WearStateStore.addListener(stateListener)
        WearStateStore.addHistoryListener(historyListener)
        render()
        if (sessionId.isNotBlank()) {
            WearPhoneClient.requestSessionHistory(this, sessionId)
            handler.postDelayed(pollRunnable, 4000L)
        }
    }

    override fun onStop() {
        handler.removeCallbacks(pollRunnable)
        WearStateStore.removeListener(stateListener)
        WearStateStore.removeHistoryListener(historyListener)
        super.onStop()
    }

    private fun render() {
        val state = WearStateStore.load(this)
        val session = state.sessions.firstOrNull { it.id == sessionId }
        val snap = WearStateStore.getSessionHistory(sessionId)
        val isActive = snap?.active ?: session?.active ?: false
        val isAcp = snap?.isAcp ?: session?.isAcp ?: true

        feed.removeAllViews()
        with(ui) {
            val title = session?.topic ?: sessionId.ifBlank { "Session" }
            val statusColor = when {
                session?.needsAttention == true -> amberColor
                isActive -> onlineColor
                else -> dangerColor
            }
            val statusLabel = buildString {
                append("● ")
                append(if (isActive) getString(R.string.action_working) else getString(R.string.action_ready))
                val prof = session?.profile.orEmpty()
                if (prof.isNotBlank()) append(" · $prof")
            }

            feed.addItem(label(statusLabel, 10.5f, statusColor, bold = true, maxLines = 1, center = true))
            feed.addItem(label(title, 12.5f, textPrimary, bold = true, maxLines = 2, center = true), topDp = 2)

            if (snap == null) {
                feed.addItem(
                    card().apply {
                        addItem(label(getString(R.string.session_loading), 11.5f, textSecondary, maxLines = 2, center = true))
                    },
                    topDp = 10,
                )
            } else if (snap.items.isEmpty()) {
                feed.addItem(
                    card().apply {
                        addItem(label(getString(R.string.session_empty), 11.5f, textSecondary, maxLines = 2, center = true))
                    },
                    topDp = 10,
                )
            } else {
                for (entry in snap.items) {
                    val isUser = entry.role == "user"
                    val isTerminal = entry.role == "terminal"
                    val bg = when {
                        isUser -> 0xFF0E2038.toInt()
                        isTerminal -> 0xFF0B0E14.toInt()
                        else -> surfaceColor
                    }
                    val stroke = when {
                        isUser -> 0xFF2F6DB5.toInt()
                        else -> borderColor
                    }
                    val roleLabel = when {
                        isUser -> getString(R.string.session_you_label)
                        isTerminal -> getString(R.string.session_terminal_label)
                        else -> getString(R.string.session_agent_label)
                    }
                    val roleColor = if (isUser) actionColor else textSecondary
                    val msgCard = card(bg, stroke).apply {
                        setPadding(dp(10), dp(7), dp(10), dp(7))
                        addItem(label(roleLabel, 9.5f, roleColor, bold = true, maxLines = 1))
                        val body = label(
                            entry.text,
                            if (isTerminal) 10.5f else 11.5f,
                            textPrimary,
                            maxLines = 14,
                        ).apply {
                            if (isTerminal) typeface = Typeface.MONOSPACE
                        }
                        addItem(body, topDp = 2)
                    }
                    feed.addItem(msgCard, topDp = 6)
                }
            }

            // Bottom pinned Voice Prompt Bar (round-safe inset so buttons stay strictly inside the circle)
            bottomBar.removeAllViews()
            bottomBar.addView(
                pillButton(
                    if (isActive) "🎙" else "🎙 ${getString(R.string.prompt_short)}",
                    fill = accentColor,
                    sizeSp = 11.5f,
                    hPadDp = 8,
                    minHeightDp = 34,
                ) {
                    startVoicePrompt()
                },
                LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
            )
            if (isActive) {
                bottomBar.addView(
                    iconCircleButton("■", fill = dangerBgColor, textColor = dangerColor, stroke = 0xFFFF4D4F.toInt(), sizeDp = 34) {
                        WearPhoneClient.sendInterrupt(this@WearSessionDetailActivity, sessionId, isAcp) { ok ->
                            runOnUiThread {
                                Toast.makeText(
                                    this@WearSessionDetailActivity,
                                    if (ok) R.string.session_stop_sent else R.string.phone_unreachable,
                                    Toast.LENGTH_SHORT,
                                ).show()
                            }
                        }
                    },
                    LinearLayout.LayoutParams(dp(34), dp(34)).apply { marginStart = dp(2); marginEnd = dp(2) },
                )
            }
            bottomBar.addView(
                iconCircleButton("↻", fill = elevatedColor, textColor = textPrimary, stroke = borderColor, sizeDp = 34) {
                    WearPhoneClient.requestSessionHistory(this@WearSessionDetailActivity, sessionId)
                },
                LinearLayout.LayoutParams(dp(34), dp(34)).apply { marginStart = dp(2) },
            )
        }
    }

    @Suppress("DEPRECATION")
    private fun startVoicePrompt() {
        val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_PROMPT, getString(R.string.dictate_prompt))
        }
        try {
            startActivityForResult(intent, REQ_SPEECH)
        } catch (_: ActivityNotFoundException) {
            Toast.makeText(this, R.string.speech_unavailable, Toast.LENGTH_SHORT).show()
        }
    }

    @Suppress("DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQ_SPEECH && resultCode == RESULT_OK) {
            val spoken = data?.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)
                ?.firstOrNull()?.trim().orEmpty()
            if (spoken.isNotBlank() && sessionId.isNotBlank()) {
                WearPhoneClient.sendPrompt(this, sessionId, spoken) { ok ->
                    runOnUiThread {
                        Toast.makeText(
                            this,
                            if (ok) R.string.prompt_sent else R.string.phone_unreachable,
                            Toast.LENGTH_SHORT,
                        ).show()
                        if (ok) {
                            handler.postDelayed({
                                WearPhoneClient.requestSessionHistory(this, sessionId)
                            }, 1200L)
                        }
                    }
                }
            }
        }
    }

    companion object {
        const val EXTRA_SESSION_ID = "session_id"
        private const val REQ_SPEECH = 301
    }
}
