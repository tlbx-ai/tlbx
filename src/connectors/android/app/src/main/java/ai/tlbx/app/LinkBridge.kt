package ai.tlbx.app

import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import androidx.webkit.JavaScriptReplyProxy
import androidx.webkit.WebMessageCompat
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import org.json.JSONObject

internal data class Computer(val node: String, val name: String, val platform: String, val online: Boolean)
internal data class Connection(val scope: String, val name: String, val computers: List<Computer>)

/**
 * Each reply goes back to the exact document that registered it, including Link's
 * cross-origin workspace. No Java object is exposed to arbitrary frames.
 * Works identically whether attached to MainActivity or running headlessly for Pixel Watch.
 */
internal class LinkBridge(
    private val web: LinkBrowser,
    private val origin: String,
    private val appContext: Context,
) {
    private var portal: JavaScriptReplyProxy? = null
    private var workspace: JavaScriptReplyProxy? = null
    private var layout: String? = null
    @Volatile
    private var host: MainActivity? = null
    private var headlessAutoConnectAttempted = false

    // Cached state so MainActivity immediately renders accurate UI upon zero-reload handoff.
    var lastConnections: List<Connection> = emptyList()
        private set
    var lastPortalActive: Boolean = false
        private set
    var lastTheme: Pair<Int, Int>? = null
        private set

    // The cover window has no folding feature. On a cold start we can still
    // recognize a hinge and restore a saved pair of terminals in compact mode.
    private val hasHinge = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R &&
        appContext.packageManager.hasSystemFeature(PackageManager.FEATURE_SENSOR_HINGE_ANGLE)
    val ready get() = portal != null
    val workspaceReady get() = workspace != null
    var canRevoke = false
        private set
    var supported = false
        private set

    fun attachHost(activity: MainActivity) {
        host = activity
        layout = null
    }

    fun detachHost(activity: MainActivity) {
        if (host === activity) {
            host = null
            layout = null
        }
    }

    fun install() {
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) return
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) return
        val allowed = TunnelStore.allowedOrigins(origin)
        val initialNotifPerm = if (SessionNotifier.hasPermission(appContext)) "granted" else "default"
        val script = "window.__tlbxAndroidNotifPerm='$initialNotifPerm';\n" +
            appContext.assets.open("link.js").bufferedReader().use { it.readText() }
        WebViewCompat.addWebMessageListener(web, "tlbxAndroid", allowed) { view, message, source, main, reply ->
            if (message.type != WebMessageCompat.TYPE_STRING || view !== web ||
                !TunnelStore.trusted(source.toString(), origin) || !TunnelStore.trusted(view.url, origin)) {
                return@addWebMessageListener
            }
            val raw = message.data?.takeIf { it.length <= 512 * 1024 } ?: return@addWebMessageListener
            val data = runCatching { JSONObject(raw) }.getOrNull() ?: return@addWebMessageListener
            val currentHost = host
            if (main && TunnelStore.sameOrigin(source.toString(), origin)) {
                when (data.optString("type")) {
                    "portal" -> {
                        portal = reply
                        val active = data.optBoolean("active")
                        val conns = connections(data)
                        lastConnections = conns
                        lastPortalActive = active
                        if (!active) clearWorkspace()
                        if (currentHost != null) {
                            currentHost.portalChanged(conns, active)
                        } else if (!active && !headlessAutoConnectAttempted) {
                            // Headless wake landed on the hosts overview (e.g. last_path was cleared):
                            // automatically connect to the first online computer so Watch actions work.
                            val firstOnline = conns.firstNotNullOfOrNull { conn ->
                                conn.computers.firstOrNull { it.online }?.let { conn.scope to it.node }
                            }
                            if (firstOnline != null) {
                                headlessAutoConnectAttempted = true
                                action(firstOnline.first, firstOnline.second)
                            }
                        }
                    }
                    "joined" -> if (reply === portal) currentHost?.joined(data.optBoolean("ok"))
                    "refresh" -> if (reply === portal) currentHost?.retry()
                }
            } else if (!main) {
                when (data.optString("type")) {
                    "workspace" -> {
                        workspace = reply
                        layout = null
                        canRevoke = false
                        headlessAutoConnectAttempted = false
                        currentHost?.workspaceReady()
                        WearBridge.onWorkspaceConnected(appContext, web)
                    }
                    "leave" -> if (reply === workspace) clearWorkspace()
                    "focus" -> if (reply === workspace) currentHost?.terminalFocus(data.optBoolean("active"))
                    "settings" -> if (reply === workspace) {
                        canRevoke = data.optBoolean("consent")
                        currentHost?.settings()
                    }
                    "revoked" -> if (reply === workspace) currentHost?.toast(R.string.revoked)
                    "theme" -> if (reply === workspace) {
                        val top = data.optInt("top")
                        val bottom = data.optInt("bottom")
                        lastTheme = top to bottom
                        currentHost?.theme(top, bottom)
                    }
                    "watchState" -> if (reply === workspace) WearBridge.publishWorkspaceState(appContext, data)
                    "perf" -> if (reply === workspace) {
                        currentHost?.perfMilestone(data.optString("milestone"), data.optString("detail"))
                    }
                    "sessionHistory" -> if (reply === workspace) {
                        WearBridge.sendWatchMessage(appContext, WearBridge.PATH_RES_SESSION_HISTORY, data.toString())
                    }
                    "instantSessionResult" -> if (reply === workspace) {
                        WearBridge.sendWatchMessage(appContext, WearBridge.PATH_RES_INSTANT_SESSION, data.toString())
                    }
                    "watchVoiceAudio" -> if (reply === workspace) {
                        WearVoiceRelay.onDownstreamAudio(data.optString("audio"))
                    }
                    "watchVoiceClearAudio" -> if (reply === workspace) {
                        WearVoiceRelay.onDownstreamClearAudio()
                    }
                    "watchVoiceEvent" -> if (reply === workspace) {
                        WearVoiceRelay.onDownstreamEvent(data.optJSONObject("event") ?: data)
                    }
                    "recordingUploadResult" -> if (reply === workspace) {
                        PhoneRecordingUploader.onJsResult(data)
                    }
                    "notify" -> if (reply === workspace) {
                        if (currentHost != null) {
                            currentHost.showSessionNotification(
                                data.optString("id"),
                                data.optString("tag"),
                                data.optString("title"),
                                data.optString("body"),
                                data.optBoolean("important"),
                            )
                        } else {
                            SessionNotifier.show(
                                appContext,
                                data.optString("id"),
                                data.optString("tag"),
                                data.optString("title"),
                                data.optString("body"),
                                data.optBoolean("important"),
                            )
                        }
                    }
                    "notifyCancel" -> if (reply === workspace) {
                        if (currentHost != null) {
                            currentHost.cancelSessionNotification(data.optString("tag"), data.optString("id"))
                        } else {
                            SessionNotifier.cancel(appContext, data.optString("tag"), data.optString("id"))
                        }
                    }
                    "requestNotifPermission" -> if (reply === workspace) currentHost?.requestNotificationPermission()
                }
            }
        }
        WebViewCompat.addDocumentStartJavaScript(web, script, allowed)
        supported = true
    }

    private fun connections(data: JSONObject): List<Connection> = buildList {
        val groups = data.optJSONArray("groups") ?: return@buildList
        for (i in 0 until groups.length()) {
            val group = groups.optJSONObject(i) ?: continue
            val id = group.optString("id")
            if (id.isBlank()) continue
            val machines = group.optJSONArray("computers") ?: continue
            val computers = buildList {
                for (j in 0 until machines.length()) {
                    val machine = machines.optJSONObject(j) ?: continue
                    val node = machine.optString("node")
                    if (node.isNotBlank()) add(Computer(node, machine.optString("name"),
                        machine.optString("platform"), machine.optBoolean("online")))
                }
            }
            add(Connection(id, group.optString("name"), computers))
        }
    }

    fun reset() {
        portal = null
        headlessAutoConnectAttempted = false
        clearWorkspace()
    }

    private fun clearWorkspace() {
        workspace = null
        layout = null
        canRevoke = false
        host?.terminalFocus(false)
        WearBridge.onWorkspaceDisconnected(appContext)
    }

    private fun JavaScriptReplyProxy.send(payload: String) {
        if (WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) postMessage(payload)
    }

    fun action(scope: String, node: String?) {
        portal?.send(JSONObject().put("type", if (node == null) "remove" else "connect")
            .put("scope", scope).put("node", node).toString())
    }

    fun join(key: String, scope: String) {
        portal?.send(JSONObject().put("type", "join").put("key", key)
            .put("scope", scope).put("origin", origin).toString())
    }

    fun update(fold: Fold?, keys: Boolean, promptOnly: Boolean) {
        val frame = workspace ?: return
        val message = JSONObject().put("type", "layout")
            .put("title", appContext.getString(R.string.link_settings))
            .put("hasHinge", hasHinge)
            .put("fold", fold?.axis.orEmpty()).put("keys", keys).put("promptOnly", promptOnly)
        if (fold != null && fold.axis != "flat") {
            message.put("start", fold.start.toDouble() / fold.extent)
            message.put("end", fold.end.toDouble() / fold.extent)
        }
        val value = message.toString()
        if (value == layout) return
        layout = value
        frame.send(value)
    }

    fun sendKey(key: String) {
        workspace?.send(JSONObject().put("type", "key").put("key", key).toString())
    }

    fun revoke() {
        if (canRevoke) workspace?.send("""{"type":"revoke"}""")
    }

    fun watchRefresh() {
        workspace?.send("""{"type":"watchRefresh"}""")
    }

    fun decideApproval(decision: JSONObject) {
        workspace?.send(JSONObject(decision.toString()).put("type", "approvalDecision").toString())
    }

    fun sendPrompt(sessionId: String, text: String) {
        if (text.isBlank()) return
        workspace?.send(JSONObject().put("type", "sendPrompt")
            .put("sessionId", sessionId).put("text", text).toString())
    }

    fun createInstantSession(text: String) {
        if (text.isBlank()) return
        workspace?.send(JSONObject().put("type", "instantSession")
            .put("text", text).toString())
    }

    fun sendCtrlC(sessionId: String) {
        if (sessionId.isBlank()) return
        workspace?.send(JSONObject().put("type", "sendCtrlC")
            .put("sessionId", sessionId).toString())
    }

    fun sendInterrupt(sessionId: String, isAcp: Boolean) {
        if (sessionId.isBlank()) return
        workspace?.send(JSONObject().put("type", "interruptSession")
            .put("sessionId", sessionId).put("isAcp", isAcp).toString())
    }

    fun requestSessionHistory(sessionId: String) {
        if (sessionId.isBlank()) return
        workspace?.send(JSONObject().put("type", "sessionHistory")
            .put("sessionId", sessionId).toString())
    }

    fun watchVoiceStart(voice: String) {
        workspace?.send(JSONObject().put("type", "watchVoiceStart")
            .put("voice", voice).toString())
    }

    fun watchVoiceAudio(audioBase64: String) {
        if (audioBase64.isBlank()) return
        workspace?.send(JSONObject().put("type", "watchVoiceAudio")
            .put("audio", audioBase64).toString())
    }

    fun watchVoiceConfirm(requestId: String, approved: Boolean) {
        workspace?.send(JSONObject().put("type", "watchVoiceConfirm")
            .put("requestId", requestId).put("approved", approved).toString())
    }

    fun watchVoiceStop() {
        workspace?.send("""{"type":"watchVoiceStop"}""")
    }

    fun recordingUploadStart(reqId: String, meta: JSONObject) {
        workspace?.send(JSONObject().put("type", "recordingUploadStart")
            .put("reqId", reqId).put("meta", meta).toString())
    }

    fun recordingUploadChunk(reqId: String, uploadId: String, chunkBase64: String) {
        workspace?.send(JSONObject().put("type", "recordingUploadChunk")
            .put("reqId", reqId).put("uploadId", uploadId).put("chunkBase64", chunkBase64).toString())
    }

    fun recordingUploadComplete(reqId: String, uploadId: String) {
        workspace?.send(JSONObject().put("type", "recordingUploadComplete")
            .put("reqId", reqId).put("uploadId", uploadId).toString())
    }

    fun sendNotificationPermission(granted: Boolean) {
        workspace?.send(JSONObject().put("type", "notifPermission")
            .put("permission", if (granted) "granted" else "denied").toString())
    }

    fun sendNotificationClick(id: String, tag: String) {
        workspace?.send(JSONObject().put("type", "notifClick")
            .put("id", id).put("tag", tag).toString())
    }
}
