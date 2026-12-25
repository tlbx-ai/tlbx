package ai.tlbx.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.DownloadManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.net.Uri
import android.net.http.SslError
import android.os.Environment
import android.webkit.CookieManager
import android.webkit.PermissionRequest
import android.webkit.RenderProcessGoneDetail
import android.webkit.SslErrorHandler
import android.webkit.URLUtil
import android.webkit.ValueCallback
import android.webkit.WebChromeClient
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.webkit.ServiceWorkerClientCompat
import androidx.webkit.ServiceWorkerControllerCompat
import androidx.webkit.WebSettingsCompat
import androidx.webkit.WebViewFeature

/** A single live WebView owns Link storage and sessions across window and posture changes. */
@SuppressLint("ViewConstructor", "SetJavaScriptEnabled")
internal class LinkBrowser(private val host: MainActivity) : WebView(host) {
    private val origin = host.store.serverOrigin
    private val shellCache = ShellAssetCache.get(host.applicationContext, origin)
    private var fileChooser: ValueCallback<Array<Uri>>? = null
    private var pendingPermission: PermissionRequest? = null
    val bridge = LinkBridge(this, origin, host)

    init {
        setBackgroundColor(host.getColor(R.color.bg_dark))
        setRendererPriorityPolicy(RENDERER_PRIORITY_IMPORTANT, false)
        overScrollMode = OVER_SCROLL_NEVER
        settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            cacheMode = WebSettings.LOAD_DEFAULT
            mediaPlaybackRequiresUserGesture = false
            loadWithOverviewMode = false
            useWideViewPort = true
            allowFileAccess = false
            allowContentAccess = true
            setGeolocationEnabled(false)
            javaScriptCanOpenWindowsAutomatically = false
            setSupportMultipleWindows(false)
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            // Strict origin-pinned Link WebView (external links open in system browser):
            // disable SafeBrowsing IPC on cold start to avoid Play Services startup latency.
            safeBrowsingEnabled = false
            userAgentString = "$userAgentString tlbx-android/3.0"
        }
        runCatching {
            if (WebViewFeature.isFeatureSupported(WebViewFeature.OFF_SCREEN_PRERASTER)) {
                WebSettingsCompat.setOffscreenPreRaster(settings, true)
            }
            if (WebViewFeature.isFeatureSupported(WebViewFeature.DOWNLOAD_FAVICONS_ENABLED)) {
                WebSettingsCompat.setDownloadFaviconsEnabled(settings, false)
            }
            if (WebViewFeature.isFeatureSupported(WebViewFeature.SERVICE_WORKER_BASIC_USAGE) &&
                WebViewFeature.isFeatureSupported(WebViewFeature.SERVICE_WORKER_SHOULD_INTERCEPT_REQUEST)) {
                ServiceWorkerControllerCompat.getInstance().setServiceWorkerClient(object : ServiceWorkerClientCompat() {
                    override fun shouldInterceptRequest(request: WebResourceRequest): android.webkit.WebResourceResponse? {
                        val path = request.url?.encodedPath.orEmpty()
                        if (path == "/api/config" || path.startsWith("/__connect/")) {
                            return shellCache.intercept(request)
                        }
                        return null
                    }
                })
            }
        }
        CookieManager.getInstance().apply {
            setAcceptCookie(true)
            setAcceptThirdPartyCookies(this@LinkBrowser, true)
        }
        setDownloadListener { url, agent, disposition, mime, _ ->
            if (host.workspaceVisible && url.startsWith("https://", ignoreCase = true)) {
                download(url, agent, disposition, mime)
            }
        }
        webChromeClient = object : WebChromeClient() {
            @Suppress("DEPRECATION")
            override fun onShowFileChooser(
                webView: WebView, callback: ValueCallback<Array<Uri>>, params: FileChooserParams
            ): Boolean {
                if (!host.workspaceVisible) return false
                fileChooser?.onReceiveValue(null)
                fileChooser = callback
                val types = params.acceptTypes.orEmpty().map(String::trim).filter { '/' in it }
                val choose = Intent(Intent.ACTION_GET_CONTENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = types.singleOrNull() ?: "*/*"
                    if (types.size > 1) putExtra(Intent.EXTRA_MIME_TYPES, types.toTypedArray())
                    putExtra(Intent.EXTRA_ALLOW_MULTIPLE, params.mode == FileChooserParams.MODE_OPEN_MULTIPLE)
                }
                return try {
                    host.startActivityForResult(Intent.createChooser(choose, null), REQUEST_FILE)
                    true
                } catch (_: ActivityNotFoundException) {
                    fileChooser = null
                    false
                }
            }

            override fun onPermissionRequest(request: PermissionRequest) {
                if (!host.workspaceVisible || !TunnelStore.trusted(request.origin.toString(), origin)) {
                    request.deny()
                    return
                }
                pendingPermission?.deny()
                pendingPermission = request
                val missing = request.resources.mapNotNull { permissions[it] }.filterNot(::granted)
                if (missing.isEmpty()) grantMedia()
                else host.requestPermissions(missing.toTypedArray(), REQUEST_MEDIA)
            }

            override fun onPermissionRequestCanceled(request: PermissionRequest) {
                if (pendingPermission === request) pendingPermission = null
            }
        }
        webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(
                view: WebView,
                request: WebResourceRequest,
            ): android.webkit.WebResourceResponse? {
                return shellCache.intercept(request)
            }

