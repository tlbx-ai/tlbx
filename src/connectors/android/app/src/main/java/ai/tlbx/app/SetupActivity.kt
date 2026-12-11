package ai.tlbx.app

import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.view.View
import android.view.WindowInsets
import android.webkit.CookieManager
import android.webkit.WebStorage
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import android.widget.Toast

/**
 * Minimal Link (v3) settings screen — reachable from the app icon shortcut or error screen.
 * Scope enrollment and PQ-hardened key management happen directly inside `lnk.tlbx.ai`.
 */
class SetupActivity : Activity() {

    private lateinit var store: TunnelStore
    private lateinit var serverInput: EditText
    private lateinit var statusText: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(R.style.AppTheme)
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
        }

        store = TunnelStore(this)
        setContentView(R.layout.activity_main)

        serverInput = findViewById(R.id.edit_tunnel_server)
        statusText = findViewById(R.id.text_status)
        applySystemInsets(findViewById(R.id.setup_root))

        serverInput.setText(store.serverOrigin)

        findViewById<Button>(R.id.btn_open_link).setOnClickListener { saveAndOpen(forceOverview = false) }
        findViewById<Button>(R.id.btn_open_overview).setOnClickListener { saveAndOpen(forceOverview = true) }
        findViewById<Button>(R.id.btn_reset_tunnel).setOnClickListener { confirmReset() }
    }

    private fun applySystemInsets(root: View) {
        val baseLeft = root.paddingLeft
        val baseTop = root.paddingTop
        val baseRight = root.paddingRight
        val baseBottom = root.paddingBottom
        root.setOnApplyWindowInsetsListener { view, insets ->
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val bars = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.ime())
                view.setPadding(
                    baseLeft + bars.left,
                    baseTop + bars.top,
                    baseRight + bars.right,
                    baseBottom + bars.bottom
                )
            } else {
                @Suppress("DEPRECATION")
                view.setPadding(
                    baseLeft + insets.systemWindowInsetLeft,
                    baseTop + insets.systemWindowInsetTop,
                    baseRight + insets.systemWindowInsetRight,
                    baseBottom + insets.systemWindowInsetBottom
                )
            }
            insets
        }
        root.requestApplyInsets()
    }

    private fun saveAndOpen(forceOverview: Boolean) {
        val origin = try {
            TunnelStore.normalizeOrigin(serverInput.text.toString())
        } catch (err: IllegalArgumentException) {
            showStatus(err.message ?: getString(R.string.invalid_server_url))
            return
        }
        showStatus(null)
        if (origin != store.serverOrigin) {
            store.lastPath = null
        }
        store.serverOrigin = origin
        serverInput.setText(origin)

        startActivity(Intent(this, MainActivity::class.java).apply {
            putExtra(MainActivity.EXTRA_FORCE_OVERVIEW, forceOverview)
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

    private fun confirmReset() {
        AlertDialog.Builder(this)
            .setTitle(R.string.reset_confirm_title)
            .setMessage(R.string.reset_confirm_body)
            .setNegativeButton(android.R.string.cancel, null)
            .setPositiveButton(R.string.reset_confirm_action) { _, _ ->
                store.clear()
                WebStorage.getInstance().deleteAllData()
                CookieManager.getInstance().removeAllCookies(null)
                CookieManager.getInstance().flush()
                Toast.makeText(this, R.string.reset_done, Toast.LENGTH_SHORT).show()
                saveAndOpen(forceOverview = true)
            }
            .show()
    }

    private fun showStatus(message: String?) {
        if (message.isNullOrBlank()) {
            statusText.visibility = View.GONE
            statusText.text = ""
        } else {
            statusText.text = message
            statusText.visibility = View.VISIBLE
        }
    }

    companion object {
        const val ACTION_TUNNEL_SETUP = "ai.tlbx.app.ACTION_TUNNEL_SETUP"
        const val EXTRA_OPEN_SETUP = "open_setup"
    }
}
