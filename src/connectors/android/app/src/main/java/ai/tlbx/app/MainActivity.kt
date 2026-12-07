package ai.tlbx.app

import android.app.Activity
import android.app.AlertDialog
import android.content.ClipboardManager
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.view.View
import android.view.WindowInsets
import android.webkit.CookieManager
import android.webkit.WebStorage
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import java.util.concurrent.Executors

class MainActivity : Activity() {

    private lateinit var store: TunnelStore
    private lateinit var tunnelInput: EditText
    private lateinit var keyInput: EditText
    private lateinit var statusText: TextView
    private lateinit var verifyButton: Button
    private lateinit var openWorkspaceButton: Button
    private lateinit var resetButton: Button
    private lateinit var machinesCard: View
    private lateinit var machinesList: LinearLayout

    private val executor = Executors.newSingleThreadExecutor()
    private var verifiedOrigin: String? = null
    private var verifiedRootKey: ByteArray? = null
    private var verifiedDevices: List<TunnelDevice> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(R.style.AppTheme)
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
        }

        store = TunnelStore(this)
        val explicitSetup = intent?.action == ACTION_TUNNEL_SETUP ||
            intent?.getBooleanExtra(EXTRA_OPEN_SETUP, false) == true
        if (savedInstanceState == null && !explicitSetup && store.isProvisioned) {
            openWorkspace(finishCurrent = true)
            return
        }

        setContentView(R.layout.activity_main)

        tunnelInput = findViewById(R.id.edit_tunnel_server)
        keyInput = findViewById(R.id.edit_link_key)
        statusText = findViewById(R.id.text_status)
        verifyButton = findViewById(R.id.btn_verify_key)
        openWorkspaceButton = findViewById(R.id.btn_open_workspace)
        resetButton = findViewById(R.id.btn_reset_tunnel)
        machinesCard = findViewById(R.id.machines_card)
        machinesList = findViewById(R.id.machines_list)

        applySystemInsets(findViewById(R.id.setup_root))

        tunnelInput.setText(store.tunnelOrigin)
        findViewById<Button>(R.id.btn_paste_key).setOnClickListener { pasteKeyFromClipboard() }
        verifyButton.setOnClickListener { verifyAndListMachines() }
        openWorkspaceButton.setOnClickListener { openWorkspace(finishCurrent = true) }
        resetButton.setOnClickListener { confirmReset() }

        updateExistingTunnelUi()
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        updateExistingTunnelUi()
    }

    override fun onResume() {
        super.onResume()
        updateExistingTunnelUi()
    }

    override fun onDestroy() {
        clearVerifiedKey()
        executor.shutdownNow()
        super.onDestroy()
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

    private fun updateExistingTunnelUi() {
        val provisioned = store.isProvisioned
        openWorkspaceButton.visibility = if (provisioned) View.VISIBLE else View.GONE
        resetButton.visibility = if (provisioned) View.VISIBLE else View.GONE
    }

    private fun pasteKeyFromClipboard() {
        val clipboard = getSystemService(CLIPBOARD_SERVICE) as? ClipboardManager
        val text = clipboard?.primaryClip?.getItemAt(0)?.coerceToText(this)?.toString()?.trim()
        if (text.isNullOrEmpty()) {
            Toast.makeText(this, R.string.clipboard_empty, Toast.LENGTH_SHORT).show()
            return
        }
        keyInput.setText(text)
        keyInput.setSelection(text.length)
        showStatus(null)
    }

    private fun verifyAndListMachines() {
        val origin = try {
            LinkKeyCrypto.normalizeTunnelOrigin(tunnelInput.text.toString())
        } catch (err: IllegalArgumentException) {
            showStatus(err.message ?: "Invalid tunnel server")
            return
        }
        tunnelInput.setText(origin)

        val rootKey = try {
            LinkKeyCrypto.parseRootKey(keyInput.text.toString())
        } catch (err: IllegalArgumentException) {
            showStatus(err.message ?: "Invalid Link key")
            return
        }

        showStatus(null)
        verifyButton.isEnabled = false
        verifyButton.setText(R.string.btn_verifying)
        machinesCard.visibility = View.GONE

        executor.execute {
            try {
                val devices = TunnelClient.fetchVaultDevices(origin, rootKey)
                runOnUiThread {
                    if (isFinishing || isDestroyed) {
                        rootKey.fill(0)
                        return@runOnUiThread
                    }
                    verifyButton.isEnabled = true
                    verifyButton.setText(R.string.btn_verify_key)
                    clearVerifiedKey()
                    verifiedOrigin = origin
                    verifiedRootKey = rootKey
                    verifiedDevices = devices

                    if (devices.size == 1 && devices[0].online) {
                        provisionAndOpen(origin, rootKey, devices, devices[0])
                    } else {
                        renderVerifiedMachines(origin, devices)
                    }
                }
            } catch (err: Exception) {
                rootKey.fill(0)
                runOnUiThread {
                    if (isFinishing || isDestroyed) return@runOnUiThread
                    verifyButton.isEnabled = true
                    verifyButton.setText(R.string.btn_verify_key)
                    showStatus(err.message ?: "Could not verify key against $origin")
                }
            }
        }
    }

    private fun renderVerifiedMachines(origin: String, devices: List<TunnelDevice>) {
        machinesList.removeAllViews()
        machinesCard.visibility = View.VISIBLE

        if (devices.isEmpty()) {
            machinesList.addView(TextView(this).apply {
                text = getString(R.string.no_machines_found)
                setTextColor(getColor(R.color.text_secondary))
                textSize = 13f
            })
            machinesList.addView(Button(this).apply {
                text = getString(R.string.provision_without_machine)
                isAllCaps = false
                setTextColor(getColor(android.R.color.white))
                setBackgroundResource(R.drawable.bg_btn_primary)
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    dp(44)
                ).apply { topMargin = dp(12) }
                setOnClickListener {
                    val key = verifiedRootKey ?: return@setOnClickListener
                    provisionAndOpen(origin, key, emptyList(), null)
                }
            })
            return
        }

        devices.sortedByDescending { it.online }.forEachIndexed { idx, device ->
            val stateLabel = if (device.online) getString(R.string.machine_online) else getString(R.string.machine_offline)
            val bullet = if (device.online) "●" else "○"
            val row = Button(this).apply {
                text = "$bullet  ${device.name}   ($stateLabel)"
                isAllCaps = false
                textAlignment = View.TEXT_ALIGNMENT_VIEW_START
                setPadding(dp(14), dp(10), dp(14), dp(10))
                setTextColor(
                    if (device.online) getColor(R.color.text_primary)
                    else getColor(R.color.text_secondary)
                )
                setBackgroundResource(if (device.online) R.drawable.bg_btn_primary else R.drawable.bg_btn_secondary)
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply {
                    if (idx > 0) topMargin = dp(8)
                }
                setOnClickListener {
                    val key = verifiedRootKey ?: return@setOnClickListener
                    provisionAndOpen(origin, key, verifiedDevices, device)
                }
            }
            machinesList.addView(row)
        }
    }

    private fun provisionAndOpen(
        origin: String,
        rootKey: ByteArray,
        devices: List<TunnelDevice>,
        selected: TunnelDevice?
    ) {
        PendingKeyProvisioning.stage(origin, rootKey, devices, selected)
        store.tunnelOrigin = origin
        store.isProvisioned = true
        store.lastSlug = selected?.linkSlug
        keyInput.text.clear()
        clearVerifiedKey()
        machinesCard.visibility = View.GONE
        openWorkspace(finishCurrent = true)
    }

    private fun openWorkspace(finishCurrent: Boolean = false) {
        startActivity(Intent(this, WorkspaceActivity::class.java))
        if (finishCurrent) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                overrideActivityTransition(OVERRIDE_TRANSITION_OPEN, 0, 0)
            } else {
                @Suppress("DEPRECATION")
                overridePendingTransition(0, 0)
            }
            finish()
        }
    }

    private fun confirmReset() {
        AlertDialog.Builder(this)
            .setTitle(R.string.reset_confirm_title)
            .setMessage(R.string.reset_confirm_body)
            .setNegativeButton(android.R.string.cancel, null)
            .setPositiveButton(R.string.reset_confirm_action) { _, _ ->
                PendingKeyProvisioning.clear()
                clearVerifiedKey()
                store.clear()
                WebStorage.getInstance().deleteAllData()
                CookieManager.getInstance().removeAllCookies(null)
                CookieManager.getInstance().flush()
                machinesCard.visibility = View.GONE
                keyInput.text.clear()
                updateExistingTunnelUi()
                Toast.makeText(this, R.string.reset_done, Toast.LENGTH_SHORT).show()
            }
            .show()
    }

    private fun clearVerifiedKey() {
        verifiedRootKey?.fill(0)
        verifiedRootKey = null
        verifiedOrigin = null
        verifiedDevices = emptyList()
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

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    companion object {
        const val ACTION_TUNNEL_SETUP = "ai.tlbx.app.ACTION_TUNNEL_SETUP"
        const val EXTRA_OPEN_SETUP = "open_setup"
    }
}
