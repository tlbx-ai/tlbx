package ai.tlbx.app

import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import com.google.android.gms.wearable.PutDataMapRequest
import com.google.android.gms.wearable.Wearable
import org.json.JSONArray
import org.json.JSONObject
import java.lang.ref.WeakReference
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Bridges live tlbx workspace state from the phone WebView (foreground MainActivity OR
 * on-demand headless WearHeadlessBridgeService) to a paired Wear OS watch over the
 * Wearable Data Layer, and dispatches incoming watch commands back into LinkBridge.
 */
internal object WearBridge {
    const val PATH_STATE = "/tlbx/state"
    const val PATH_VOICE_CHANNEL = "/tlbx/voice/audio"
    const val PATH_RECORDING_PREFIX = "/tlbx/recording/"
    const val PATH_RES_SESSION_HISTORY = "/tlbx/res/session_history"
    const val PATH_RES_INSTANT_SESSION = "/tlbx/res/instant_session"
    const val PATH_ACK_RECORDING = "/tlbx/ack/recording"
    const val PATH_CMD_REFRESH = "/tlbx/cmd/refresh"
    const val PATH_CMD_APPROVAL = "/tlbx/cmd/approval"
    const val PATH_CMD_SEND_PROMPT = "/tlbx/cmd/send_prompt"
    const val PATH_CMD_INSTANT_SESSION = "/tlbx/cmd/instant_session"
    const val PATH_CMD_CTRL_C = "/tlbx/cmd/ctrl_c"
    const val PATH_CMD_INTERRUPT = "/tlbx/cmd/interrupt"
    const val PATH_CMD_SESSION_HISTORY = "/tlbx/cmd/session_history"
    const val PATH_CMD_OPEN_PHONE = "/tlbx/cmd/open_phone"
    const val EXTRA_WATCH_CMD = "watch_cmd"
    const val EXTRA_WATCH_PAYLOAD = "watch_payload"
    private const val PREFS = "tlbx_watch_sync"
    private const val KEY_LAST_JSON = "last_state_json"

    private val mainHandler = Handler(Looper.getMainLooper())
    private val workspaceWaiters = CopyOnWriteArrayList<CountDownLatch>()
    private val pendingCommands = ConcurrentLinkedQueue<Pair<String, String>>()
    @Volatile
    private var activeHost: WeakReference<MainActivity>? = null
    @Volatile
    private var headlessBrowser: LinkBrowser? = null
    @Volatile
    private var lastSentFingerprint: String? = null

    fun attach(activity: MainActivity) {
        activeHost = WeakReference(activity)
        headlessBrowser = null
        flushPending(activity.browser)
    }

    fun detach(activity: MainActivity) {
        if (activeHost?.get() === activity) {
            activeHost = null
        }
    }

    fun attachHeadless(browser: LinkBrowser) {
        headlessBrowser = browser
        if (browser.bridge.workspaceReady) {
            flushPending(browser)
        }
    }

    fun detachHeadless(browser: LinkBrowser) {
        if (headlessBrowser === browser) {
            headlessBrowser = null
        }
    }

    fun currentActiveBrowser(): LinkBrowser? {
        val host = activeHost?.get()?.takeIf { !it.isDestroyed && !it.isFinishing }
        if (host != null) return host.browser
        return headlessBrowser
    }

    fun currentReadyBrowser(): LinkBrowser? {
        val browser = currentActiveBrowser() ?: return null
        return if (browser.bridge.workspaceReady) browser else null
    }

    fun isWorkspaceReady(): Boolean = currentReadyBrowser() != null

