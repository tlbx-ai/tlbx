package ai.tlbx.app

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.util.Log
import android.view.View

/**
 * Owns a headless LinkBrowser instance when the Pixel Watch wakes the phone app in the background
 * (no Activity / no screen wakeup / zero BAL_BLOCK), and hands that exact live WebView instance
 * directly to MainActivity with zero reload when the user opens the phone app.
 */
internal object HeadlessBrowserPool {
    private const val TAG = "TlbxHeadless"
    private const val IDLE_SHUTDOWN_MS = 60_000L
    private const val ACTIVE_RETRY_MS = 30_000L

    private val mainHandler = Handler(Looper.getMainLooper())
    @Volatile
    private var browser: LinkBrowser? = null
    private var appContext: Context? = null

    private val idleShutdown = Runnable {
        val ctx = appContext ?: return@Runnable
        if (WearVoiceRelay.isActive || PhoneRecordingUploader.isUploading) {
            scheduleIdleShutdown(ctx, ACTIVE_RETRY_MS)
            return@Runnable
        }
        shutdownHeadless(ctx)
    }

    val isRunningHeadless: Boolean get() = browser != null

    /** Ensures a live LinkBrowser exists for Watch actions without launching MainActivity. */
    fun wakeForWatch(context: Context) {
        val app = context.applicationContext
        if (!TunnelStore(app).watchBackgroundWake) return
        appContext = app
        mainHandler.post {
            val active = WearBridge.currentActiveBrowser()
            if (active != null) {
                active.host?.ensureWebViewRunningForWatch() ?: run {
                    active.onResume()
                    active.resumeTimers()
                    scheduleIdleShutdown(app, IDLE_SHUTDOWN_MS)
                }
                return@post
            }

            Log.i(TAG, "Starting headless LinkBrowser for Pixel Watch background request")
            startForegroundServiceSafe(app)

            val store = TunnelStore(app)
            val created = LinkBrowser.create(app, store).apply {
                // Give Chromium a minimal layout box so WebRTC / JS timers are never throttled.
                val spec = View.MeasureSpec.makeMeasureSpec(1, View.MeasureSpec.EXACTLY)
                measure(spec, spec)
                layout(0, 0, 1, 1)
                onHeadlessFailed = {
                    Log.w(TAG, "Headless LinkBrowser failed to load ${store.targetUrl}")
                    WearBridge.onHeadlessLoadFailed()
                }
                onHeadlessRendererStopped = {
                    Log.w(TAG, "Headless LinkBrowser renderer stopped")
                    shutdownHeadless(app)
                }
            }
            browser = created
            WearBridge.attachHeadless(created)
            created.onResume()
            created.resumeTimers()
            created.loadUrl(store.targetUrl)
            scheduleIdleShutdown(app, IDLE_SHUTDOWN_MS)
        }
    }

    /** Extends the headless idle window whenever Watch traffic occurs. */
    fun touchActivity(context: Context) {
        val app = context.applicationContext
        appContext = app
        mainHandler.post {
            if (browser != null) {
                scheduleIdleShutdown(app, IDLE_SHUTDOWN_MS)
            }
        }
    }

    /**
     * Hands the live headless LinkBrowser directly to MainActivity (zero reload, zero reconnect).
     * Must be called on the main thread from MainActivity.installBrowser().
     */
    fun takeForActivity(activity: MainActivity, expectedOrigin: String): LinkBrowser? {
        val current = browser ?: return null
        if (current.origin != expectedOrigin) {
            shutdownHeadless(activity.applicationContext)
            return null
        }
        mainHandler.removeCallbacks(idleShutdown)
        browser = null
        current.attachHost(activity)
        WearHeadlessBridgeService.stop(activity.applicationContext)
        Log.i(TAG, "Handed off live headless LinkBrowser to MainActivity (workspaceReady=${current.bridge.workspaceReady})")
        return current
    }

    /**
     * Reverse handoff: if MainActivity is destroyed while Watch Voice or recording upload is active,
     * keep the live LinkBrowser alive headlessly instead of dropping the active session.
     */
    fun adoptFromActivity(activity: MainActivity, activeBrowser: LinkBrowser): Boolean {
        if (!WearVoiceRelay.isActive && !PhoneRecordingUploader.isUploading) return false
        val app = activity.applicationContext
        appContext = app
        activeBrowser.detachHost(activity)
        val spec = View.MeasureSpec.makeMeasureSpec(1, View.MeasureSpec.EXACTLY)
        activeBrowser.measure(spec, spec)
        activeBrowser.layout(0, 0, 1, 1)
        activeBrowser.onHeadlessFailed = { WearBridge.onHeadlessLoadFailed() }
        activeBrowser.onHeadlessRendererStopped = { shutdownHeadless(app) }
        browser = activeBrowser
        WearBridge.attachHeadless(activeBrowser)
        startForegroundServiceSafe(app)
        activeBrowser.onResume()
        activeBrowser.resumeTimers()
        scheduleIdleShutdown(app, IDLE_SHUTDOWN_MS)
        Log.i(TAG, "Adopted live LinkBrowser from closing MainActivity for active Watch session")
        return true
    }

