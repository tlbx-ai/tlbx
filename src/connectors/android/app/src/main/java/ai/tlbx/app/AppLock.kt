package ai.tlbx.app

import android.app.KeyguardManager
import android.hardware.biometrics.BiometricManager.Authenticators
import android.hardware.biometrics.BiometricPrompt
import android.os.Build
import android.os.CancellationSignal
import android.provider.Settings
import android.content.Intent
import android.view.Gravity
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.ScrollView

/** Only Android handles biometrics and credentials. Cover the activity before leaving
 * it, and keep the overlay in place after cancellation or an unsuccessful prompt. */
internal class AppLock(
    private val host: MainActivity,
    private val root: FrameLayout,
    private val unlocked: () -> Unit
) : AppViews(host) {
    private val guard = host.getSystemService(KeyguardManager::class.java)
    private val shield = ScrollView(host).apply {
        isFillViewport = true
        isClickable = true
        isFocusableInTouchMode = true
        setBackgroundColor(canvas)
    }
    private var completion: (() -> Unit)? = null
    private var cancellation: CancellationSignal? = null
    private var autoPrompt = false
    private var lastUnlockedAtMs: Long = 0L
    val covered get() = shield.parent != null

    fun protect() {
        secureWindow()
        if (!host.store.locked || covered) return
        val graceMs = host.store.lockGraceSeconds * 1000L
        if (lastUnlockedAtMs > 0L && graceMs > 0L && (android.os.SystemClock.elapsedRealtime() - lastUnlockedAtMs) < graceMs) {
            return
        }
        host.currentFocus?.dismissKeyboard()
        root.addView(shield)
        shield.requestFocus()
        autoPrompt = completion == null
        render()
    }

    private fun render() {
        shield.removeAllViews()
        shield.addView(column(24, true).apply {
            gravity = Gravity.CENTER
            item(text(R.string.app_name, 30, primary, true).apply { gravity = Gravity.CENTER })
            if (guard.isDeviceSecure) {
                item(button(R.string.unlock, filled = true) { authenticate {} }, 24)
            } else {
                item(text(R.string.lock_required, 16, secondary), 16)
                item(button(R.string.open_settings) { host.startActivity(Intent(Settings.ACTION_SECURITY_SETTINGS)) }, 16)
            }
        })
    }

    fun secureWindow() {
        val flag = WindowManager.LayoutParams.FLAG_SECURE
        if (host.store.locked || host.pairing != null) host.window.addFlags(flag)
        else host.window.clearFlags(flag)
    }

    fun resume() {
        if (!covered) return
        render()
        if (autoPrompt && completion == null) {
            autoPrompt = false
            authenticate {}
        }
    }

    fun toggle(done: () -> Unit) {
        if (covered) return
        authenticate {
            host.store.locked = !host.store.locked
            secureWindow()
            done()
        }
    }

    @Suppress("DEPRECATION")
    private fun authenticate(done: () -> Unit) {
        if (completion != null) return
        if (!guard.isDeviceSecure) {
            host.toast(R.string.lock_required)
            return
        }
        completion = done
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val signal = CancellationSignal()
                cancellation = signal
                BiometricPrompt.Builder(host)
                    .setTitle(string(R.string.unlock))
                    .setAllowedAuthenticators(Authenticators.BIOMETRIC_STRONG or Authenticators.DEVICE_CREDENTIAL)
                    .build().authenticate(signal, host.mainExecutor, object : BiometricPrompt.AuthenticationCallback() {
                        override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) = complete(true)
                        override fun onAuthenticationError(errorCode: Int, errString: CharSequence) = complete(false)
                    })
            } else {
                val intent = requireNotNull(guard.createConfirmDeviceCredentialIntent(string(R.string.unlock), null))
                host.startActivityForResult(intent, REQUEST_UNLOCK)
            }
        }.onFailure {
            complete(false)
            host.toast(R.string.lock_required)
        }
    }

    fun complete(success: Boolean) {
        val callback = completion ?: return
        completion = null
        cancellation = null
        if (!success || host.isDestroyed || host.isFinishing) return
        lastUnlockedAtMs = android.os.SystemClock.elapsedRealtime()
        callback()
        if (covered) {
            root.removeView(shield)
            unlocked()
        }
    }

    fun close() {
        completion = null
        cancellation?.cancel()
    }

    companion object { const val REQUEST_UNLOCK = 1004 }
}
