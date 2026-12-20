package ai.tlbx.app

import android.text.Editable
import android.text.InputFilter
import android.text.InputType
import android.text.TextWatcher
import android.util.Base64
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.FrameLayout
import org.json.JSONObject

private const val LINK_URL_SCOPE = "__link_url__"

/** Check pairing QR URL (/c/... or /p/...), Recovery Kit (tlbx-s3-...), or legacy invite (tlbx-i3-...). */
private fun invitationScope(token: String, origin: String): String? = runCatching {
    fun decode(value: String) = JSONObject(String(Base64.decode(value, Base64.URL_SAFE), Charsets.UTF_8))
    if (token.length >= 16384) return null
    if (token.startsWith("https://", ignoreCase = true)) {
        val uri = java.net.URI.create(token)
        val normalized = TunnelStore.normalizeOrigin(token)
        val path = uri.rawPath.orEmpty()
        if (normalized == origin && (path.startsWith("/c/") || path.startsWith("/p/"))) {
            return LINK_URL_SCOPE
        }
        return null
    }
    if (token.startsWith("tlbx-s3-")) {
        val envelope = decode(token.removePrefix("tlbx-s3-"))
        if (envelope.getInt("v") != 3 || envelope.getString("origin") != origin) return null
        return envelope.getString("scopeId").takeIf { it.isNotBlank() }
    }
    if (!token.startsWith("tlbx-i3-")) return null
    val envelope = decode(token.removePrefix("tlbx-i3-"))
    if (envelope.getInt("v") != 3 || envelope.getString("origin") != origin) return null
    val grant = decode(envelope.getString("grant"))
    if (grant.getString("kind") != "browser" ||
        grant.getDouble("expiresAt") <= System.currentTimeMillis() / 1000.0) return null
    envelope.getString("scopeId").takeIf { it.isNotBlank() }
}.getOrNull()

internal class Pairing(private val host: MainActivity) : AppViews(host) {
    private val error = text(R.string.bad_invite, 15, danger).apply { visible(false) }
    private val input = field(R.string.paste_invitation).apply {
        inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD or
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        imeOptions = EditorInfo.IME_ACTION_GO or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
        importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        isSaveEnabled = false
        filters = arrayOf(InputFilter.LengthFilter(16384))
        setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_GO) { join(); true } else false
        }
    }
    private val scan = button(R.string.scan_qr, R.drawable.ic_qr) {
        input.dismissKeyboard()
        host.startScanner()
    }
    private val preview = FrameLayout(ctx).apply {
        contentDescription = string(R.string.scan_invitation)
        visible(false)
    }
    private val cameraError = column().apply {
        item(text(R.string.camera_error, 15, danger))
        item(button(R.string.open_settings, plain = true) { host.appSettings() })
        visible(false)
    }
    private val send = button(R.string.connect, filled = true) { join() }
    private val offline = column().apply {
        item(text(R.string.unavailable, 15, secondary))
        item(button(R.string.retry, plain = true) { host.retry() })
    }
    private val instructions = column(22).apply {
        item(text(R.string.how_to_connect, 23, primary, true))
        item(text(R.string.connect_steps, 17, secondary), 12)
        item(button(R.string.set_up, plain = true) { host.support() }, 8)
    }
    private val form = column(22).apply {
        item(offline)
        item(scan)
        item(preview, height = dp(260))
        item(cameraError, 10)
        item(input, 16)
        item(error, 10)
        item(send, 16)
    }
    val page = page(R.string.connect_computer, FoldPanes(ctx, instructions, form),
        start = icon(R.string.cancel, R.drawable.ic_close) { host.closePage() })
    private var scanner: InvitationScanner? = null
    private var joining = false
    private val timeout = Runnable { joined(false) }

    init {
        input.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) {
                error.visible(false)
                update()
            }
        })
        update()
    }

    fun update() {
        offline.visible(host.unavailable)
        send.isEnabled = !joining && host.bridge.ready && !input.text.isNullOrBlank()
        send.alpha = if (send.isEnabled || joining) 1f else 0.55f
        send.setText(if (joining) R.string.connecting else R.string.connect)
        input.isEnabled = !joining
        scan.isEnabled = !joining
    }

    fun camera(allowed: Boolean) {
        stopCamera()
        cameraError.visible(!allowed)
        if (!allowed) return
        val view = InvitationScanner(ctx) { key ->
            stopCamera()
            if (key == null) {
                cameraError.visible(true)
            } else {
                val scope = invitationScope(key, host.store.serverOrigin)
                if (scope == LINK_URL_SCOPE) {
                    host.openPairingUrl(key.trim())
                } else {
                    input.setText(if (scope != null) key else "")
                    error.visible(scope == null)
                }
            }
        }
        scanner = view
        preview.addView(view)
        preview.visible(true)
        scan.visible(false)
    }

    fun stopCamera(): Boolean {
        val active = scanner ?: return false
        active.close()
        scanner = null
        preview.removeAllViews()
        preview.visible(false)
        scan.visible(true)
        return true
    }

    private fun join() {
        if (!send.isEnabled) return
        stopCamera()
        val key = input.text.toString().trim()
        val scope = invitationScope(key, host.store.serverOrigin)
        if (scope == null) {
            error.visible(true)
            return
        }
        if (scope == LINK_URL_SCOPE) {
            input.dismissKeyboard()
            host.openPairingUrl(key)
            return
        }
        input.dismissKeyboard()
        joining = true
        update()
        host.bridge.join(key, scope)
        send.postDelayed(timeout, 25000)
    }

    fun joined(ok: Boolean) {
        if (!joining) return
        joining = false
        send.removeCallbacks(timeout)
        input.setText("")
        error.visible(!ok)
        if (ok) host.closePage()
    }

    fun close() {
        send.removeCallbacks(timeout)
        stopCamera()
        input.setText("")
    }
}
