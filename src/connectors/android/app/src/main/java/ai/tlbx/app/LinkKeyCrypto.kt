package ai.tlbx.app

import android.util.Base64
import org.json.JSONObject
import java.net.URI
import java.security.MessageDigest
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Pure-JVM implementation of the tlbx Link v2 key hierarchy (docs/PROTOCOL.md).
 * Matches connect.tlbx.ai/__connect/link-crypto.js byte-for-byte without extra dependencies.
 */
object LinkKeyCrypto {

    const val KEY_PREFIX = "tlbx-k2-"
    const val DEFAULT_TUNNEL_ORIGIN = "https://lnk.tlbx.ai"
    private const val BASE32_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"
    private const val GCM_TAG_BITS = 128
    private const val GCM_IV_BYTES = 12
    private val DEVICE_ID_REGEX = Regex("^[0-9a-f]{32}$")

    fun normalizeTunnelOrigin(input: String): String {
        var value = input.trim().trimEnd('/')
        if (value.isEmpty()) return DEFAULT_TUNNEL_ORIGIN
        if (!value.contains("://")) value = "https://$value"

        val uri = runCatching { URI(value) }
            .getOrElse { throw IllegalArgumentException("Enter a valid tunnel server URL") }
        require(uri.scheme.equals("https", ignoreCase = true)) {
            "Tunnel server must use HTTPS"
        }
        require(!uri.host.isNullOrBlank()) { "Enter a valid tunnel host" }
        require(uri.userInfo == null) { "Do not include credentials in the URL" }
        require(uri.fragment == null && uri.query == null) {
            "Enter only the tunnel origin (e.g. https://lnk.tlbx.ai)"
        }

        val host = uri.host.lowercase()
        val portSuffix = if (uri.port > 0 && uri.port != 443) ":${uri.port}" else ""
        return "https://$host$portSuffix"
    }

    /**
     * Parses a pasted `tlbx-k2-…` key and verifies its 2-byte SHA-256 checksum.
     * Caller should zero the returned 32-byte array once done.
     */
    fun parseRootKey(text: String): ByteArray {
        val trimmed = text.trim()
        require(trimmed.length >= KEY_PREFIX.length && trimmed.substring(0, KEY_PREFIX.length).equals(KEY_PREFIX, ignoreCase = true)) {
            "Key must start with $KEY_PREFIX"
        }
        val body = trimmed.substring(KEY_PREFIX.length)
            .replace(Regex("[\\s-]+"), "")
            .uppercase()
        val decoded = decodeBase32(body)
        require(decoded.size == 34) {
            "Link key has an unexpected length"
        }

        val root = decoded.copyOfRange(0, 32)
        val expected = checksum(root)
        if (expected[0] != decoded[32] || expected[1] != decoded[33]) {
            root.fill(0)
            decoded.fill(0)
            throw IllegalArgumentException("Link key checksum mismatch — check for typos")
        }
        decoded.fill(0)
        return root
    }

    fun deriveVaultToken(rootKey: ByteArray, origin: String): String {
        val derived = hkdfSha256(rootKey, "tlbx-link/v2/vault|$origin".toByteArray(Charsets.UTF_8), 32)
        return try {
            toBase64Url(derived)
        } finally {
            derived.fill(0)
        }
    }

    fun isValidDeviceId(value: String?): Boolean = value != null && DEVICE_ID_REGEX.matches(value)

    fun decryptDeviceName(rootKey: ByteArray, origin: String, deviceId: String, recordBase64Url: String): String {
        require(isValidDeviceId(deviceId)) { "Invalid device id" }
        val bytes = fromBase64Url(recordBase64Url)
        require(bytes.size >= GCM_IV_BYTES + 16 + 2) { "Invalid device record" }

        val iv = bytes.copyOfRange(0, GCM_IV_BYTES)
        val ciphertext = bytes.copyOfRange(GCM_IV_BYTES, bytes.size)
        val keyBytes = hkdfSha256(rootKey, "tlbx-link/v2/record|$origin|$deviceId".toByteArray(Charsets.UTF_8), 32)
        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            val spec = GCMParameterSpec(GCM_TAG_BITS, iv)
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(keyBytes, "AES"), spec)
            cipher.updateAAD("tlbx-link/v2/record|$origin|$deviceId".toByteArray(Charsets.UTF_8))
            val plain = cipher.doFinal(ciphertext)
            val json = JSONObject(String(plain, Charsets.UTF_8))
            val name = json.optString("name", "")
            require(name.length in 1..100) { "Invalid machine name" }
            name
        } finally {
            keyBytes.fill(0)
        }
    }

    fun toBase64Url(bytes: ByteArray): String =
        Base64.encodeToString(bytes, Base64.URL_SAFE or Base64.NO_WRAP or Base64.NO_PADDING)

    fun fromBase64Url(value: String): ByteArray =
        Base64.decode(value, Base64.URL_SAFE or Base64.NO_WRAP or Base64.NO_PADDING)

    private fun checksum(root: ByteArray): ByteArray {
        val digest = MessageDigest.getInstance("SHA-256")
        digest.update("tlbx-link-key-v2".toByteArray(Charsets.UTF_8))
        digest.update(root)
        return digest.digest().copyOfRange(0, 2)
    }

    private fun decodeBase32(text: String): ByteArray {
        var bits = 0
        var value = 0
        val out = ByteArray((text.length * 5) / 8 + 1)
        var pos = 0
        for (ch in text) {
            val idx = BASE32_ALPHABET.indexOf(ch)
            require(idx >= 0) { "Link key contains invalid characters" }
            value = ((value shl 5) or idx) and 0xFFFF
            bits += 5
            if (bits >= 8) {
                out[pos++] = ((value ushr (bits - 8)) and 0xFF).toByte()
                bits -= 8
            }
        }
        require(bits == 0 || (value and ((1 shl bits) - 1)) == 0) {
            "Link key is incomplete"
        }
        return out.copyOf(pos)
    }

    /** RFC 5869 HKDF-SHA-256 with empty salt (matches WebCrypto HKDF with empty salt). */
    private fun hkdfSha256(ikm: ByteArray, info: ByteArray, length: Int): ByteArray {
        val prk = hmacSha256(ByteArray(32), ikm)
        val result = ByteArray(length)
        var t = ByteArray(0)
        var offset = 0
        var counter = 1
        try {
            while (offset < length) {
                val mac = Mac.getInstance("HmacSHA256")
                mac.init(SecretKeySpec(prk, "HmacSHA256"))
                mac.update(t)
                mac.update(info)
                mac.update(counter.toByte())
                t = mac.doFinal()
                val copyLen = minOf(t.size, length - offset)
                System.arraycopy(t, 0, result, offset, copyLen)
                offset += copyLen
                counter++
            }
            return result
        } finally {
            prk.fill(0)
            t.fill(0)
        }
    }

    private fun hmacSha256(key: ByteArray, data: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }
}
