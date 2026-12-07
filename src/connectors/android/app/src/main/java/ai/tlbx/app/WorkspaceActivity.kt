package ai.tlbx.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.DownloadManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.net.Uri
import android.net.http.SslError
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.view.View
import android.view.WindowInsets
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
 * Full-screen browser shell for the provisioned tlbx Link tunnel.
 * Zero permanent native chrome — tlbx owns 100% of the viewport between system bars and IME.
 */
class WorkspaceActivity : Activity() {

    private lateinit var store: TunnelStore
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
        setContentView(R.layout.activity_workspace)

        store = TunnelStore(this)
        webView = findViewById(R.id.webview)
        portalSettingsPill = findViewById(R.id.btn_portal_settings)
        errorOverlay = findViewById(R.id.error_overlay)
        errorDetail = findViewById(R.id.error_detail)

        applySystemInsets(findViewById(R.id.workspace_root))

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
            // Load the tunnel origin first so IndexedDB provisioning runs on the exact origin.
            webView.loadUrl("${store.tunnelOrigin}/")
        } else if (savedInstanceState == null || webView.restoreState(savedInstanceState) == null) {
            webView.loadUrl(store.targetUrl())
        }
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun configureWebView() {
        webView.setBackgroundColor(getColor(R.color.bg_dark))
        webView.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            mediaPlaybackRequiresUserGesture = false
            loadWithOverviewMode = false
            useWideViewPort = true
            allowFileAccess = false
            allowContentAccess = true
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            safeBrowsingEnabled = true
            userAgentString = "$userAgentString tlbx-android/2.0"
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
                val intent = runCatching { fileChooserParams.createIntent() }.getOrElse {
                    Intent(Intent.ACTION_GET_CONTENT).apply {
                        addCategory(Intent.CATEGORY_OPENABLE)
                        type = "*/*"
                    }
                }
                return try {
                    @Suppress("DEPRECATION")
                    startActivityForResult(intent, REQ_FILE_CHOOSER)
                    true
                } catch (_: ActivityNotFoundException) {
                    fileChooserCallback = null
                    false
                }
            }

            override fun onPermissionRequest(request: PermissionRequest) {
                if (!sameOrigin(request.origin?.toString(), store.tunnelOrigin)) {
                    request.deny()
                    return
                }
                val wantsAudio = request.resources.contains(PermissionRequest.RESOURCE_AUDIO_CAPTURE)
                if (!wantsAudio) {
                    request.deny()
                    return
                }
                if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
                    request.grant(arrayOf(PermissionRequest.RESOURCE_AUDIO_CAPTURE))
                } else {
                    pendingWebPermission?.deny()
                    pendingWebPermission = request
                    requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), REQ_RECORD_AUDIO)
                }
            }
        }

        webView.webViewClient = object : WebViewClient() {
            override fun onPageStarted(view: WebView, url: String?, favicon: Bitmap?) {
                errorOverlay.visibility = View.GONE
            }

            override fun onPageFinished(view: WebView, url: String?) {
                updatePortalChrome(url)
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

    private fun applySystemInsets(root: View) {
        root.setOnApplyWindowInsetsListener { view, insets ->
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val bars = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.ime())
                view.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            } else {
                @Suppress("DEPRECATION")
                view.setPadding(
                    insets.systemWindowInsetLeft,
                    insets.systemWindowInsetTop,
                    insets.systemWindowInsetRight,
                    insets.systemWindowInsetBottom
                )
            }
            insets
        }
        root.requestApplyInsets()
    }

    @Deprecated("Handled via startActivityForResult without AndroidX dependency")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == REQ_FILE_CHOOSER) {
            val callback = fileChooserCallback
            fileChooserCallback = null
            val uris = WebChromeClient.FileChooserParams.parseResult(resultCode, data)
            callback?.onReceiveValue(uris)
            return
        }
        super.onActivityResult(requestCode, resultCode, data)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (requestCode == REQ_RECORD_AUDIO) {
            val pending = pendingWebPermission
            pendingWebPermission = null
            if (pending != null) {
                if (grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
                    pending.grant(arrayOf(PermissionRequest.RESOURCE_AUDIO_CAPTURE))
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
        private const val JS_BRIDGE_NAME = "__tlbxAndroidProvision"
        private const val REQ_FILE_CHOOSER = 1001
        private const val REQ_RECORD_AUDIO = 1002
    }
}