    fun publishWorkspaceState(context: Context, state: JSONObject) {
        val app = context.applicationContext
        SleepSync.refreshAsync(app) { minutes -> updateSleepMinutes(app, minutes) }
        val total = state.optInt("totalSessions", 0)
        val active = state.optInt("activeSessions", 0).coerceIn(0, total)
        val inactive = (total - active).coerceAtLeast(0)
        val approvals = state.optJSONArray("approvals") ?: JSONArray()
        val focusState = state.optString("focusState", "idle")
        val sleepMinutes = SleepSync.cachedMinutes(app)
        val clean = JSONObject().apply {
            put("connected", state.optBoolean("connected", true))
            put("hostName", state.optString("hostName", "tlbx"))
            put("totalSessions", total)
            put("activeSessions", active)
            put("inactiveSessions", inactive)
            put("lastInactiveTopic", state.optString("lastInactiveTopic", ""))
            put("lastInactiveSessionId", state.optString("lastInactiveSessionId", ""))
            put("secondInactiveTopic", state.optString("secondInactiveTopic", ""))
            put("focusState", focusState)
            put("focusTopic", state.optString("focusTopic", ""))
            put("focusProfile", state.optString("focusProfile", ""))
            put("focusSessionId", state.optString("focusSessionId", ""))
            put("focusOutput", state.optString("focusOutput", ""))
            put("sleepMinutes", sleepMinutes)
            put("approvals", approvals)
            put("sessions", state.optJSONArray("sessions") ?: JSONArray())
        }
        val fingerprint = clean.toString()
        if (fingerprint == lastSentFingerprint) return
        lastSentFingerprint = fingerprint
        clean.put("updatedAt", System.currentTimeMillis())
        android.util.Log.i("TlbxWear", "publish total=$total active=$active idle=$inactive sessions=${(state.optJSONArray("sessions")?.length() ?: 0)}")
        publishRaw(app, clean.toString(), urgent = true)
    }

    fun updateSleepMinutes(context: Context, minutes: Int) {
        if (minutes < 0) return
        val app = context.applicationContext
        val existing = loadCached(app)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: JSONObject().apply {
            put("connected", false)
            put("hostName", "tlbx")
        }
        if (existing.optInt("sleepMinutes", -1) == minutes) return
        existing.put("sleepMinutes", minutes)
        existing.put("updatedAt", System.currentTimeMillis())
        lastSentFingerprint = null
        publishRaw(app, existing.toString(), urgent = false)
    }

    /**
     * Marks the cached snapshot as disconnected without corrupting its session counts.
     * The watch displays the preserved host/counts honestly with its timestamp.
     */
    fun publishDisconnected(context: Context) {
        val existing = loadCached(context)?.let { runCatching { JSONObject(it) }.getOrNull() }
        if (existing != null) {
            if (!existing.optBoolean("connected", false)) return
            existing.put("connected", false)
            lastSentFingerprint = null
            publishRaw(context.applicationContext, existing.toString(), urgent = false)
            return
        }
        lastSentFingerprint = null
        val clean = JSONObject().apply {
            put("connected", false)
            put("hostName", "tlbx")
            put("totalSessions", 0)
            put("activeSessions", 0)
            put("inactiveSessions", 0)
            put("lastInactiveTopic", "")
            put("lastInactiveSessionId", "")
            put("secondInactiveTopic", "")
            put("focusState", "idle")
            put("focusTopic", "")
            put("focusProfile", "")
            put("focusSessionId", "")
            put("focusOutput", "")
            put("approvals", JSONArray())
            put("sessions", JSONArray())
            put("updatedAt", System.currentTimeMillis())
        }
        publishRaw(context.applicationContext, clean.toString(), urgent = false)
    }

    fun republishCached(context: Context) {
        val cached = loadCached(context)
        if (cached != null) {
            publishRaw(context.applicationContext, cached, urgent = true)
        } else {
            publishDisconnected(context)
        }
    }

    private fun publishRaw(appContext: Context, json: String, urgent: Boolean = false) {
        appContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .edit().putString(KEY_LAST_JSON, json).apply()
        try {
            val put = PutDataMapRequest.create(PATH_STATE).apply {
                dataMap.putString("json", json)
            }.asPutDataRequest()
            if (urgent) put.setUrgent()
            Wearable.getDataClient(appContext).putDataItem(put)
        } catch (_: Throwable) {
            // ignore DataClient failure
        }
    }

