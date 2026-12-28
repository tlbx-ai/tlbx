package ai.tlbx.app.wear

import android.content.ComponentName
import android.content.Context
import android.os.Handler
import android.os.Looper
import androidx.wear.tiles.TileService
import androidx.wear.watchface.complications.datasource.ComplicationDataSourceUpdateRequester
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArraySet

internal data class WearApproval(
    val kind: String,
    val id: String,
    val sessionId: String,
    val peerNodeId: String,
    val label: String,
    val purpose: String,
    val command: String,
    val requiresPassword: Boolean,
    val canApprove: Boolean,
)

internal data class WearSession(
    val id: String,
    val topic: String,
    val active: Boolean,
    val needsAttention: Boolean,
    val profile: String,
    val isAcp: Boolean = false,
    val output: String = "",
)

internal data class SessionHistoryItem(
    val role: String, // "user" | "assistant" | "terminal"
    val text: String,
)

internal data class SessionHistorySnapshot(
    val sessionId: String,
    val isAcp: Boolean,
    val active: Boolean,
    val items: List<SessionHistoryItem>,
    val updatedAt: Long,
)

internal data class InstantSessionResult(
    val ok: Boolean,
    val sessionId: String,
    val error: String,
)

internal data class WearState(
    val connected: Boolean = false,
    val hostName: String = "tlbx",
    val totalSessions: Int = 0,
    val activeSessions: Int = 0,
    val inactiveSessions: Int = 0,
    val lastInactiveTopic: String = "",
    val lastInactiveSessionId: String = "",
    val secondInactiveTopic: String = "",
    val focusState: String = "idle",
    val focusTopic: String = "",
    val focusProfile: String = "",
    val focusSessionId: String = "",
    val focusOutput: String = "",
    val sleepMinutes: Int = -1,
    val approvals: List<WearApproval> = emptyList(),
    val sessions: List<WearSession> = emptyList(),
    val updatedAt: Long = 0L,
) {
    companion object {
        fun fromJson(raw: String?): WearState {
            if (raw.isNullOrBlank()) return WearState()
            val obj = runCatching { JSONObject(raw) }.getOrNull() ?: return WearState()
            val approvalsArray = obj.optJSONArray("approvals") ?: JSONArray()
            val approvals = buildList {
                for (i in 0 until approvalsArray.length()) {
                    val item = approvalsArray.optJSONObject(i) ?: continue
                    add(
                        WearApproval(
                            kind = item.optString("kind", "elevated"),
                            id = item.optString("id"),
                            sessionId = item.optString("sessionId"),
                            peerNodeId = item.optString("peerNodeId"),
                            label = item.optString("label", "tlbx"),
                            purpose = item.optString("purpose"),
                            command = item.optString("command"),
                            requiresPassword = item.optBoolean("requiresPassword", false),
                            canApprove = item.optBoolean("canApprove", true),
                        )
                    )
                }
            }
            val sessionsArray = obj.optJSONArray("sessions") ?: JSONArray()
            val sessions = buildList {
                for (i in 0 until sessionsArray.length()) {
                    val item = sessionsArray.optJSONObject(i) ?: continue
                    val id = item.optString("id")
                    if (id.isBlank()) continue
                    add(
                        WearSession(
                            id = id,
                            topic = item.optString("topic", id),
                            active = item.optBoolean("active", false),
                            needsAttention = item.optBoolean("needsAttention", false),
                            profile = item.optString("profile"),
                            isAcp = item.optBoolean("isAcp", false),
                            output = item.optString("output", ""),
                        )
                    )
                }
            }
            val total = obj.optInt("totalSessions", sessions.size).coerceAtLeast(0)
            val active = obj.optInt("activeSessions", sessions.count { it.active }).coerceIn(0, total)
            val inactive = (total - active).coerceAtLeast(0)
            val lastInactiveTopic = obj.optString("lastInactiveTopic")
            return WearState(
                connected = obj.optBoolean("connected", false),
                hostName = obj.optString("hostName", "tlbx").ifBlank { "tlbx" },
                totalSessions = total,
                activeSessions = active,
                inactiveSessions = inactive,
                lastInactiveTopic = lastInactiveTopic,
                lastInactiveSessionId = obj.optString("lastInactiveSessionId"),
                secondInactiveTopic = obj.optString("secondInactiveTopic"),
                focusState = obj.optString("focusState", if (approvals.isNotEmpty()) "approval" else if (inactive > 0) "ready" else if (active > 0) "working" else "idle"),
                focusTopic = obj.optString("focusTopic").ifBlank { lastInactiveTopic },
                focusProfile = obj.optString("focusProfile"),
                focusSessionId = obj.optString("focusSessionId").ifBlank { obj.optString("lastInactiveSessionId") },
                focusOutput = obj.optString("focusOutput"),
                sleepMinutes = obj.optInt("sleepMinutes", -1),
                approvals = approvals,
                sessions = sessions,
                updatedAt = obj.optLong("updatedAt", 0L),
            )
        }
    }
}

