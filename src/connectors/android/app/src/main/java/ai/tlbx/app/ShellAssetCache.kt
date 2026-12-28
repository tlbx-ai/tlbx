package ai.tlbx.app

import android.content.Context
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors

/**
 * Stale-while-revalidate native shell cache for both the Link public origin
 * (index.html, /__connect/ modules, /api/config) and the isolated workspace origin
 * (workspace.html, /__connect/ modules, /api/config). Preloads cached entries into RAM
 * on startup so cold-start WebView interception completes with zero disk or network wait.
 */
internal class ShellAssetCache private constructor(context: Context, private val origin: String) {
    private val cacheDir = File(context.cacheDir, "tlbx_shell_v1").apply { mkdirs() }
    private val rawMem = ConcurrentHashMap<String, ByteArray>()
    private val inFlight = ConcurrentHashMap.newKeySet<String>()
    private val io = Executors.newFixedThreadPool(2)
    @Volatile
    private var workspaceOrigin: String? = TunnelStore.allowedOrigins(origin).firstOrNull { it != origin }

    init {
        io.execute {
            runCatching {
                cacheDir.listFiles()?.forEach { file ->
                    if (file.isFile && file.name.endsWith(".bin") && file.length() in 1..(512 * 1024)) {
                        runCatching { file.readBytes() }.getOrNull()?.let { bytes ->
                            rawMem[file.name] = bytes
                        }
                    }
                }
                // Refine workspaceOrigin from cached /api/config if present.
                val cfgBytes = rawMem[fileNameFor(origin, "/api/config")]
                if (cfgBytes != null) learnWorkspaceOrigin(cfgBytes)
            }
        }
    }

    fun intercept(request: WebResourceRequest): WebResourceResponse? {
        if (!request.method.equals("GET", ignoreCase = true)) return null
        val url = request.url ?: return null
        val urlStr = url.toString()
        val reqOrigin = when {
            TunnelStore.sameOrigin(urlStr, origin) -> origin
            workspaceOrigin != null && TunnelStore.sameOrigin(urlStr, workspaceOrigin!!) -> workspaceOrigin!!
            else -> return null
        }

        val path = url.encodedPath.orEmpty()
        val query = url.encodedQuery
        val isPublic = reqOrigin == origin
        val cacheKey: String
        val fetchUrl: String
        val mime: String
        val encoding: String?
        val immutable: Boolean

        when {
            path == "/api/config" -> {
                cacheKey = "/api/config"
                fetchUrl = "$reqOrigin/api/config"
                mime = "application/json"
                encoding = "utf-8"
                immutable = false
            }
            path.startsWith("/__connect/") -> {
                val fullPath = if (query.isNullOrEmpty()) path else "$path?$query"
                cacheKey = fullPath
                fetchUrl = "$reqOrigin$fullPath"
                mime = guessMime(path)
                encoding = if (mime.startsWith("image/") && !mime.contains("svg")) null else "utf-8"
                immutable = query?.contains("v=") == true
            }
            !isPublic && path == "/workspace.html" -> {
                cacheKey = "/workspace.html"
                fetchUrl = "$reqOrigin/workspace.html"
                mime = "text/html"
                encoding = "utf-8"
                immutable = false
            }
            isPublic && request.isForMainFrame && isAppShellNavigation(path) -> {
                cacheKey = "/index.html"
                fetchUrl = "$reqOrigin/"
                mime = "text/html"
                encoding = "utf-8"
                immutable = false
            }
            else -> return null
        }

        val bytes = readCached(reqOrigin, cacheKey)
        if (bytes != null) {
            if (!immutable) refreshInBackground(reqOrigin, cacheKey, fetchUrl)
            val headers = mutableMapOf(
                "Cache-Control" to if (immutable) "public, max-age=31536000, immutable" else "no-cache",
                "X-Content-Type-Options" to "nosniff",
            )
            return WebResourceResponse(
                mime,
                encoding,
                200,
                "OK",
                headers,
                ByteArrayInputStream(bytes),
            )
        }

        refreshInBackground(reqOrigin, cacheKey, fetchUrl)
        return null
    }

