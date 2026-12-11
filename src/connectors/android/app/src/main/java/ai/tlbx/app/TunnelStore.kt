package ai.tlbx.app

import android.content.Context
import java.net.URI

/**
 * Stores non-secret Link v3 client configuration (server origin and last visited machine path).
 * All PQ-hardened Scope/Node keys stay inside WebView IndexedDB (`tlbx-link-v3`) as WebCrypto keys.
 */
class TunnelStore(context: Context) {

    private val prefs = context.applicationContext
        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    var serverOrigin: String
        get() = prefs.getString(KEY_SERVER_ORIGIN, null) ?: DEFAULT_LINK_ORIGIN
        set(value) {
            prefs.edit().putString(KEY_SERVER_ORIGIN, normalizeOrigin(value)).apply()
        }

    var lastPath: String?
        get() = prefs.getString(KEY_LAST_PATH, null)?.takeIf { it.startsWith("/") && it != "/" }
        set(value) {
            val normalized = value?.trim()?.takeIf { it.startsWith("/") && it != "/" }
            prefs.edit().apply {
                if (normalized == null) remove(KEY_LAST_PATH) else putString(KEY_LAST_PATH, normalized)
            }.apply()
        }

    fun targetUrl(): String {
        val origin = serverOrigin
        val path = lastPath
        return if (path.isNullOrBlank()) "$origin/" else "$origin$path"
    }

    fun overviewUrl(): String = "$serverOrigin/"

    fun clear() {
        prefs.edit()
            .remove(KEY_LAST_PATH)
            .apply()
    }

    companion object {
        const val DEFAULT_LINK_ORIGIN = "https://lnk.tlbx.ai"
        private const val PREFS_NAME = "tlbx_link_v3"
        private const val KEY_SERVER_ORIGIN = "server_origin"
        private const val KEY_LAST_PATH = "last_path"

        fun normalizeOrigin(raw: String): String {
            val trimmed = raw.trim()
            if (trimmed.isEmpty()) return DEFAULT_LINK_ORIGIN
            val withScheme = if (trimmed.contains("://")) trimmed else "https://$trimmed"
            val uri = try {
                URI(withScheme)
            } catch (_: Exception) {
                throw IllegalArgumentException("Invalid Link server URL.")
            }
            if (!uri.scheme.equals("https", ignoreCase = true)) {
                throw IllegalArgumentException("Link server must use HTTPS.")
            }
            val host = uri.host?.lowercase()
                ?: throw IllegalArgumentException("Missing host in Link server URL.")
            val portSuffix = if (uri.port > 0 && uri.port != 443) ":${uri.port}" else ""
            return "https://$host$portSuffix"
        }

        fun isTrustedLinkOrigin(candidateUrl: String?, configuredOrigin: String): Boolean = runCatching {
            val candidate = URI(candidateUrl ?: return false)
            val configured = URI(configuredOrigin)
            if (!candidate.scheme.equals(configured.scheme, ignoreCase = true)) return false
            if (effectivePort(candidate) != effectivePort(configured)) return false
            val candHost = candidate.host?.lowercase() ?: return false
            val confHost = configured.host?.lowercase() ?: return false
            candHost == confHost || candHost == "workspace.$confHost"
        }.getOrDefault(false)

        fun sameOrigin(candidateUrl: String?, configuredOrigin: String): Boolean = runCatching {
            val candidate = URI(candidateUrl ?: return false)
            val configured = URI(configuredOrigin)
            candidate.scheme.equals(configured.scheme, ignoreCase = true) &&
                candidate.host.equals(configured.host, ignoreCase = true) &&
                effectivePort(candidate) == effectivePort(configured)
        }.getOrDefault(false)

        private fun effectivePort(uri: URI): Int = when {
            uri.port >= 0 -> uri.port
            uri.scheme.equals("https", ignoreCase = true) -> 443
            else -> 80
        }
    }
}