    private fun loadCached(context: Context): String? =
        context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getString(KEY_LAST_JSON, null)

    fun postToMain(block: () -> Unit) {
        mainHandler.post(block)
    }

    fun awaitWorkspaceBrowser(context: Context, timeoutMs: Long): LinkBrowser? {
        val app = context.applicationContext
        currentReadyBrowser()?.let { browser ->
            postToMain {
                browser.host?.ensureWebViewRunningForWatch() ?: run {
                    browser.onResume()
                    browser.resumeTimers()
                }
            }
            HeadlessBrowserPool.touchActivity(app)
            return browser
        }
        val latch = CountDownLatch(1)
        workspaceWaiters.add(latch)
        try {
            currentReadyBrowser()?.let { browser ->
                postToMain { browser.host?.ensureWebViewRunningForWatch() }
                return browser
            }
            HeadlessBrowserPool.wakeForWatch(app)
            latch.await(timeoutMs, TimeUnit.MILLISECONDS)
            return currentReadyBrowser()?.also { browser ->
                postToMain {
                    browser.host?.ensureWebViewRunningForWatch() ?: run {
                        browser.onResume()
                        browser.resumeTimers()
                    }
                }
                HeadlessBrowserPool.touchActivity(app)
            }
        } finally {
            workspaceWaiters.remove(latch)
        }
    }

    fun onHeadlessLoadFailed() {
        for (latch in workspaceWaiters) latch.countDown()
    }

    fun startWatchVoice(browser: LinkBrowser, voice: String) {
        postToMain {
            browser.host?.ensureWebViewRunningForWatch() ?: run {
                browser.onResume()
                browser.resumeTimers()
            }
            browser.bridge.watchVoiceStart(voice)
        }
    }

    fun sendWatchVoiceAudio(base64Pcm: String) {
        val browser = currentReadyBrowser() ?: return
        postToMain {
            browser.host?.ensureWebViewRunningForWatch()
            browser.bridge.watchVoiceAudio(base64Pcm)
        }
    }

    fun confirmWatchVoiceTool(requestId: String, approved: Boolean) {
        val browser = currentReadyBrowser() ?: return
        postToMain {
            browser.host?.ensureWebViewRunningForWatch()
            browser.bridge.watchVoiceConfirm(requestId, approved)
        }
    }

    fun stopWatchVoice() {
        val browser = currentReadyBrowser() ?: return
        postToMain {
            browser.bridge.watchVoiceStop()
        }
    }

    fun sendWatchMessage(context: Context, path: String, payload: String, nodeId: String? = null) {
        val app = context.applicationContext
        val bytes = payload.toByteArray(Charsets.UTF_8)
        if (!nodeId.isNullOrBlank()) {
            try {
                Wearable.getMessageClient(app).sendMessage(nodeId, path, bytes)
            } catch (_: Throwable) {
                // ignore
            }
            return
        }
        try {
            Wearable.getNodeClient(app).connectedNodes.addOnSuccessListener { nodes ->
                val target = nodes.firstOrNull { it.isNearby } ?: nodes.firstOrNull() ?: return@addOnSuccessListener
                try {
                    Wearable.getMessageClient(app).sendMessage(target.id, path, bytes)
                } catch (_: Throwable) {
                    // ignore
                }
            }
        } catch (_: Throwable) {
            // ignore
        }
    }

    fun handleWatchCommand(context: Context, path: String, payload: String) {
        val app = context.applicationContext
        mainHandler.post {
            if (path == PATH_CMD_OPEN_PHONE) {
                launchHost(app, path, payload)
                return@post
            }
            val ready = currentReadyBrowser()
            if (ready != null) {
                ready.host?.ensureWebViewRunningForWatch() ?: run {
                    ready.onResume()
                    ready.resumeTimers()
                }
                HeadlessBrowserPool.touchActivity(app)
                executeOnBrowser(ready, path, payload)
            } else {
                // Keep queue bounded while waiting for headless WebView connection.
                while (pendingCommands.size >= 8) pendingCommands.poll()
                pendingCommands.offer(path to payload)
                val existing = currentActiveBrowser()
                if (existing != null) {
                    existing.host?.ensureWebViewRunningForWatch() ?: run {
                        existing.onResume()
                        existing.resumeTimers()
                    }
                    HeadlessBrowserPool.touchActivity(app)
                } else {
                    HeadlessBrowserPool.wakeForWatch(app)
                }
                if (path == PATH_CMD_REFRESH) {
                    republishCached(app)
                }
            }
        }
    }

