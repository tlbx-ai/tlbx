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
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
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
    private var homeView: ComputerHome? = null
    private val home: ComputerHome
        get() = homeView ?: ComputerHome(this).also {
            homeView = it
            content.addView(it.page.view)
        }
    private lateinit var workspace: WorkspaceView
    private var launchStartMs = 0L
    private var backgroundedAtMs = 0L
    private var browserPaused = false
    private lateinit var lock: AppLock
    private val pages = ArrayDeque<AppPage>()
    var pairing: Pairing? = null
        private set
    var feature: FoldingFeature? = null
        private set
    private var windowJob: Job? = null
    private var deferredInitPosted = false
    private var notifPermissionAsked = false
    private var pendingNotifClick: Pair<String, String>? = null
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
    private val pauseBrowser = Runnable {
        if (!resetting && !browserPaused && !isDestroyed && !WearVoiceRelay.isActive) {
            browserPaused = true
            browser.onPause()
        }
    }

    fun ensureWebViewRunningForWatch() {
        root.removeCallbacks(pauseBrowser)
        if (browserPaused && !isDestroyed && !resetting) {
            browserPaused = false
            browser.onResume()
        }
    }
    private val deferredStartInit = Runnable {
        if (isDestroyed || isFinishing) return@Runnable
        WearBridge.attach(this)
        if (windowJob == null) {
            windowJob = CoroutineScope(Dispatchers.Main.immediate).launch {
                WindowInfoTracker.getOrCreate(this@MainActivity).windowLayoutInfo(this@MainActivity).collect { layout ->
                    feature = layout.displayFeatures.filterIsInstance<FoldingFeature>().firstOrNull()
                    render()
                }
            }
        }
    }
    private val network = object : ConnectivityManager.NetworkCallback() {
        private var activeNetwork: Network? = null
        private var validated: Network? = null
        override fun onAvailable(network: Network) {
            val switched = activeNetwork != null && activeNetwork != network
            activeNetwork = network
            // A local, self-hosted Link may be reachable even without Internet validation.
            validated = null
            root.removeCallbacks(reconnect)
            root.postDelayed(reconnect, 1200)
            if (switched) {
                root.post {
                    if (!isDestroyed && started && viewing && !lock.covered && !resetting && !unavailable) {
                        Log.i("TlbxPerf", "network handoff -> tlbx-network-changed")
                        browser.evaluateJavascript("window.dispatchEvent(new CustomEvent('tlbx-network-changed'));", null)
                    }
                }
            }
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
        launchStartMs = SystemClock.elapsedRealtime()
        setTheme(R.style.AppTheme)
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) window.setDecorFitsSystemWindows(false)
        store = TunnelStore(this)
        root = FrameLayout(this)
        content = FrameLayout(this)
        root.addView(content)
        workspace = WorkspaceView(this, root)
        content.addView(workspace.view)
        lock = AppLock(this, root) { resumeContent() }
        installBrowser()
        setContentView(root)
        workspace.applyInsets()
        registerBack()
        pendingLaunch = if (savedInstanceState == null) intent else null
        protect()
        if (!store.locked && !lock.covered) {
            startInitialLoadIfNeeded()
        }
    }

    private fun startInitialLoadIfNeeded() {
        val launch = pendingLaunch
        val requested = launch?.dataString?.takeIf { TunnelStore.sameOrigin(it, store.serverOrigin) }
        val overview = launch?.getBooleanExtra("force_overview", false) == true
        if (overview) store.showComputers()
        if (!started || requested != null || overview) {
            clearPages()
            started = true
            managing = requested != null
            viewing = managing || store.targetUrl != store.overviewUrl
            val url = requested ?: store.targetUrl
            Log.i("TlbxPerf", "loadUrl($url) at +${SystemClock.elapsedRealtime() - launchStartMs}ms")
            browser.loadUrl(url)
            render()
        }
    }

    private fun installBrowser() {
        val adopted = HeadlessBrowserPool.takeForActivity(this, store.serverOrigin)
        if (adopted != null) {
            browser = adopted
            browserPaused = false
            workspace.attach(browser)
            started = true
            managing = false
            viewing = adopted.bridge.workspaceReady || adopted.bridge.lastPortalActive || store.targetUrl != store.overviewUrl
            adopted.bridge.lastTheme?.let { (top, bottom) -> workspace.theme(top, bottom) }
            Log.i("TlbxPerf", "Adopted live headless WebView at +${SystemClock.elapsedRealtime() - launchStartMs}ms (workspaceReady=${adopted.bridge.workspaceReady})")
            if (!viewing && adopted.bridge.ready) {
                home.update(adopted.bridge.lastConnections, false)
            }
            return
        }
        browser = LinkBrowser.create(applicationContext, store).apply { attachHost(this@MainActivity) }
        browserPaused = false
        workspace.attach(browser)
    }

    private fun disposeBrowser() {
        root.removeCallbacks(pauseBrowser)
        browserPaused = false
        workspace.detach(browser)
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
        root.removeCallbacks(pauseBrowser)
        val wasPaused = browserPaused
        if (browserPaused) {
            browserPaused = false
            browser.onResume()
        }
        val bgMs = if (backgroundedAtMs > 0L) SystemClock.elapsedRealtime() - backgroundedAtMs else 0L
        backgroundedAtMs = 0L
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
        } else if (wasPaused || bgMs > 3000L) {
            browser.evaluateJavascript("window.dispatchEvent(new Event('focus'));", null)
        } else if (browser.bridge.workspaceReady) {
            WearBridge.attach(this)
            browser.bridge.sendNotificationPermission(SessionNotifier.hasPermission(this))
        }
        if (launch?.action == "ai.tlbx.app.ACTION_TUNNEL_SETUP" ||
            launch?.getBooleanExtra("open_setup", false) == true) settings()
        consumeNotificationIntent(launch)
        WearBridge.consumeIntent(this, launch)
        render()
    }

    private fun consumeNotificationIntent(intent: Intent?) {
        val id = intent?.getStringExtra(SessionNotifier.EXTRA_NOTIFICATION_ID).orEmpty()
        val tag = intent?.getStringExtra(SessionNotifier.EXTRA_NOTIFICATION_TAG).orEmpty()
        if (id.isEmpty() && tag.isEmpty()) return
        if (bridge.workspaceReady) bridge.sendNotificationClick(id, tag)
        else pendingNotifClick = id to tag
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        pendingLaunch = intent
        if (!lock.covered && !resetting) resumeContent()
    }

    private fun render() {
        val top = pages.lastOrNull()
        val showHome = !viewing && top == null
        if (showHome) home.page.view.visible(true)
        else homeView?.page?.view?.visible(false)
        pages.forEach { it.view.visible(it === top) }
        workspace.show(managing, workspaceVisible)
        (top ?: homeView?.page)?.panes?.feature = feature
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
        homeView?.update(connections, false)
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
        if (!viewing) home.update(connections, false)
        render()
    }

    fun loading() {
        root.removeCallbacks(timeout)
        unavailable = false
        homeView?.update(emptyList(), false)
        pairing?.update()
        workspace.theme()
        root.postDelayed(timeout, 15000)
    }

    fun loaded(url: String?) {
        if (unavailable || resetting) return
        if (!TunnelStore.trusted(url, store.serverOrigin)) { linkFailed(); return }
        Log.i("TlbxPerf", "onPageFinished($url) at +${SystemClock.elapsedRealtime() - launchStartMs}ms")
        store.record(url)
        // A WebView without document-start support can still open Link explicitly.
        // Keep the native home, offline demo and settings reachable after returning.
        if (!bridge.supported) {
            root.removeCallbacks(timeout)
            if (viewing && !bridge.ready) {
                managing = true
                render()
            }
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
        SessionNotifier.cancelAll(this)
        HeadlessBrowserPool.shutdownHeadless(this)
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
    fun workspaceReady() {
        Log.i("TlbxPerf", "workspaceReady at +${SystemClock.elapsedRealtime() - launchStartMs}ms")
        workspace.update()
        bridge.sendNotificationPermission(SessionNotifier.hasPermission(this))
        pendingNotifClick?.let { (id, tag) ->
            pendingNotifClick = null
            bridge.sendNotificationClick(id, tag)
        }
        if (!SessionNotifier.hasPermission(this) && !notifPermissionAsked && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            notifPermissionAsked = true
            root.postDelayed({
                if (!isDestroyed && !isFinishing && !SessionNotifier.hasPermission(this)) {
                    requestNotificationPermission()
                }
            }, 1500L)
        }
    }
    fun perfMilestone(milestone: String, detail: String) {
        if (milestone.isBlank()) return
        Log.i("TlbxPerf", "$milestone($detail) at +${SystemClock.elapsedRealtime() - launchStartMs}ms")
    }
    fun showSessionNotification(id: String, tag: String, title: String, body: String, important: Boolean) {
        SessionNotifier.show(this, id, tag, title, body, important)
    }
    fun cancelSessionNotification(tag: String, id: String) {
        SessionNotifier.cancel(this, tag, id)
    }
    fun requestNotificationPermission() {
        if (SessionNotifier.hasPermission(this)) {
            bridge.sendNotificationPermission(true)
            return
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQUEST_NOTIFICATIONS)
        }
    }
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
            REQUEST_NOTIFICATIONS -> bridge.sendNotificationPermission(
                results.firstOrNull() == PackageManager.PERMISSION_GRANTED || SessionNotifier.hasPermission(this)
            )
            else -> super.onRequestPermissionsResult(requestCode, permissions, results)
        }
    }

    override fun onStart() {
        super.onStart()
        getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(network)
        root.removeCallbacks(deferredStartInit)
        if (deferredInitPosted) {
            deferredStartInit.run()
        } else {
            deferredInitPosted = true
            root.postDelayed(deferredStartInit, 400L)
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
        root.removeCallbacks(deferredStartInit)
        windowJob?.cancel()
        windowJob = null
        pairing?.stopCamera()
        backgroundedAtMs = SystemClock.elapsedRealtime()
        protect()
        if (!resetting && !browserPaused && !WearVoiceRelay.isActive) {
            root.removeCallbacks(pauseBrowser)
            root.postDelayed(pauseBrowser, BACKGROUND_PAUSE_DELAY_MS)
        }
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
        WearBridge.detach(this)
        root.removeCallbacks(timeout)
        dialog?.dismiss()
        pairing?.close()
        lock.close()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            (predictiveBack as? android.window.OnBackInvokedCallback)?.let {
                onBackInvokedDispatcher.unregisterOnBackInvokedCallback(it)
            }
        }
        if (!resetting) {
            workspace.detach(browser)
            if (!HeadlessBrowserPool.adoptFromActivity(this, browser)) {
                disposeBrowser()
            }
        }
        super.onDestroy()
    }

    companion object {
        private const val REQUEST_SCAN = 1003
        private const val REQUEST_NOTIFICATIONS = 1004
        private const val BACKGROUND_PAUSE_DELAY_MS = 180_000L
    }
}
