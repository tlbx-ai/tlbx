package ai.tlbx.app

import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.HttpURLConnection
import java.net.URL

data class TunnelDevice(
    val deviceId: String,
    val name: String,
    val record: String,
    val online: Boolean,
    val linkSlug: String?
) {
    fun toVaultJson(): JSONObject = JSONObject().apply {
        put("deviceId", deviceId)
        put("name", name)
        put("record", record)
        if (linkSlug != null) put("linkSlug", linkSlug) else put("linkSlug", JSONObject.NULL)
    }
}

object TunnelClient {

    private const val CONNECT_TIMEOUT_MS = 10_000
    private const val READ_TIMEOUT_MS = 12_000

    /**
     * Queries `<origin>/api/v2/vault` with the derived vaultToken and decrypts
     * each matching machine's encrypted record locally.
     */
    fun fetchVaultDevices(origin: String, rootKey: ByteArray): List<TunnelDevice> {
        val vaultToken = LinkKeyCrypto.deriveVaultToken(rootKey, origin)
        val endpoint = URL("$origin/api/v2/vault")
        val connection = (endpoint.openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            connectTimeout = CONNECT_TIMEOUT_MS
            readTimeout = READ_TIMEOUT_MS
            doOutput = true
            useCaches = false
            setRequestProperty("Content-Type", "application/json")
            setRequestProperty("Accept", "application/json")
            setRequestProperty("Origin", origin)
        }

        try {
            val payload = JSONObject().put("vaultToken", vaultToken).toString().toByteArray(Charsets.UTF_8)
            connection.outputStream.use { it.write(payload) }

            val status = connection.responseCode
            val stream = if (status in 200..299) connection.inputStream else connection.errorStream
            val body = stream?.use { BufferedReader(InputStreamReader(it, Charsets.UTF_8)).readText() }.orEmpty()
            if (status !in 200..299) {
                throw IllegalStateException("Tunnel server returned HTTP $status")
            }

            val root = JSONObject(body)
            val arr = root.optJSONArray("devices") ?: JSONArray()
            val devices = mutableListOf<TunnelDevice>()
            val limit = minOf(arr.length(), 64)
            for (i in 0 until limit) {
                val item = arr.optJSONObject(i) ?: continue
                val deviceId = item.optString("deviceId", "")
                val record = item.optString("record", "")
                if (!LinkKeyCrypto.isValidDeviceId(deviceId) || record.isEmpty()) continue
                val online = item.optBoolean("online", false)
                val slug = item.optString("linkSlug", "").takeIf { it.isNotBlank() }
                val name = runCatching {
                    LinkKeyCrypto.decryptDeviceName(rootKey, origin, deviceId, record)
                }.getOrNull() ?: continue
                devices.add(TunnelDevice(deviceId, name, record, online, slug))
            }
            return devices
        } finally {
            connection.disconnect()
        }
    }
}