    fun clear() {
        rawMem.clear()
        io.execute {
            runCatching { cacheDir.listFiles()?.forEach { it.delete() } }
        }
    }

    private fun learnWorkspaceOrigin(bytes: ByteArray) {
        runCatching {
            val ws = JSONObject(String(bytes, Charsets.UTF_8)).optString("workspaceOrigin")
            if (ws.isNotBlank()) {
                val normalized = TunnelStore.normalizeOrigin(ws)
                if (normalized in TunnelStore.allowedOrigins(origin)) workspaceOrigin = normalized
            }
        }
    }

    private fun isAppShellNavigation(path: String): Boolean {
        if (path.isEmpty() || path == "/" || path == "/index.html") return true
        val first = path.trimStart('/').substringBefore('/').lowercase()
        if (first in setOf("api", "ws", "__connect", "remote", "sw.js", "preview-sw.js", "workspace.html", "preview.html", "manifest.webmanifest")) {
            return false
        }
        return !path.substringAfterLast('/').contains('.')
    }

    private fun readCached(reqOrigin: String, key: String): ByteArray? {
        val name = fileNameFor(reqOrigin, key)
        rawMem[name]?.let { return it }
        val file = File(cacheDir, name)
        if (!file.isFile) return null
        val bytes = runCatching { file.readBytes() }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return null
        rawMem[name] = bytes
        return bytes
    }

    private fun refreshInBackground(reqOrigin: String, key: String, urlStr: String) {
        val name = fileNameFor(reqOrigin, key)
        if (!inFlight.add(name)) return
        io.execute {
            try {
                val conn = (URL(urlStr).openConnection() as HttpURLConnection).apply {
                    connectTimeout = 4000
                    readTimeout = 6000
                    instanceFollowRedirects = false
                    setRequestProperty("Accept-Encoding", "gzip")
                }
                try {
                    if (conn.responseCode == 200) {
                        val rawStream = if ("gzip".equals(conn.contentEncoding, ignoreCase = true)) {
                            java.util.zip.GZIPInputStream(conn.inputStream)
                        } else {
                            conn.inputStream
                        }
                        val bytes = rawStream.use { it.readBytes() }
                        if (bytes.isNotEmpty() && bytes.size <= 2 * 1024 * 1024) {
                            val target = File(cacheDir, name)
                            val tmp = File(cacheDir, "$name.tmp")
                            tmp.writeBytes(bytes)
                            tmp.renameTo(target)
                            rawMem[name] = bytes
                            if (key == "/api/config") learnWorkspaceOrigin(bytes)
                        }
                    }
                } finally {
                    conn.disconnect()
                }
            } catch (_: Throwable) {
                // Best-effort background refresh
            } finally {
                inFlight.remove(name)
            }
        }
    }

    private fun fileNameFor(reqOrigin: String, key: String): String {
        val digest = MessageDigest.getInstance("SHA-256").digest("$reqOrigin|$key".toByteArray(Charsets.UTF_8))
        val hex = digest.joinToString("") { "%02x".format(it) }.take(32)
        return "$hex.bin"
    }

    private fun guessMime(path: String): String = when {
        path.endsWith(".js", ignoreCase = true) -> "application/javascript"
        path.endsWith(".css", ignoreCase = true) -> "text/css"
        path.endsWith(".svg", ignoreCase = true) -> "image/svg+xml"
        path.endsWith(".png", ignoreCase = true) -> "image/png"
        path.endsWith(".json", ignoreCase = true) -> "application/json"
        else -> "application/octet-stream"
    }

    companion object {
        private val instances = ConcurrentHashMap<String, ShellAssetCache>()

        fun get(context: Context, origin: String): ShellAssetCache =
            instances.computeIfAbsent(origin) { ShellAssetCache(context.applicationContext, it) }
    }
}
