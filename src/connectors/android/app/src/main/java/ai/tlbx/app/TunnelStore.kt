package ai.tlbx.app

import android.content.Context
import org.json.JSONArray
import java.util.concurrent.atomic.AtomicReference

/**
 * Stores non-secret tunnel configuration (tunnel server origin, provisioned flag,
 * and last selected machine slug). Raw `tlbx-k2-…` keys are NEVER persisted on disk;
 * they live only in WebView IndexedDB as non-extractable HKDF CryptoKeys.
 */
class TunnelStore(context: Context) {

    private val prefs = context.applicationContext
        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    var tunnelOrigin: String
        get() = prefs.getString(KEY_TUNNEL_ORIGIN, null) ?: LinkKeyCrypto.DEFAULT_TUNNEL_ORIGIN
        set(value) {
            prefs.edit().putString(KEY_TUNNEL_ORIGIN, value).apply()
        }

    var isProvisioned: Boolean
        get() = prefs.getBoolean(KEY_PROVISIONED, false)
        set(value) {
            prefs.edit().putBoolean(KEY_PROVISIONED, value).apply()
        }

    var lastSlug: String?
        get() = prefs.getString(KEY_LAST_SLUG, null)?.takeIf { it.isNotBlank() }
        set(value) {
            prefs.edit().putString(KEY_LAST_SLUG, value).apply()
        }

    fun targetUrl(): String {
        val origin = tunnelOrigin
        val slug = lastSlug
        return if (slug.isNullOrBlank()) "$origin/" else "$origin/$slug"
    }

    fun clear() {
        prefs.edit()
            .remove(KEY_PROVISIONED)
            .remove(KEY_LAST_SLUG)
            .apply()
    }

    companion object {
        private const val PREFS_NAME = "tlbx_tunnel_v2"
        private const val KEY_TUNNEL_ORIGIN = "tunnel_origin"
        private const val KEY_PROVISIONED = "provisioned"
        private const val KEY_LAST_SLUG = "last_slug"
    }
}

/**
 * Ephemeral in-memory one-shot handoff for provisioning a Link key into WebView's IndexedDB.
 * Consumed once and immediately zeroed out.
 */
object PendingKeyProvisioning {

    data class Payload(
        val origin: String,
        val rootKeyBytes: ByteArray,
        val devicesJson: String,
        val preferredDeviceId: String?,
        val preferredSlug: String?
    ) {
        fun zero() {
            rootKeyBytes.fill(0)
        }
    }

    private val pending = AtomicReference<Payload?>(null)

    fun stage(
        origin: String,
        rootKeyBytes: ByteArray,
        devices: List<TunnelDevice>,
        preferredDevice: TunnelDevice?
    ) {
        val json = JSONArray().apply {
            devices.forEach { put(it.toVaultJson()) }
        }.toString()
        val next = Payload(
            origin = origin,
            rootKeyBytes = rootKeyBytes.copyOf(),
            devicesJson = json,
            preferredDeviceId = preferredDevice?.deviceId,
            preferredSlug = preferredDevice?.linkSlug
        )
        pending.getAndSet(next)?.zero()
    }

    fun takeForOrigin(origin: String): Payload? {
        val current = pending.get() ?: return null
        if (!current.origin.equals(origin, ignoreCase = true)) return null
        return pending.getAndSet(null)
    }

    fun clear() {
        pending.getAndSet(null)?.zero()
    }
}