    fun shutdownHeadless(context: Context) {
        val app = context.applicationContext
        mainHandler.post {
            mainHandler.removeCallbacks(idleShutdown)
            val current = browser
            browser = null
            if (current != null) {
                WearBridge.detachHeadless(current)
                try {
                    current.dispose()
                } catch (_: Throwable) {
                    // ignore WebView dispose edge cases
                }
                Log.i(TAG, "Shut down idle headless LinkBrowser")
            }
            WearHeadlessBridgeService.stop(app)
        }
    }

    private fun scheduleIdleShutdown(app: Context, delayMs: Long) {
        appContext = app
        mainHandler.removeCallbacks(idleShutdown)
        mainHandler.postDelayed(idleShutdown, delayMs)
    }

    private fun startForegroundServiceSafe(app: Context) {
        try {
            val intent = Intent(app, WearHeadlessBridgeService::class.java)
                .setAction(WearHeadlessBridgeService.ACTION_START)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                app.startForegroundService(intent)
            } else {
                app.startService(intent)
            }
        } catch (t: Throwable) {
            // Even if Android temporarily restricts background FGS start, the in-process headless
            // WebView still executes inside the GMS WearableListenerService wakeup window.
            Log.w(TAG, "Could not elevate WearHeadlessBridgeService to foreground: ${t.message}")
        }
    }
}

/**
 * Lightweight on-demand foreground service that keeps the headless LinkBrowser and WebRTC/Voice
 * transport alive while the phone is locked in the user's pocket, then stops automatically on idle
 * or immediately when MainActivity takes handoff of the live WebView.
 */
internal class WearHeadlessBridgeService : Service() {
    private var wakeLock: PowerManager.WakeLock? = null

    override fun onCreate() {
        super.onCreate()
        ensureChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }

        val notif = buildNotification()
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
            } else {
                startForeground(NOTIF_ID, notif)
            }
        } catch (t: Throwable) {
            Log.w(TAG, "startForeground failed: ${t.message}")
            stopSelf()
            return START_NOT_STICKY
        }

        acquireWakeLock()
        if (!HeadlessBrowserPool.isRunningHeadless) {
            stopSelf()
        }
        return START_NOT_STICKY
    }

    override fun onTimeout(startId: Int, fgsType: Int) {
        // Respect Android 15+ dataSync FGS time limit cleanly.
        HeadlessBrowserPool.shutdownHeadless(applicationContext)
        stopSelf()
    }

    override fun onDestroy() {
        releaseWakeLock()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun acquireWakeLock() {
        if (wakeLock?.isHeld == true) return
        try {
            val pm = getSystemService(PowerManager::class.java)
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "tlbx:wear-headless").apply {
                setReferenceCounted(false)
                acquire(10 * 60 * 1000L)
            }
        } catch (_: Throwable) {
            // ignore wake lock failure
        }
    }

    private fun releaseWakeLock() {
        try {
            if (wakeLock?.isHeld == true) wakeLock?.release()
        } catch (_: Throwable) {
            // ignore
        } finally {
            wakeLock = null
        }
    }

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val nm = getSystemService(NotificationManager::class.java)
        if (nm.getNotificationChannel(CHANNEL_ID) != null) return
        val ch = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.watch_bg_channel),
            NotificationManager.IMPORTANCE_MIN,
        ).apply {
            setShowBadge(false)
            enableLights(false)
            enableVibration(false)
        }
        nm.createNotificationChannel(ch)
    }

    private fun buildNotification(): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            901,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Notification.Builder(this, CHANNEL_ID)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
        }
        return builder
            .setSmallIcon(R.drawable.ic_monitor)
            .setContentTitle(getString(R.string.watch_bg_notif_title))
            .setContentText(getString(R.string.watch_bg_notif_text))
            .setContentIntent(openIntent)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .build()
    }

    companion object {
        private const val TAG = "TlbxHeadlessSvc"
        private const val CHANNEL_ID = "tlbx_watch_bridge"
        private const val NOTIF_ID = 4102
        const val ACTION_START = "ai.tlbx.app.WEAR_HEADLESS_START"
        const val ACTION_STOP = "ai.tlbx.app.WEAR_HEADLESS_STOP"

        fun stop(context: Context) {
            try {
                context.applicationContext.stopService(Intent(context.applicationContext, WearHeadlessBridgeService::class.java))
            } catch (_: Throwable) {
                // ignore
            }
        }
    }
}
