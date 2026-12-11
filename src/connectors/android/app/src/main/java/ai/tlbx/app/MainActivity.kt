package ai.tlbx.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.DownloadManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Color
import android.net.Uri
import android.net.http.SslError
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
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
import android.widget.Button
import android.widget.TextView
import android.widget.Toast
import java.net.URI

/**
 * Full-screen, edge-to-edge browser shell for tlbx Link (v3).
 * - Launches directly into `https://lnk.tlbx.ai` (or the last visited machine deep link).
 * - Persists `history.pushState` deep links (`/brain`, `/<scope>/<box>`) automatically.
 * - Grants just-in-time microphone/camera permissions to both `lnk.tlbx.ai` and its `workspace.` origin.
 * - Zero permanent native chrome; Link Settings are reachable via the app shortcut or error screen.
 */
class MainActivity : Activity() {

    private lateinit var store: TunnelStore
    private lateinit var rootView: View
    private lateinit var webView: WebView
    private lateinit var errorOverlay: View
    private lateinit var errorDetail: TextView

    private var fileChooserCallback: ValueCallback<Array<Uri>>? = null
    private var pendingWebPermission: PermissionRequest? = null
    private var predictiveBackCallback: Any? = null
    private var backgroundedAt = 0L

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(R.style.AppTheme)
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
        }

        store = TunnelStore(this)
        val explicitSetup = intent?.action == SetupActivity.ACTION_TUNNEL_SETUP ||
            intent?.getBooleanExtra(SetupActivity.EXTRA_OPEN_SETUP, false) == true
        if (explicitSetup) {
            openLinkSettings()
            return
        }

        setContentView(R.layout.activity_workspace)

        rootView = findViewById(R.id.workspace_root)
        webView = findViewById(R.id.webview)
        errorOverlay = findViewById(R.id.error_overlay)
        errorDetail = findViewById(R.id.error_detail)

        applySystemBarAppearance(DEFAULT_CHROME_BG)
        applyDeviceInsets(rootView)

        findViewById<Button>(R.id.btn_error_retry).setOnClickListener {
            errorOverlay.visibility = View.GONE
            webView.loadUrl(store.targetUrl())
        }
        findViewById<Button>(R.id.btn_error_settings).setOnClickListener { openLinkSettings() }

        configureWebView()
        registerPredictiveBack()

        val initialUrl = resolveLaunchUrl(intent)
        if (initialUrl != null) {
            webView.loadUrl(initialUrl)
        } else if (savedInstanceState == null || webView.restoreState(savedInstanceState) == null) {
            webView.loadUrl(store.targetUrl())
        }
    }

    private fun resolveLaunchUrl(intent: Intent?): String? {
        if (intent?.getBooleanExtra(EXTRA_FORCE_OVERVIEW, false) == true) {
            store.lastPath = null
            return store.overviewUrl()
        }
        val data = intent?.dataString
        if (!data.isNullOrBlank() && TunnelStore.sameOrigin(data, store.serverOrigin)) {
            return data
        }
        return null
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun configureWebView() {
        webView.setBackgroundColor(DEFAULT_CHROME_BG)
        webView.setLayerType(View.LAYER_TYPE_HARDWARE, null)
        webView.setRendererPriorityPolicy(WebView.RENDERER_PRIORITY_IMPORTANT, false)
        webView.overScrollMode = View.OVER_SCROLL_NEVER

        webView.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            @Suppress("DEPRECATION")
            databaseEnabled = true
            cacheMode = WebSettings.LOAD_DEFAULT
            mediaPlaybackRequiresUserGesture = false
            loadWithOverviewMode = false
            useWideViewPort = true
            allowFileAccess = false
            allowContentAccess = true
            javaScriptCanOpenWindowsAutomatically = false
            setSupportMultipleWindows(false)
            offscreenPreRaster = true
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            safeBrowsingEnabled = true
            userAgentString = "$userAgentString tlbx-android/3.0"
        }

        CookieManager.getInstance().apply {
            setAcceptCookie(true)
            setAcceptThirdPartyCookies(webView, true)
        }

        webView.setDownloadListener { url, userAgent, contentDisposition, mimeType, _ ->
            handleDownload(url, userAgent, contentDisposition, mimeType)
        }

        webView.webChromeClient = object : WebChromeClient() {
            override fun onShowFileChooser(
                webView: WebView,
                filePathCallback: ValueCallback<Array<Uri>>,
                fileChooserParams: FileChooserParams
            ): Boolean {
                fileChooserCallback?.onReceiveValue(null)
                fileChooserCallback = filePathCallback
                return launchFileChooser(fileChooserParams)
            }

            override fun onPermissionRequest(request: PermissionRequest) {
                if (!TunnelStore.isTrustedLinkOrigin(request.origin?.toString(), store.serverOrigin)) {
                    request.deny()
                    return
                }
                val wantedResources = request.resources.filter {
                    it == PermissionRequest.RESOURCE_AUDIO_CAPTURE ||
                        it == PermissionRequest.RESOURCE_VIDEO_CAPTURE
                }
                if (wantedResources.isEmpty()) {
                    request.deny()
                    return
                }

                val missingAndroidPermissions = mutableListOf<String>()
                if (wantedResources.contains(PermissionRequest.RESOURCE_AUDIO_CAPTURE) &&
                    checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED
                ) {
                    missingAndroidPermissions.add(Manifest.permission.RECORD_AUDIO)
                }
                if (wantedResources.contains(PermissionRequest.RESOURCE_VIDEO_CAPTURE) &&
                    checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED
                ) {
                    missingAndroidPermissions.add(Manifest.permission.CAMERA)
                }

                if (missingAndroidPermissions.isEmpty()) {
                    request.grant(wantedResources.toTypedArray())
                } else {
                    pendingWebPermission?.deny()
                    pendingWebPermission = request
                    requestPermissions(missingAndroidPermissions.toTypedArray(), REQ_WEB_PERMISSIONS)
                }
            }
        }

        webView.webViewClient = object : WebViewClient() {
            override fun onPageStarted(view: WebView, url: String?, favicon: Bitmap?) {
                errorOverlay.visibility = View.GONE
            }

            override fun onPageFinished(view: WebView, url: String?) {
                recordVisitedLinkPath(url)
                syncStatusBarColorFromPage()
                view.postDelayed({ syncStatusBarColorFromPage() }, 1500L)
                view.postDelayed({ syncStatusBarColorFromPage() }, 4000L)
            }

            override fun doUpdateVisitedHistory(view: WebView?, url: String?, isReload: Boolean) {
                super.doUpdateVisitedHistory(view, url, isReload)
                recordVisitedLinkPath(url)
            }

            override fun onReceivedError(
                view: WebView,
                request: WebResourceRequest,
                error: WebResourceError
            ) {
                if (request.isForMainFrame) {
                    errorDetail.text = error.description?.toString() ?: store.serverOrigin
                    errorOverlay.visibility = View.VISIBLE
                }
            }

            override fun onReceivedSslError(view: WebView, handler: SslErrorHandler, error: SslError) {
                handler.cancel()
                Toast.makeText(this@MainActivity, R.string.certificate_rejected, Toast.LENGTH_LONG).show()
                errorDetail.text = getString(R.string.certificate_rejected)
                errorOverlay.visibility = View.VISIBLE
            }

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                if (!request.isForMainFrame) return false
                val target = request.url
                if (TunnelStore.isTrustedLinkOrigin(target.toString(), store.serverOrigin)) return false
                return openExternally(target)
            }

            override fun onRenderProcessGone(view: WebView, detail: RenderProcessGoneDetail): Boolean {
                val parent = view.parent as? android.view.ViewGroup
                parent?.removeView(view)
                view.destroy()
                recreate()
                return true
            }
        }
    }

    private fun recordVisitedLinkPath(url: String?) {
        if (!TunnelStore.sameOrigin(url, store.serverOrigin)) return
        val path = runCatching { URI(url ?: return).path }.getOrNull().orEmpty()
        if (path.isEmpty() || path == "/" || path.equals("/index.html", ignoreCase = true)) {
            store.lastPath = null
            return
        }
        val segments = path.trim('/').split('/').filter { it.isNotEmpty() }
        if (segments.size in 1..2) {
            store.lastPath = "/${segments.joinToString("/")}"
        }
    }

    private fun launchFileChooser(params: WebChromeClient.FileChooserParams): Boolean {
        val acceptTypes = params.acceptTypes
            ?.map { it.trim() }
            ?.filter { it.isNotEmpty() }
            .orEmpty()

        val contentIntent = Intent(Intent.ACTION_GET_CONTENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = if (acceptTypes.size == 1 && acceptTypes[0].contains('/')) acceptTypes[0] else "*/*"
            if (acceptTypes.size > 1) {
                putExtra(Intent.EXTRA_MIME_TYPES, acceptTypes.toTypedArray())
            }
            if (params.mode == WebChromeClient.FileChooserParams.MODE_OPEN_MULTIPLE) {
                putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
            }
        }

        val chooser = Intent.createChooser(contentIntent, null)
        return try {
            @Suppress("DEPRECATION")
            startActivityForResult(chooser, REQ_FILE_CHOOSER)
            true
        } catch (_: ActivityNotFoundException) {
            fileChooserCallback = null
            false
        }
    }

    private fun syncStatusBarColorFromPage() {
        if (!::webView.isInitialized) return
        val probe = """
            (() => {
              const pick = (doc) => {
                if (!doc) return '';
                const el = doc.querySelector('.mobile-topbar') || doc.querySelector('header');
                if (el) {
                  const bg = getComputedStyle(el).backgroundColor;
                  if (bg && bg !== 'rgba(0, 0, 0, 0)' && bg !== 'transparent') return bg;
                }
                return '';
              };
              try {
                const frame = document.querySelector('iframe#workspace') || document.querySelector('iframe');
                const inner = frame && frame.contentDocument ? pick(frame.contentDocument) : '';
                if (inner) return inner;
                if (frame && frame.contentDocument && frame.contentDocument.body) {
                  const innerBody = getComputedStyle(frame.contentDocument.body).backgroundColor;
                  if (innerBody && innerBody !== 'rgba(0, 0, 0, 0)' && innerBody !== 'transparent') return innerBody;
                }
              } catch {}
              const own = pick(document);
              if (own) return own;
              return getComputedStyle(document.body).backgroundColor || '';
            })();
        """.trimIndent()
        webView.evaluateJavascript(probe) { raw ->
            val parsed = parseCssColor(raw) ?: DEFAULT_CHROME_BG
            applySystemBarAppearance(parsed)
        }
    }

    private fun applySystemBarAppearance(bgColor: Int) {
        rootView.setBackgroundColor(bgColor)
        val luminance = (0.299 * Color.red(bgColor) + 0.587 * Color.green(bgColor) + 0.114 * Color.blue(bgColor)) / 255.0
        val lightBars = luminance > 0.55
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.insetsController?.setSystemBarsAppearance(
                if (lightBars) WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS or WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS else 0,
                WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS or WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS
            )
        }
    }

    private fun parseCssColor(raw: String?): Int? {
        val cleaned = raw?.trim()?.trim('"')?.trim() ?: return null
        if (cleaned.startsWith("#")) {
            return runCatching { Color.parseColor(cleaned) }.getOrNull()
        }
        val match = Regex("rgba?\\(\\s*(\\d+)\\s*,\\s*(\\d+)\\s*,\\s*(\\d+)").find(cleaned) ?: return null
        val r = match.groupValues[1].toIntOrNull()?.coerceIn(0, 255) ?: return null
        val g = match.groupValues[2].toIntOrNull()?.coerceIn(0, 255) ?: return null
        val b = match.groupValues[3].toIntOrNull()?.coerceIn(0, 255) ?: return null
        return Color.rgb(r, g, b)
    }

    private fun applyDeviceInsets(root: View) {
        val gestureThresholdPx = (32f * resources.displayMetrics.density).toInt()

        root.setOnApplyWindowInsetsListener { view, insets ->
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val status = insets.getInsets(WindowInsets.Type.statusBars())
                val nav = insets.getInsets(WindowInsets.Type.navigationBars())
                val cutout = insets.getInsets(WindowInsets.Type.displayCutout())
                val ime = insets.getInsets(WindowInsets.Type.ime())

                val left = maxOf(nav.left, cutout.left)
                val top = maxOf(status.top, cutout.top)
                val right = maxOf(nav.right, cutout.right)
                val bottom = when {
                    ime.bottom > 0 -> ime.bottom
                    nav.bottom > gestureThresholdPx -> nav.bottom
                    else -> 0
                }
                view.setPadding(left, top, right, bottom)
                WindowInsets.CONSUMED
            } else {
                @Suppress("DEPRECATION")
                val bottom = if (insets.systemWindowInsetBottom > gestureThresholdPx) {
                    insets.systemWindowInsetBottom
                } else {
                    0
                }
                @Suppress("DEPRECATION")
                view.setPadding(
                    insets.systemWindowInsetLeft,
                    insets.systemWindowInsetTop,
                    insets.systemWindowInsetRight,
                    bottom
                )
                @Suppress("DEPRECATION")
                insets.consumeSystemWindowInsets()
            }
        }
        root.requestApplyInsets()
    }

    private fun openLinkSettings() {
        startActivity(Intent(this, SetupActivity::class.java).apply {
            putExtra(SetupActivity.EXTRA_OPEN_SETUP, true)
            addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        })
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            overrideActivityTransition(OVERRIDE_TRANSITION_OPEN, 0, 0)
        } else {
            @Suppress("DEPRECATION")
            overridePendingTransition(0, 0)
        }
        finish()
    }

    private fun handleDownload(url: String, userAgent: String, contentDisposition: String, mimeType: String) {
        if (!url.startsWith("https://", ignoreCase = true)) return
        runCatching {
            val request = DownloadManager.Request(Uri.parse(url)).apply {
                setMimeType(mimeType)
                addRequestHeader("User-Agent", userAgent)
                val cookies = CookieManager.getInstance().getCookie(url)
                if (!cookies.isNullOrEmpty()) addRequestHeader("Cookie", cookies)
                setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
                val fileName = URLUtil.guessFileName(url, contentDisposition, mimeType)
                setDestinationInExternalPublicDir(Environment.DIRECTORY_DOWNLOADS, fileName)
            }
            val dm = getSystemService(DOWNLOAD_SERVICE) as DownloadManager
            dm.enqueue(request)
            Toast.makeText(this, R.string.download_started, Toast.LENGTH_SHORT).show()
        }
    }

    private fun openExternally(uri: Uri): Boolean = try {
        startActivity(Intent(Intent.ACTION_VIEW, uri))
        true
    } catch (_: ActivityNotFoundException) {
        Toast.makeText(this, R.string.no_app_for_link, Toast.LENGTH_SHORT).show()
        true
    }

    @Deprecated("Handled via startActivityForResult without AndroidX dependency")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == REQ_FILE_CHOOSER) {
            val callback = fileChooserCallback
            fileChooserCallback = null
            if (callback != null) {
                val uris = extractSelectedUris(resultCode, data)
                callback.onReceiveValue(uris)
            }
            return
        }
        super.onActivityResult(requestCode, resultCode, data)
    }

    private fun extractSelectedUris(resultCode: Int, data: Intent?): Array<Uri>? {
        if (resultCode != RESULT_OK || data == null) return null
        val clip = data.clipData
        if (clip != null && clip.itemCount > 0) {
            return Array(clip.itemCount) { i -> clip.getItemAt(i).uri }
        }
        return WebChromeClient.FileChooserParams.parseResult(resultCode, data)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (requestCode == REQ_WEB_PERMISSIONS) {
            val pending = pendingWebPermission
            pendingWebPermission = null
            if (pending != null) {
                val granted = mutableListOf<String>()
                if (pending.resources.contains(PermissionRequest.RESOURCE_AUDIO_CAPTURE) &&
                    checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
                ) {
                    granted.add(PermissionRequest.RESOURCE_AUDIO_CAPTURE)
                }
                if (pending.resources.contains(PermissionRequest.RESOURCE_VIDEO_CAPTURE) &&
                    checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
                ) {
                    granted.add(PermissionRequest.RESOURCE_VIDEO_CAPTURE)
                }
                if (granted.isNotEmpty()) {
                    pending.grant(granted.toTypedArray())
                } else {
                    pending.deny()
                }
            }
            return
        }
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (intent?.action == SetupActivity.ACTION_TUNNEL_SETUP ||
            intent?.getBooleanExtra(SetupActivity.EXTRA_OPEN_SETUP, false) == true
        ) {
            openLinkSettings()
            return
        }
        val nextUrl = resolveLaunchUrl(intent)
        if (nextUrl != null && ::webView.isInitialized) {
            webView.loadUrl(nextUrl)
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        if (::webView.isInitialized) webView.saveState(outState)
        super.onSaveInstanceState(outState)
    }

    override fun onStop() {
        backgroundedAt = System.currentTimeMillis()
        CookieManager.getInstance().flush()
        super.onStop()
    }

    override fun onStart() {
        super.onStart()
        if (backgroundedAt > 0 && ::webView.isInitialized) {
            backgroundedAt = 0
            webView.evaluateJavascript(
                "window.dispatchEvent(new Event('online'));window.dispatchEvent(new Event('focus'));",
                null
            )
            syncStatusBarColorFromPage()
        }
    }

    private fun handleBack() {
        if (::webView.isInitialized && webView.canGoBack()) {
            webView.goBack()
        } else {
            finish()
        }
    }

    private fun registerPredictiveBack() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val callback = android.window.OnBackInvokedCallback { handleBack() }
            predictiveBackCallback = callback
            onBackInvokedDispatcher.registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT,
                callback
            )
        }
    }

    @SuppressLint("GestureBackNavigation")
    @Deprecated("Compatibility path below Android 13")
    override fun onBackPressed() {
        handleBack()
    }

    override fun onDestroy() {
        fileChooserCallback?.onReceiveValue(null)
        fileChooserCallback = null
        pendingWebPermission?.deny()
        pendingWebPermission = null
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            (predictiveBackCallback as? android.window.OnBackInvokedCallback)?.let {
                onBackInvokedDispatcher.unregisterOnBackInvokedCallback(it)
            }
        }
        if (!isChangingConfigurations && ::webView.isInitialized) webView.destroy()
        super.onDestroy()
    }

    companion object {
        const val EXTRA_FORCE_OVERVIEW = "force_overview"
        private const val DEFAULT_CHROME_BG = 0xFF0B0D12.toInt()
        private const val REQ_FILE_CHOOSER = 1001
        private const val REQ_WEB_PERMISSIONS = 1002
    }
}
