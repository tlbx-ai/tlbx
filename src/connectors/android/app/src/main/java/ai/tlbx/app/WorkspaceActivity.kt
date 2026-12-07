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
import android.webkit.JavascriptInterface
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
 * Full-screen, high-performance browser shell for the provisioned tlbx Link tunnel.
 * - Zero permanent native chrome.
 * - Edge-to-edge system bar & display-cutout insets with consumed propagation (no double bottom padding).
 * - Dynamic status bar theming synchronized with the loaded tlbx theme.
 * - Just-in-time runtime permissions for Voice AI (microphone), camera, and multi-file uploads.
 */
class WorkspaceActivity : Activity() {

    private lateinit var store: TunnelStore
    private lateinit var rootView: View
    private lateinit var webView: WebView
    private lateinit var portalSettingsPill: Button
    private lateinit var errorOverlay: View
    private lateinit var errorDetail: TextView

    private var fileChooserCallback: ValueCallback<Array<Uri>>? = null
    private var pendingWebPermission: PermissionRequest? = null
    private var predictiveBackCallback: Any? = null
    private var backgroundedAt = 0L
    private var pendingProvision: PendingKeyProvisioning.Payload? = null
    private var provisioningInjected = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
        }
        setContentView(R.layout.activity_workspace)

        store = TunnelStore(this)
        rootView = findViewById(R.id.workspace_root)
        webView = findViewById(R.id.webview)
        portalSettingsPill = findViewById(R.id.btn_portal_settings)
        errorOverlay = findViewById(R.id.error_overlay)
        errorDetail = findViewById(R.id.error_detail)

        applySystemBarAppearance(DEFAULT_CHROME_BG)
        applyDeviceInsets(rootView)

        portalSettingsPill.setOnClickListener { openTunnelSetup() }
        findViewById<Button>(R.id.btn_error_retry).setOnClickListener {
            errorOverlay.visibility = View.GONE
            webView.loadUrl(store.targetUrl())
        }
        findViewById<Button>(R.id.btn_error_settings).setOnClickListener { openTunnelSetup() }

        pendingProvision = PendingKeyProvisioning.takeForOrigin(store.tunnelOrigin)
        configureWebView()
        registerPredictiveBack()

        if (pendingProvision != null) {
            webView.loadUrl("${store.tunnelOrigin}/")
        } else if (savedInstanceState == null || webView.restoreState(savedInstanceState) == null) {
            webView.loadUrl(store.targetUrl())
        }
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
            userAgentString = "$userAgentString tlbx-android/2.1"
        }

        CookieManager.getInstance().apply {
            setAcceptCookie(true)
            setAcceptThirdPartyCookies(webView, false)
        }

        webView.addJavascriptInterface(KeyProvisionBridge(), JS_BRIDGE_NAME)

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
                if (!sameOrigin(request.origin?.toString(), store.tunnelOrigin)) {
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
                updatePortalChrome(url)
                syncStatusBarColorFromPage()
                if (pendingProvision != null && !provisioningInjected && sameOrigin(url, store.tunnelOrigin)) {
                    provisioningInjected = true
                    injectOneShotKeyProvisioning()
                }
            }

            override fun onReceivedError(
                view: WebView,
                request: WebResourceRequest,
                error: WebResourceError
            ) {
                if (request.isForMainFrame) {
                    errorDetail.text = error.description?.toString() ?: store.tunnelOrigin
                    errorOverlay.visibility = View.VISIBLE
                }
            }

            override fun onReceivedSslError(view: WebView, handler: SslErrorHandler, error: SslError) {
                handler.cancel()
                Toast.makeText(this@WorkspaceActivity, R.string.certificate_rejected, Toast.LENGTH_LONG).show()
                errorDetail.text = getString(R.string.certificate_rejected)
                errorOverlay.visibility = View.VISIBLE
            }

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val target = request.url
                if (sameOrigin(target.toString(), store.tunnelOrigin)) return false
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
        val probe = """
            (() => {
              const topbar = document.querySelector('.mobile-topbar') || document.querySelector('header');
              const meta = document.querySelector('meta[name="theme-color"]');
              const bg = topbar ? getComputedStyle(topbar).backgroundColor : '';
              if (bg && bg !== 'rgba(0, 0, 0, 0)' && bg !== 'transparent') return bg;
              if (meta && meta.content) return meta.content;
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

    /**
     * Device-accurate edge-to-edge inset handling:
     * - Top/sides respect both status bar and display cutout (notch/punch-hole).
     * - Bottom uses full IME height when keyboard is open; when closed, keeps only a compact
     *   gesture-pill clearance (max 10dp for gesture nav) or full 3-button nav height.
     * - Returns WindowInsets.CONSUMED so WebView does NOT double-apply env(safe-area-inset-*).
     */
    private fun applyDeviceInsets(root: View) {
        val gestureMaxPx = (10f * resources.displayMetrics.density).toInt()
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
                    nav.bottom in 1..gestureThresholdPx -> minOf(nav.bottom, gestureMaxPx)
                    else -> nav.bottom
                }
                view.setPadding(left, top, right, bottom)
                WindowInsets.CONSUMED
            } else {
                @Suppress("DEPRECATION")
                val bottom = if (insets.systemWindowInsetBottom in 1..gestureThresholdPx) {
                    minOf(insets.systemWindowInsetBottom, gestureMaxPx)
                } else {
                    insets.systemWindowInsetBottom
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

    /**
     * Provisions the staged root key into `lnk.tlbx.ai`'s IndexedDB (`tlbx-link` / `vault`)
     * as a non-extractable HKDF CryptoKey, then navigates to the selected machine.
     */
    private fun injectOneShotKeyProvisioning() {
        val script = """
            (async () => {
              try {
                const rawJson = window.$JS_BRIDGE_NAME && window.$JS_BRIDGE_NAME.consumePayload();
                if (!rawJson) return;
                const payload = JSON.parse(rawJson);
                const origin = location.origin;
                const b64 = payload.rootB64u.replace(/-/g, '+').replace(/_/g, '/');
                const pad = '='.repeat((4 - (b64.length % 4)) % 4);
                const bin = atob(b64 + pad);
                const rootBytes = new Uint8Array(bin.length);
                for (let i = 0; i < bin.length; i++) rootBytes[i] = bin.charCodeAt(i);
                const root = await crypto.subtle.importKey('raw', rootBytes, 'HKDF', false, ['deriveBits']);
                rootBytes.fill(0);
                const bits = await crypto.subtle.deriveBits(
                  { name: 'HKDF', hash: 'SHA-256', salt: new Uint8Array(0), info: new TextEncoder().encode('tlbx-link/v2/vault|' + origin) },
                  root,
                  256
                );
                const tokenBytes = new Uint8Array(bits);
                let tokenStr = '';
                for (let i = 0; i < tokenBytes.length; i++) tokenStr += String.fromCharCode(tokenBytes[i]);
                const vaultToken = btoa(tokenStr).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
                const db = await new Promise((resolve, reject) => {
                  const req = indexedDB.open('tlbx-link', 1);
                  req.onupgradeneeded = () => req.result.createObjectStore('vault');
                  req.onsuccess = () => resolve(req.result);
                  req.onerror = () => reject(req.error);
                });
                await new Promise((resolve, reject) => {
                  const tx = db.transaction('vault', 'readwrite');
                  const st = tx.objectStore('vault');
                  st.put({ version: 2, origin, root, vaultToken, devices: payload.devices || [] }, 'k:' + vaultToken);
                  if (payload.preferredDeviceId) {
                    st.put({ deviceId: payload.preferredDeviceId, vaultToken }, 'current');
                  }
                  tx.oncomplete = () => { db.close(); resolve(); };
                  tx.onerror = tx.onabort = () => { db.close(); reject(tx.error); };
                });
                if (navigator.storage && navigator.storage.persist) {
                  navigator.storage.persist().catch(() => {});
                }
                const nextPath = payload.preferredSlug ? ('/' + encodeURIComponent(payload.preferredSlug)) : '/';
                location.replace(origin + nextPath);
              } catch (e) {
                console.error('tlbx key provisioning failed', e);
              }
            })();
        """.trimIndent()
        webView.evaluateJavascript(script, null)
    }

    inner class KeyProvisionBridge {
        @JavascriptInterface
        fun consumePayload(): String? {
            val payload = pendingProvision ?: return null
            pendingProvision = null
            val b64u = LinkKeyCrypto.toBase64Url(payload.rootKeyBytes)
            payload.zero()
            return org.json.JSONObject().apply {
                put("rootB64u", b64u)
                put("devices", org.json.JSONArray(payload.devicesJson))
                if (payload.preferredDeviceId != null) put("preferredDeviceId", payload.preferredDeviceId)
                if (payload.preferredSlug != null) put("preferredSlug", payload.preferredSlug)
            }.toString()
        }
    }

    private fun updatePortalChrome(url: String?) {
        val path = runCatching { URI(url ?: return).path }.getOrNull().orEmpty()
        val isLandingPortal = path.isEmpty() || path == "/" || path.equals("/index.html", ignoreCase = true)
        portalSettingsPill.visibility = if (isLandingPortal) View.VISIBLE else View.GONE
        if (!isLandingPortal && sameOrigin(url, store.tunnelOrigin)) {
            val slug = path.trim('/').takeIf { it.isNotEmpty() && !it.contains('/') }
            if (slug != null) store.lastSlug = slug
        }
    }

    private fun openTunnelSetup() {
        startActivity(Intent(this, MainActivity::class.java).apply {
            putExtra(MainActivity.EXTRA_OPEN_SETUP, true)
            addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        })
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

    private fun sameOrigin(candidate: String?, configured: String): Boolean = runCatching {
        val left = URI(candidate ?: return false)
        val right = URI(configured)
        left.scheme.equals(right.scheme, ignoreCase = true) &&
            left.host.equals(right.host, ignoreCase = true) &&
            effectivePort(left) == effectivePort(right)
    }.getOrDefault(false)

    private fun effectivePort(uri: URI): Int = when {
        uri.port >= 0 -> uri.port
        uri.scheme.equals("https", ignoreCase = true) -> 443
        else -> 80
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

    override fun onSaveInstanceState(outState: Bundle) {
        webView.saveState(outState)
        super.onSaveInstanceState(outState)
    }

    override fun onStop() {
        backgroundedAt = System.currentTimeMillis()
        CookieManager.getInstance().flush()
        super.onStop()
    }

    override fun onStart() {
        super.onStart()
        if (backgroundedAt > 0) {
            backgroundedAt = 0
            webView.evaluateJavascript(
                "window.dispatchEvent(new Event('online'));window.dispatchEvent(new Event('focus'));",
                null
            )
            syncStatusBarColorFromPage()
        }
    }

    private fun handleBack() {
        if (webView.canGoBack()) {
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
        pendingProvision?.zero()
        pendingProvision = null
        fileChooserCallback?.onReceiveValue(null)
        fileChooserCallback = null
        pendingWebPermission?.deny()
        pendingWebPermission = null
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            (predictiveBackCallback as? android.window.OnBackInvokedCallback)?.let {
                onBackInvokedDispatcher.unregisterOnBackInvokedCallback(it)
            }
        }
        if (!isChangingConfigurations) webView.destroy()
        super.onDestroy()
    }

    companion object {
        private const val DEFAULT_CHROME_BG = 0xFF05070B.toInt()
        private const val JS_BRIDGE_NAME = "__tlbxAndroidProvision"
        private const val REQ_FILE_CHOOSER = 1001
        private const val REQ_WEB_PERMISSIONS = 1002
    }
}
