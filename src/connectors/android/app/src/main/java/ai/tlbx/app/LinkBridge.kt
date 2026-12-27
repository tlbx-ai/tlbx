package ai.tlbx.app

import android.content.pm.PackageManager
import android.os.Build
import android.webkit.WebView
import androidx.webkit.JavaScriptReplyProxy
import androidx.webkit.WebMessageCompat
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import org.json.JSONObject

internal data class Computer(val node: String, val name: String, val platform: String, val online: Boolean)
internal data class Connection(val scope: String, val name: String, val computers: List<Computer>)

/** Each reply goes back to the exact document that registered it, including Link's
 * cross-origin workspace. No Java object is exposed to arbitrary frames. */
internal class LinkBridge(private val web: WebView, private val origin: String, private val host: MainActivity) {
    private var portal: JavaScriptReplyProxy? = null
    private var workspace: JavaScriptReplyProxy? = null
    private var layout: String? = null
    // The cover window has no folding feature. On a cold start we can still
    // recognize a hinge and restore a saved pair of terminals in compact mode.
    private val hasHinge = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R &&
        host.packageManager.hasSystemFeature(PackageManager.FEATURE_SENSOR_HINGE_ANGLE)
    val ready get() = portal != null
    val workspaceReady get() = workspace != null
    var canRevoke = false
        private set
    var supported = false
        private set

    fun install() {
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) return
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) return
        val allowed = TunnelStore.allowedOrigins(origin)
        val initialNotifPerm = if (SessionNotifier.hasPermission(host)) "granted" else "default"
        val script = "window.__tlbxAndroidNotifPerm='$initialNotifPerm';\n" +
            host.assets.open("link.js").bufferedReader().use { it.readText() }
        WebViewCompat.addWebMessageListener(web, "tlbxAndroid", allowed) { view, message, source, main, reply ->
            if (message.type != WebMessageCompat.TYPE_STRING || view !== host.browser ||
                !TunnelStore.trusted(source.toString(), origin) || !TunnelStore.trusted(view.url, origin)) {
                return@addWebMessageListener
            }
            val raw = message.data?.takeIf { it.length <= 512 * 1024 } ?: return@addWebMessageListener
            val data = runCatching { JSONObject(raw) }.getOrNull() ?: return@addWebMessageListener
            if (main && TunnelStore.sameOrigin(source.toString(), origin)) {
                when (data.optString("type")) {
                    "portal" -> {
                        portal = reply
                        val active = data.optBoolean("active")
                        if (!active) clearWorkspace()
                        host.portalChanged(connections(data), active)
                    }
                    "joined" -> if (reply === portal) host.joined(data.optBoolean("ok"))
                    "refresh" -> if (reply === portal) host.retry()
                }
            } else if (!main) {
                when (data.optString("type")) {
                    "workspace" -> {
                        workspace = reply
                        layout = null
                        canRevoke = false
                        host.workspaceReady()
                    }
                    "leave" -> if (reply === workspace) clearWorkspace()
                    "focus" -> if (reply === workspace) host.terminalFocus(data.optBoolean("active"))
                    "settings" -> if (reply === workspace) {
                        canRevoke = data.optBoolean("consent")
                        host.settings()
                    }
                    "revoked" -> if (reply === workspace) host.toast(R.string.revoked)
                    "theme" -> if (reply === workspace) host.theme(data.optInt("top"), data.optInt("bottom"))
                    "watchState" -> if (reply === workspace) WearBridge.publishWorkspaceState(host, data)
                    "sessionHistory" -> if (reply === workspace) {
                        WearBridge.sendWatchMessage(host, WearBridge.PATH_RES_SESSION_HISTORY, data.toString())
                    }
                    "instantSessionResult" -> if (reply === workspace) {
                        WearBridge.sendWatchMessage(host, WearBridge.PATH_RES_INSTANT_SESSION, data.toString())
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
                    "notify" -> if (reply === workspace) host.showSessionNotification(
                        data.optString("id"),
                        data.optString("tag"),
                        data.optString("title"),
                        data.optString("body"),
                        data.optBoolean("important"),
                    )
                    "notifyCancel" -> if (reply === workspace) host.cancelSessionNotification(
                        data.optString("tag"),
                        data.optString("id"),
                    )
                    "requestNotifPermission" -> if (reply === workspace) host.requestNotificationPermission()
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
        clearWorkspace()
    }

    private fun clearWorkspace() {
        workspace = null
        layout = null
        canRevoke = false
        host.terminalFocus(false)
        WearBridge.onWorkspaceDisconnected(host)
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
            .put("title", host.getString(R.string.link_settings))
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