    fun onWorkspaceConnected(context: Context, browser: LinkBrowser) {
        val app = context.applicationContext
        for (latch in workspaceWaiters) latch.countDown()
        flushPending(browser)
        SleepSync.refreshAsync(app, force = true) { minutes ->
            updateSleepMinutes(app, minutes)
        }
        // On foreground phone launches, let link.js trigger the first watch sync right after
        // the active session renders so watch background fetches never compete with cold start.
        if (browser.host == null) {
            browser.bridge.watchRefresh()
        }
        PhoneRecordingUploader.uploadPendingAsync(app)
    }

    fun onWorkspaceDisconnected(context: Context) {
        WearVoiceRelay.onWorkspaceDisconnected()
        publishDisconnected(context)
    }

    fun consumeIntent(host: MainActivity, intent: Intent?) {
        val cmd = intent?.getStringExtra(EXTRA_WATCH_CMD).orEmpty()
        if (cmd.isBlank()) return
        val payload = intent?.getStringExtra(EXTRA_WATCH_PAYLOAD).orEmpty()
        intent?.removeExtra(EXTRA_WATCH_CMD)
        intent?.removeExtra(EXTRA_WATCH_PAYLOAD)
        pendingCommands.offer(cmd to payload)
        flushPending(host.browser)
    }

    private fun flushPending(browser: LinkBrowser) {
        if (!browser.bridge.workspaceReady) return
        while (true) {
            val next = pendingCommands.poll() ?: break
            executeOnBrowser(browser, next.first, next.second)
        }
    }

    private fun executeOnBrowser(browser: LinkBrowser, path: String, payload: String) {
        val bridge = browser.bridge
        when (path) {
            PATH_CMD_REFRESH -> bridge.watchRefresh()
            PATH_CMD_APPROVAL -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.decideApproval(json)
            }
            PATH_CMD_SEND_PROMPT -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.sendPrompt(json.optString("sessionId"), json.optString("text"))
            }
            PATH_CMD_INSTANT_SESSION -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.createInstantSession(json.optString("text"))
            }
            PATH_CMD_CTRL_C -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.sendCtrlC(json.optString("sessionId"))
            }
            PATH_CMD_INTERRUPT -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.sendInterrupt(json.optString("sessionId"), json.optBoolean("isAcp", true))
            }
            PATH_CMD_SESSION_HISTORY -> {
                val json = runCatching { JSONObject(payload) }.getOrNull() ?: return
                bridge.requestSessionHistory(json.optString("sessionId"))
            }
        }
    }

    private fun launchHost(context: Context, cmd: String, payload: String) {
        val launch = Intent(context.applicationContext, MainActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            putExtra(EXTRA_WATCH_CMD, cmd)
            putExtra(EXTRA_WATCH_PAYLOAD, payload)
        }
        try {
            context.applicationContext.startActivity(launch)
        } catch (_: Throwable) {
            // ignore BAL restriction when explicitly opening phone UI from background
        }
    }

    fun queryConnectedWatch(context: Context, onResult: (String?) -> Unit) {
        try {
            Wearable.getNodeClient(context.applicationContext).connectedNodes
                .addOnSuccessListener { nodes ->
                    val watch = nodes.firstOrNull { it.isNearby } ?: nodes.firstOrNull()
                    onResult(watch?.displayName)
                }
                .addOnFailureListener { onResult(null) }
        } catch (_: Throwable) {
            onResult(null)
        }
    }
}