            override fun onPageStarted(view: WebView, url: String?, favicon: Bitmap?) {
                if (host.browser !== view) return
                bridge.reset()
                host.loading()
            }

            override fun onPageFinished(view: WebView, url: String?) {
                if (host.browser === view) host.loaded(url)
            }

            override fun doUpdateVisitedHistory(view: WebView, url: String?, isReload: Boolean) {
                if (host.browser === view) host.store.record(url)
            }

            override fun onReceivedError(view: WebView, request: WebResourceRequest, error: WebResourceError) {
                if (request.isForMainFrame && host.browser === view) host.linkFailed()
            }

            override fun onReceivedHttpError(
                view: WebView, request: WebResourceRequest, response: android.webkit.WebResourceResponse
            ) {
                if (request.isForMainFrame && host.browser === view) host.linkFailed()
            }

            override fun onReceivedSslError(view: WebView, handler: SslErrorHandler, error: SslError) {
                handler.cancel()
                if (host.browser === view) {
                    host.toast(R.string.certificate_rejected)
                    if (view.url == error.url) host.linkFailed()
                }
            }

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                if (!request.isForMainFrame) return false
                if (TunnelStore.trusted(request.url.toString(), origin)) return false
                if (request.hasGesture() && host.workspaceVisible) host.openBrowser(request.url.toString())
                else host.linkFailed()
                return true
            }

            override fun onRenderProcessGone(view: WebView, detail: RenderProcessGoneDetail): Boolean {
                if (host.browser === view) host.rendererStopped()
                return true
            }
        }
        bridge.install()
    }

    private fun granted(permission: String) = host.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

    fun grantMedia() {
        val request = pendingPermission ?: return
        pendingPermission = null
        val allowed = request.resources.filter { permissions[it]?.let(::granted) == true }
        if (allowed.isEmpty() || !host.workspaceVisible || !TunnelStore.trusted(url, origin)) request.deny()
        else request.grant(allowed.toTypedArray())
    }

    fun files(result: Int, data: Intent?) {
        val callback = fileChooser ?: return
        fileChooser = null
        val clip = data?.clipData
        val selected = when {
            result != android.app.Activity.RESULT_OK || data == null -> null
            clip != null -> List(clip.itemCount) { clip.getItemAt(it).uri }.toTypedArray()
            else -> WebChromeClient.FileChooserParams.parseResult(result, data)
        }
        callback.onReceiveValue(selected?.filter { it.scheme == "content" }?.toTypedArray())
    }

    private fun download(url: String, agent: String, disposition: String?, mime: String?) {
        runCatching {
            val request = DownloadManager.Request(Uri.parse(url)).apply {
                setMimeType(mime)
                addRequestHeader("User-Agent", agent)
                CookieManager.getInstance().getCookie(url)?.let { addRequestHeader("Cookie", it) }
                setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
                val file = URLUtil.guessFileName(url, disposition, mime)
                setDestinationInExternalPublicDir(Environment.DIRECTORY_DOWNLOADS, file)
            }
            host.getSystemService(DownloadManager::class.java).enqueue(request)
        }.onSuccess { host.toast(R.string.download_started) }.onFailure { host.toast(R.string.download_failed) }
    }

    fun dispose() {
        fileChooser?.onReceiveValue(null)
        fileChooser = null
        pendingPermission?.deny()
        pendingPermission = null
        destroy()
    }

    companion object {
        const val REQUEST_FILE = 1001
        const val REQUEST_MEDIA = 1002
        private val permissions = mapOf(
            PermissionRequest.RESOURCE_AUDIO_CAPTURE to Manifest.permission.RECORD_AUDIO,
            PermissionRequest.RESOURCE_VIDEO_CAPTURE to Manifest.permission.CAMERA
        )
    }
}
