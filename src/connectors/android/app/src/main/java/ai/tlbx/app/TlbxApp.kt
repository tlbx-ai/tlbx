package ai.tlbx.app

import android.annotation.SuppressLint
import android.app.Application
import androidx.webkit.Profile
import androidx.webkit.ProfileStore
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import androidx.webkit.WebViewOutcomeReceiver
import androidx.webkit.WebViewStartUpConfig
import androidx.webkit.WebViewStartUpResult
import androidx.webkit.WebViewStartupException
import java.util.concurrent.Executors

/**
 * Starts Chromium WebView initialization, renderer warmup, TLS preconnect, and native
 * shell cache RAM preloading before MainActivity.onCreate() so cold starts avoid
 * synchronous Chromium provider-load stalls on the UI thread.
 */
internal class TlbxApp : Application() {
    override fun onCreate() {
        super.onCreate()
        val origin = TunnelStore(this).serverOrigin
        // Kick off RAM preloading of cached lnk.tlbx.ai + workspace.lnk.tlbx.ai shell files.
        ShellAssetCache.get(this, origin)
        warmUpWebView(origin)
    }

    @SuppressLint("RequiresFeature", "ExperimentalApiUsage", "UnsafeOptInUsageError")
    private fun warmUpWebView(origin: String) {
        val bg = Executors.newSingleThreadExecutor { r ->
            Thread(r, "tlbx-wv-startup").apply { priority = Thread.MAX_PRIORITY }
        }
        val config = WebViewStartUpConfig.Builder(bg)
            .setShouldRunUiThreadStartUpTasks(true)
            .build()
        runCatching {
            WebViewCompat.startUpWebView(
                this,
                config,
                object : WebViewOutcomeReceiver<WebViewStartUpResult, WebViewStartupException> {
                    override fun onResult(result: WebViewStartUpResult) {
                        runCatching {
                            if (WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
                                val profile = ProfileStore.getInstance().getProfile(Profile.DEFAULT_PROFILE_NAME)
                                if (profile != null) {
                                    if (WebViewFeature.isFeatureSupported(WebViewFeature.WARM_UP_RENDERER_PROCESS)) {
                                        profile.warmUpRendererProcess()
                                    }
                                    if (WebViewFeature.isFeatureSupported(WebViewFeature.PRECONNECT)) {
                                        for (allowed in TunnelStore.allowedOrigins(origin)) {
                                            profile.preconnect(allowed)
                                        }
                                    }
                                }
                            }
                        }
                        bg.shutdown()
                    }

                    override fun onError(error: WebViewStartupException) {
                        bg.shutdown()
                    }
                },
            )
        }.onFailure { bg.shutdown() }
    }
}
