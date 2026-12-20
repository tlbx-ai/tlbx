package ai.tlbx.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.webkit.CookieManager
import android.webkit.WebStorage
import android.widget.FrameLayout
import android.widget.Toast
import androidx.webkit.WebStorageCompat
import androidx.webkit.WebViewFeature
import androidx.window.layout.FoldingFeature
import androidx.window.layout.WindowInfoTracker
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

internal class MainActivity : Activity() {
    lateinit var store: TunnelStore
        private set
    lateinit var browser: LinkBrowser
        private set
    val bridge get() = browser.bridge
    private lateinit var root: FrameLayout
    private lateinit var content: FrameLayout
    private lateinit var home: ComputerHome
    private lateinit var workspace: WorkspaceView
    private lateinit var lock: AppLock
    private val pages = ArrayDeque<AppPage>()
    var pairing: Pairing? = null
        private set
    var feature: FoldingFeature? = null
        private set
    private var windowJob: Job? = null
    private var predictiveBack: Any? = null
    private var dialog: AlertDialog? = null
    private var started = false
    private var pendingLaunch: Intent? = null
    private var viewing = false
    private var managing = false
    private var resetting = false
    var unavailable = false
        private set
    val workspaceVisible get() = viewing && pages.isEmpty() && !lock.covered && !resetting
    private val timeout = Runnable { if (!bridge.ready && !managing && !viewing) linkFailed() }
    private val reconnect = Runnable {
        if (windowJob != null && unavailable && !lock.covered && !resetting) retry()
    }
    private val network = object : ConnectivityManager.NetworkCallback() {
        private var validated: Network? = null
        override fun onAvailable(network: Network) {
            // A local, self-hosted Link may be reachable even without Internet validation.
            validated = null
            root.removeCallbacks(reconnect)
            root.postDelayed(reconnect, 1200)
        }
        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
            if (network != validated && capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)) {
                validated = network
                root.removeCallbacks(reconnect)
                root.post(reconnect)
            }
        }
    }

    @Suppress("DEPRECATION")
    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(R.style.AppTheme)
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) window.setDecorFitsSystemWindows(false)
        store = TunnelStore(this)
        root = FrameLayout(this)
        content = FrameLayout(this)
        root.addView(content)
        workspace = WorkspaceView(this, root)
        content.addView(workspace.view)
        home = ComputerHome(this)
        content.addView(home.page.view)
        lock = AppLock(this, root) { resumeContent() }
        installBrowser()
        setContentView(root)
        workspace.applyInsets()
        registerBack()
        pendingLaunch = if (savedInstanceState == null) intent else null
        protect()
    }

    private fun installBrowser() {
        browser = LinkBrowser(this)
        workspace.attach(browser)
    }

    private fun disposeBrowser() {
        workspace.view.removeView(browser)
        browser.dispose()
    }

    private fun protect() {
        if (store.locked) {
            dialog?.dismiss()
            content.visibility = View.INVISIBLE
        }
        lock.protect()
    }

    private fun resumeContent() {
        content.visibility = View.VISIBLE
        browser.onResume()
        val launch = pendingLaunch
        pendingLaunch = null
        val requested = launch?.dataString?.takeIf { TunnelStore.sameOrigin(it, store.serverOrigin) }
        val overview = launch?.getBooleanExtra("force_overview", false) == true
        if (overview) store.showComputers()
        if (!started || requested != null || overview) {
            clearPages()
            started = true
            managing = requested != null
            viewing = managing || store.targetUrl != store.overviewUrl
            browser.loadUrl(requested ?: store.targetUrl)
        } else if (unavailable) {
            retry()
        } else {
            browser.evaluateJavascript(
                "window.dispatchEvent(new Event('online'));window.dispatchEvent(new Event('focus'));", null)
        }
        if (launch?.action == "ai.tlbx.app.ACTION_TUNNEL_SETUP" ||
            launch?.getBooleanExtra("open_setup", false) == true) settings()
        render()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        pendingLaunch = intent
        if (!lock.covered && !resetting) resumeContent()
    }

    private fun render() {
        val top = pages.lastOrNull()
        home.page.view.visible(!viewing && top == null)
        pages.forEach { it.view.visible(it === top) }
        workspace.show(managing, workspaceVisible)
        (top ?: home.page).panes.feature = feature
        lock.secureWindow()
    }

    private fun push(page: AppPage) {
        if (lock.covered || resetting) return
        currentFocus?.dismissKeyboard()
        pages.addLast(page)
        content.addView(page.view)
        render()
        page.view.requestFocus()
    }

    fun closePage() {
        if (pages.isEmpty()) return
        currentFocus?.dismissKeyboard()
        val page = pages.removeLast()
        if (page === pairing?.page) {
            pairing?.close()
            pairing = null
        }
        content.removeView(page.view)
        render()
    }

    private fun clearPages() {
        while (pages.isNotEmpty()) closePage()
    }

    fun settings() {
        if (pages.isEmpty() && !lock.covered) push(LinkSettings(this).settings())
    }
    fun privacy() = push(LinkSettings(this).privacy())
    fun demo() = push(DemoWorkspace(this) { closePage() }.page)
    fun pair() {
        if (!bridge.supported) { manage(); return }
        val screen = Pairing(this)
        pairing = screen
        push(screen.page)
    }

    fun startScanner() {
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            pairing?.camera(true)
        } else requestPermissions(arrayOf(Manifest.permission.CAMERA), REQUEST_SCAN)
    }

    fun toggleLock(done: () -> Unit) = lock.toggle(done)

    fun confirm(title: Int, message: Int, accept: Int, action: () -> Unit) {
        dialog?.dismiss()
        dialog = AlertDialog.Builder(this).setTitle(title).setMessage(message)
            .setNegativeButton(R.string.cancel, null)
            .setPositiveButton(accept) { _, _ -> if (!lock.covered) action() }.show()
    }

    fun joined(ok: Boolean) { pairing?.joined(ok) }
    fun connect(scope: String, node: String) {
        if (!bridge.ready) { retry(); return }
        bridge.action(scope, node)
    }

    fun portalChanged(connections: List<Connection>, active: Boolean) {
        root.removeCallbacks(timeout)
        unavailable = false
        home.update(connections, false)
        pairing?.update()
        if (active) managing = false
        val next = active || managing
        if (viewing != next) {
            viewing = next
            if (!next) {
                currentFocus?.dismissKeyboard()
                workspace.theme()
            }
        }
        render()
    }

    fun loading() {
        root.removeCallbacks(timeout)
        unavailable = false
        home.update(emptyList(), false)
        pairing?.update()
        workspace.theme()
        root.postDelayed(timeout, 15000)
    }

    fun loaded(url: String?) {
        if (unavailable || resetting) return
        if (!TunnelStore.trusted(url, store.serverOrigin)) { linkFailed(); return }
        store.record(url)
        // A WebView without document-start support can still open Link explicitly.
        // Keep the native home, offline demo and settings reachable after returning.
        if (!bridge.supported) root.removeCallbacks(timeout)
        if (viewing && !bridge.ready) {
            managing = true
            render()
        }
    }

    fun linkFailed() {
        if (resetting) return
        root.removeCallbacks(timeout)
        bridge.reset()
        unavailable = true
        managing = false
        viewing = false
        home.update(emptyList(), true)
        pairing?.joined(false)
        pairing?.update()
        render()
    }

    fun rendererStopped() {
        disposeBrowser()
        installBrowser()
        linkFailed()
    }

    fun retry() {
        if (!resetting) browser.loadUrl(store.targetUrl)
    }

    fun computers() {
        clearPages()
        managing = false
        viewing = false
        store.showComputers()
        browser.loadUrl(store.overviewUrl)
        render()
    }

    fun manage(server: String = store.serverOrigin) {
        clearPages()
        if (server != store.serverOrigin) {
            disposeBrowser()
            store.serverOrigin = server
            installBrowser()
        }
        managing = true
        viewing = true
        store.showComputers()
        browser.loadUrl(store.overviewUrl)
        render()
    }

    fun openPairingUrl(url: String) {
        if (!TunnelStore.sameOrigin(url, store.serverOrigin)) return
        clearPages()
        managing = true
        viewing = true
        browser.loadUrl(url)
        render()
    }

    fun resetLink() {
        if (resetting) return
        resetting = true
        root.removeCallbacks(timeout)
        clearPages()
        disposeBrowser()
        home.update(emptyList(), false)
        val finishReset = Runnable {
            if (!isDestroyed && !isFinishing) {
                store.serverOrigin = TunnelStore.DEFAULT_LINK_ORIGIN
                installBrowser()
                resetting = false
                computers()
            }
        }
        val storage = WebStorage.getInstance()
        if (WebViewFeature.isFeatureSupported(WebViewFeature.DELETE_BROWSING_DATA)) {
            WebStorageCompat.deleteBrowsingData(storage, finishReset)
        } else {
            storage.deleteAllData()
            CookieManager.getInstance().removeAllCookies { finishReset.run() }
        }
    }

    fun terminalFocus(active: Boolean) = workspace.focus(active)
    fun workspaceReady() = workspace.update()
    fun theme(top: Int, bottom: Int) = workspace.theme(top, bottom)
    fun toast(message: Int) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()

    fun support() = openBrowser("https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_SUPPORT.md")

    fun appSettings() {
        startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")))
    }

    fun openBrowser(url: String) {
        val uri = Uri.parse(url)
        if (uri.scheme !in setOf("https", "http", "mailto", "tel")) return
        try {
            startActivity(Intent(Intent.ACTION_VIEW, uri).addCategory(Intent.CATEGORY_BROWSABLE))
        } catch (_: ActivityNotFoundException) {
            toast(R.string.no_app_for_link)
        }
    }

    @Deprecated("Compatibility path for document selection and Android 8–10 credentials")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        when (requestCode) {
            LinkBrowser.REQUEST_FILE -> browser.files(resultCode, data)
            AppLock.REQUEST_UNLOCK -> lock.complete(resultCode == RESULT_OK)
            else -> super.onActivityResult(requestCode, resultCode, data)
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, results: IntArray) {
        when (requestCode) {
            REQUEST_SCAN -> if (!lock.covered) pairing?.camera(results.firstOrNull() == PackageManager.PERMISSION_GRANTED)
            LinkBrowser.REQUEST_MEDIA -> browser.grantMedia()
            else -> super.onRequestPermissionsResult(requestCode, permissions, results)
        }
    }

    override fun onStart() {
        super.onStart()
        getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(network)
        windowJob = CoroutineScope(Dispatchers.Main.immediate).launch {
            WindowInfoTracker.getOrCreate(this@MainActivity).windowLayoutInfo(this@MainActivity).collect { layout ->
                feature = layout.displayFeatures.filterIsInstance<FoldingFeature>().firstOrNull()
                render()
            }
        }
        if (!lock.covered && !resetting) resumeContent()
    }

    override fun onResume() {
        super.onResume()
        if (lock.covered) lock.resume()
        else if (pendingLaunch != null && !resetting) resumeContent()
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        root.requestApplyInsets()
        root.post { if (!isDestroyed) render() }
    }

    override fun onStop() {
        getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(network)
        root.removeCallbacks(reconnect)
        windowJob?.cancel()
        windowJob = null
        pairing?.stopCamera()
        protect()
        if (!resetting) browser.onPause()
        CookieManager.getInstance().flush()
        super.onStop()
    }

    private fun handleBack() {
        when {
            lock.covered -> moveTaskToBack(true)
            resetting -> return
            pairing?.stopCamera() == true -> return
            pages.isNotEmpty() -> closePage()
            viewing && !managing && browser.canGoBack() -> browser.goBack()
            viewing -> computers()
            else -> finish()
        }
    }

    private fun registerBack() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val callback = android.window.OnBackInvokedCallback { handleBack() }
            predictiveBack = callback
            onBackInvokedDispatcher.registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT, callback)
        }
    }

    @SuppressLint("GestureBackNavigation")
    @Deprecated("Handled by OnBackInvokedDispatcher from Android 13")
    override fun onBackPressed() = handleBack()

    override fun onDestroy() {
        root.removeCallbacks(timeout)
        dialog?.dismiss()
        pairing?.close()
        lock.close()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            (predictiveBack as? android.window.OnBackInvokedCallback)?.let {
                onBackInvokedDispatcher.unregisterOnBackInvokedCallback(it)
            }
        }
        if (!resetting) disposeBrowser()
        super.onDestroy()
    }

    companion object { private const val REQUEST_SCAN = 1003 }
}
