package ai.tlbx.app

import android.content.Context
import java.net.URI

/** Only preferences live here. Link owns the non-exportable keys in WebView IndexedDB. */
internal class TunnelStore(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("tlbx_link_v3", Context.MODE_PRIVATE)

    var serverOrigin: String
        get() = runCatching { normalizeOrigin(prefs.getString("server_origin", null).orEmpty()) }
            .getOrDefault(DEFAULT_LINK_ORIGIN)
        set(value) {
            prefs.edit().putString("server_origin", normalizeOrigin(value)).remove("last_path").apply()
        }

    var locked: Boolean
        get() = prefs.getBoolean("lock_app", false)
        set(value) { prefs.edit().putBoolean("lock_app", value).apply() }

    /** Biometric re-lock grace period in seconds (default 60s so brief app switches stay smooth). */
    var lockGraceSeconds: Int
        get() = prefs.getInt("lock_grace_seconds", 60).coerceIn(0, 900)
        set(value) { prefs.edit().putInt("lock_grace_seconds", value.coerceIn(0, 900)).apply() }

    /** Allows a paired Wear OS watch to wake a headless WebView connection while phone is locked. */
    var watchBackgroundWake: Boolean
        get() = prefs.getBoolean("watch_background_wake", true)
        set(value) { prefs.edit().putBoolean("watch_background_wake", value).apply() }

    val overviewUrl get() = "$serverOrigin/"
    val targetUrl: String
        get() {
            val path = prefs.getString("last_path", null) ?: return overviewUrl
            if (!path.startsWith('/') || path.startsWith("//")) return overviewUrl
            val target = serverOrigin + path
            return if (sameOrigin(target, serverOrigin)) target else overviewUrl
        }

    fun showComputers() {
        prefs.edit().remove("last_path").apply()
    }

    fun record(url: String?) {
        if (url == null || !sameOrigin(url, serverOrigin)) return
        val parts = URI(url).rawPath.orEmpty().split('/').filter { it.isNotEmpty() }
        val first = parts.firstOrNull()?.lowercase()
        if (first == null || first == "index.html") {
            showComputers()
        } else if (parts.size <= 2 && first !in setOf("api", "__connect", "ws", "workspace.html", "p", "c", ".", "..")) {
            prefs.edit().putString("last_path", "/" + parts.joinToString("/")).apply()
        }
    }

    companion object {
        const val DEFAULT_LINK_ORIGIN = "https://lnk.tlbx.ai"

        fun normalizeOrigin(raw: String): String {
            val value = raw.trim().ifEmpty { return DEFAULT_LINK_ORIGIN }
            val uri = URI.create(if (value.contains("://")) value else "https://$value")
            val host = requireNotNull(uri.host).lowercase()
            require(uri.scheme.equals("https", ignoreCase = true) && uri.rawUserInfo == null &&
                '%' !in host && (uri.port == -1 || uri.port in 1..65535))
            val port = if (uri.port > 0 && uri.port != 443) ":${uri.port}" else ""
            return "https://$host$port"
        }

        fun allowedOrigins(server: String): Set<String> {
            val host = URI(server).host
            if (host.startsWith("[") || host.all { it.isDigit() || it == '.' }) return setOf(server)
            return setOf(server, "https://workspace." + server.removePrefix("https://"))
        }

        private fun origin(url: String?): String? = runCatching {
            val uri = URI(url ?: return null)
            if (!uri.scheme.equals("https", ignoreCase = true) || uri.host == null) return null
            normalizeOrigin(url)
        }.getOrNull()

        fun sameOrigin(url: String?, server: String) = origin(url) == server
        fun trusted(url: String?, server: String) = origin(url) in allowedOrigins(server)
    }
}
