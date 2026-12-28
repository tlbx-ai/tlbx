package ai.tlbx.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.DownloadManager
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.MutableContextWrapper
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.net.Uri
import android.net.http.SslError
import android.os.Environment
import android.view.ViewGroup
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

/**
 * A single live WebView owns Link storage and sessions across window, posture,
 * and headless-service <-> MainActivity handoffs via MutableContextWrapper.
 */
@SuppressLint("ViewConstructor", "SetJavaScriptEnabled")
internal class LinkBrowser private constructor(
    private val ctxWrapper: MutableContextWrapper,
    val store: TunnelStore,
) : WebView(ctxWrapper) {
    private val appContext = ctxWrapper.applicationContext
    val origin = store.serverOrigin
    private val shellCache = ShellAssetCache.get(appContext, origin)
    private var fileChooser: ValueCallback<Array<Uri>>? = null
    private var pendingPermission: PermissionRequest? = null

    var host: MainActivity? = null
        private set
    var onHeadlessFailed: (() -> Unit)? = null
    var onHeadlessRendererStopped: (() -> Unit)? = null

    val bridge = LinkBridge(this, origin, appContext)

    init {
        setBackgroundColor(appContext.getColor(R.color.bg_dark))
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
        try {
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
        } catch (_: Throwable) {
            // Optional WebViewCompat feature unavailable on this WebView version
        }
        CookieManager.getInstance().apply {
            setAcceptCookie(true)
            setAcceptThirdPartyCookies(this@LinkBrowser, true)
        }
        setDownloadListener { url, agent, disposition, mime, _ ->
            val h = host ?: return@setDownloadListener
            if (h.workspaceVisible && url.startsWith("https://", ignoreCase = true)) {
                download(h, url, agent, disposition, mime)
            }
        }
        webChromeClient = object : WebChromeClient() {
            @Suppress("DEPRECATION")
            override fun onShowFileChooser(
                webView: WebView, callback: ValueCallback<Array<Uri>>, params: FileChooserParams
            ): Boolean {
                val h = host ?: return false
                if (!h.workspaceVisible) return false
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
                    h.startActivityForResult(Intent.createChooser(choose, null), REQUEST_FILE)
                    true
                } catch (_: ActivityNotFoundException) {
                    fileChooser = null
                    false
                }
            }

            override fun onPermissionRequest(request: PermissionRequest) {
                val h = host
                if (h == null || !h.workspaceVisible || !TunnelStore.trusted(request.origin.toString(), origin)) {
                    request.deny()
                    return
                }
                pendingPermission?.deny()
                pendingPermission = request
                val missing = request.resources.mapNotNull { permissions[it] }.filterNot { granted(h, it) }
                if (missing.isEmpty()) grantMedia()
                else h.requestPermissions(missing.toTypedArray(), REQUEST_MEDIA)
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
                val h = host
                if (h != null && h.browser !== view) return
                bridge.reset()
                h?.loading()
            }

            override fun onPageFinished(view: WebView, url: String?) {
                val h = host
                if (h != null) {
                    if (h.browser === view) h.loaded(url)
                } else if (TunnelStore.trusted(url, origin)) {
                    store.record(url)
                } else {
                    onHeadlessFailed?.invoke()
                }
            }

            override fun doUpdateVisitedHistory(view: WebView, url: String?, isReload: Boolean) {
                val h = host
                if (h == null || h.browser === view) store.record(url)
            }

            override fun onReceivedError(view: WebView, request: WebResourceRequest, error: WebResourceError) {
                if (!request.isForMainFrame) return
                val h = host
                if (h != null) {
                    if (h.browser === view) h.linkFailed()
                } else {
                    onHeadlessFailed?.invoke()
                }
            }

            override fun onReceivedHttpError(
                view: WebView, request: WebResourceRequest, response: android.webkit.WebResourceResponse
            ) {
                if (!request.isForMainFrame) return
                val h = host
                if (h != null) {
                    if (h.browser === view) h.linkFailed()
                } else {
                    onHeadlessFailed?.invoke()
                }
            }

            override fun onReceivedSslError(view: WebView, handler: SslErrorHandler, error: SslError) {
                handler.cancel()
                val h = host
                if (h != null) {
                    if (h.browser === view) {
                        h.toast(R.string.certificate_rejected)
                        if (view.url == error.url) h.linkFailed()
                    }
                } else {
                    onHeadlessFailed?.invoke()
                }
            }

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                if (!request.isForMainFrame) return false
                if (TunnelStore.trusted(request.url.toString(), origin)) return false
                val h = host
                if (h != null) {
                    if (request.hasGesture() && h.workspaceVisible) h.openBrowser(request.url.toString())
                    else h.linkFailed()
                } else {
                    onHeadlessFailed?.invoke()
                }
                return true
            }

            override fun onRenderProcessGone(view: WebView, detail: RenderProcessGoneDetail): Boolean {
                val h = host
                if (h != null) {
                    if (h.browser === view) h.rendererStopped()
                } else {
                    onHeadlessRendererStopped?.invoke()
                }
                return true
            }
        }
        bridge.install()
    }

    /** Hands this live WebView into a foreground MainActivity with zero reload. */
    fun attachHost(activity: MainActivity) {
        (parent as? ViewGroup)?.removeView(this)
        ctxWrapper.baseContext = activity
        host = activity
        onHeadlessFailed = null
        onHeadlessRendererStopped = null
        bridge.attachHost(activity)
        onResume()
        resumeTimers()
    }

    /** Detaches from MainActivity cleanly so the WebView can either be destroyed or adopted headlessly. */
    fun detachHost(activity: MainActivity) {
        if (host === activity) {
            host = null
            bridge.detachHost(activity)
            ctxWrapper.baseContext = appContext
        }
        (parent as? ViewGroup)?.removeView(this)
    }

    private fun granted(h: MainActivity, permission: String) =
        h.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

    fun grantMedia() {
        val h = host
        val request = pendingPermission ?: return
        pendingPermission = null
        if (h == null) {
            request.deny()
            return
        }
        val allowed = request.resources.filter { permissions[it]?.let { p -> granted(h, p) } == true }
        if (allowed.isEmpty() || !h.workspaceVisible || !TunnelStore.trusted(url, origin)) request.deny()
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

    private fun download(h: MainActivity, url: String, agent: String, disposition: String?, mime: String?) {
        runCatching {
            val request = DownloadManager.Request(Uri.parse(url)).apply {
                setMimeType(mime)
                addRequestHeader("User-Agent", agent)
                CookieManager.getInstance().getCookie(url)?.let { addRequestHeader("Cookie", it) }
                setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
                val file = URLUtil.guessFileName(url, disposition, mime)
                setDestinationInExternalPublicDir(Environment.DIRECTORY_DOWNLOADS, file)
            }
            h.getSystemService(DownloadManager::class.java).enqueue(request)
        }.onSuccess { h.toast(R.string.download_started) }.onFailure { h.toast(R.string.download_failed) }
    }

    fun dispose() {
        fileChooser?.onReceiveValue(null)
        fileChooser = null
        pendingPermission?.deny()
        pendingPermission = null
        host = null
        onHeadlessFailed = null
        onHeadlessRendererStopped = null
        ctxWrapper.baseContext = appContext
        (parent as? ViewGroup)?.removeView(this)
        destroy()
    }

    companion object {
        const val REQUEST_FILE = 1001
        const val REQUEST_MEDIA = 1002
        private val permissions = mapOf(
            PermissionRequest.RESOURCE_AUDIO_CAPTURE to Manifest.permission.RECORD_AUDIO,
            PermissionRequest.RESOURCE_VIDEO_CAPTURE to Manifest.permission.CAMERA
        )

        fun create(appContext: Context, store: TunnelStore): LinkBrowser =
            LinkBrowser(MutableContextWrapper(appContext.applicationContext), store)
    }
}