internal object WearStateStore {
    private const val PREFS = "tlbx_wear_state"
    private const val KEY_JSON = "state_json"
    private val mainHandler = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<(WearState) -> Unit>()
    private val historyCache = ConcurrentHashMap<String, SessionHistorySnapshot>()
    private val historyListeners = CopyOnWriteArraySet<(SessionHistorySnapshot) -> Unit>()
    private val instantSessionListeners = CopyOnWriteArraySet<(InstantSessionResult) -> Unit>()

    fun load(context: Context): WearState {
        val raw = context.applicationContext
            .getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getString(KEY_JSON, null)
        return WearState.fromJson(raw)
    }

    fun saveAndBroadcast(context: Context, json: String) {
        val app = context.applicationContext
        val previous = load(app)
        app.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .edit().putString(KEY_JSON, json).apply()
        val state = WearState.fromJson(json)
        requestChangedSurfaceUpdates(app, previous, state)
        mainHandler.post {
            for (listener in listeners) {
                listener(state)
            }
        }
    }

    fun updateSessionHistory(json: String) {
        val obj = runCatching { JSONObject(json) }.getOrNull() ?: return
        val sessionId = obj.optString("sessionId")
        if (sessionId.isBlank()) return
        val isAcp = obj.optBoolean("isAcp", false)
        val active = obj.optBoolean("active", false)
        val arr = obj.optJSONArray("items") ?: JSONArray()
        val items = buildList {
            for (i in 0 until arr.length()) {
                val it = arr.optJSONObject(i) ?: continue
                val text = it.optString("text").trim()
                if (text.isBlank()) continue
                add(SessionHistoryItem(role = it.optString("role", "assistant"), text = text))
            }
        }
        val snap = SessionHistorySnapshot(sessionId, isAcp, active, items, System.currentTimeMillis())
        historyCache[sessionId] = snap
        mainHandler.post {
            for (listener in historyListeners) {
                listener(snap)
            }
        }
    }

    fun getSessionHistory(sessionId: String): SessionHistorySnapshot? = historyCache[sessionId]

    fun addHistoryListener(listener: (SessionHistorySnapshot) -> Unit) {
        historyListeners.add(listener)
    }

    fun removeHistoryListener(listener: (SessionHistorySnapshot) -> Unit) {
        historyListeners.remove(listener)
    }

    fun addInstantSessionListener(listener: (InstantSessionResult) -> Unit) {
        instantSessionListeners.add(listener)
    }

    fun removeInstantSessionListener(listener: (InstantSessionResult) -> Unit) {
        instantSessionListeners.remove(listener)
    }

    fun notifyInstantSessionResult(json: String) {
        val obj = runCatching { JSONObject(json) }.getOrNull() ?: return
        val res = InstantSessionResult(
            ok = obj.optBoolean("ok", false),
            sessionId = obj.optString("sessionId"),
            error = obj.optString("error"),
        )
        mainHandler.post {
            for (listener in instantSessionListeners) {
                listener(res)
            }
        }
    }

    fun addListener(listener: (WearState) -> Unit) {
        listeners.add(listener)
    }

    fun removeListener(listener: (WearState) -> Unit) {
        listeners.remove(listener)
    }

    fun requestComplicationUpdate(context: Context, provider: Class<*>) {
        val app = context.applicationContext
        runCatching {
            ComplicationDataSourceUpdateRequester.create(app, ComponentName(app, provider))
                .requestUpdateAll()
        }
    }

    private fun requestChangedSurfaceUpdates(context: Context, prev: WearState, next: WearState) {
        val providers = mutableListOf<Class<*>>()
        if (prev.connected != next.connected ||
            prev.hostName != next.hostName ||
            prev.totalSessions != next.totalSessions ||
            prev.activeSessions != next.activeSessions ||
            prev.inactiveSessions != next.inactiveSessions
        ) {
            providers += TlbxSessionsComplicationService::class.java
        }
        if (prev.approvals.size != next.approvals.size) {
            providers += TlbxAppLauncherComplicationService::class.java
        }
        if (prev.sleepMinutes != next.sleepMinutes) {
            providers += TlbxSleepComplicationService::class.java
        }
        for (provider in providers) {
            requestComplicationUpdate(context, provider)
        }
        if (providers.isNotEmpty() || prev.sessions != next.sessions || prev.approvals != next.approvals) {
            runCatching {
                TileService.getUpdater(context).requestUpdate(TlbxTileService::class.java)
            }
        }
    }

    fun requestSurfaceUpdates(context: Context) {
        val app = context.applicationContext
        val providers = listOf(
            TlbxSessionsComplicationService::class.java,
            TlbxVoiceComplicationService::class.java,
            TlbxRecorderComplicationService::class.java,
            TlbxAppLauncherComplicationService::class.java,
            TlbxInstantSessionComplicationService::class.java,
            TlbxSleepComplicationService::class.java,
        )
        for (provider in providers) {
            requestComplicationUpdate(app, provider)
        }
        runCatching {
            TileService.getUpdater(app).requestUpdate(TlbxTileService::class.java)
        }
    }
}
