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
    var canRevoke = false
        private set
    var supported = false
        private set

    fun install() {
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) return
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) return
        val allowed = TunnelStore.allowedOrigins(origin)
        val script = host.assets.open("link.js").bufferedReader().use { it.readText() }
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
}
