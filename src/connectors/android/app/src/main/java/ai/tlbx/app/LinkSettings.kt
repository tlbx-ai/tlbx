package ai.tlbx.app

import android.text.InputType
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.EditorInfo
import android.widget.Switch

internal class LinkSettings(private val host: MainActivity) : AppViews(host) {
    private val address = field(R.string.link_server).apply {
        inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
        setText(host.store.serverOrigin)
        imeOptions = EditorInfo.IME_ACTION_GO
        setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_GO) { openLink(); true } else false
        }
    }

    private fun openLink() {
        val server = runCatching { TunnelStore.normalizeOrigin(address.text.toString()) }.getOrNull()
        if (server == null) address.error = string(R.string.invalid_server)
        else host.manage(server)
    }

    fun settings(): AppPage {
        val controls = column(20).apply {
            item(button(R.string.show_computers, R.drawable.ic_monitor) { host.computers() })
            item(card().apply {
                item(text(R.string.privacy_security, 18, primary, true))
                item(Switch(ctx).apply {
                    setText(R.string.lock_app)
                    textSize = 16f
                    minHeight = dp(52)
                    isChecked = host.store.locked
                    setOnClickListener {
                        isChecked = host.store.locked
                        host.toggleLock { isChecked = host.store.locked }
                    }
                }, 8)
                item(text(R.string.lock_detail, 14, secondary))
                val graceOptions = intArrayOf(0, 60, 300, 900)
                fun graceLabel(sec: Int) = when (sec) {
                    0 -> string(R.string.grace_immediate)
                    300 -> string(R.string.grace_5m)
                    900 -> string(R.string.grace_15m)
                    else -> string(R.string.grace_1m)
                }
                val graceBtn = button(R.string.lock_grace, plain = true) {}
                graceBtn.text = "${string(R.string.lock_grace)}: ${graceLabel(host.store.lockGraceSeconds)}"
                graceBtn.setOnClickListener {
                    val idx = graceOptions.indexOf(host.store.lockGraceSeconds).let { if (it < 0) 1 else it }
                    val next = graceOptions[(idx + 1) % graceOptions.size]
                    host.store.lockGraceSeconds = next
                    graceBtn.text = "${string(R.string.lock_grace)}: ${graceLabel(next)}"
                }
                item(graceBtn, 4)
                if (host.bridge.canRevoke) {
                    item(button(R.string.revoke_ai, plain = true) { host.bridge.revoke() }, 6)
                }
                item(button(R.string.privacy, plain = true) { host.privacy() })
            }, 16)
        }
        val server = column(20).apply {
            item(card().apply {
                item(text(R.string.watch_title, 18, primary, true))
                val watchStatus = text(R.string.watch_checking, 14, secondary)
                item(watchStatus, 6)
                WearBridge.queryConnectedWatch(ctx) { name ->
                    watchStatus.text = if (name != null) {
                        ctx.getString(R.string.watch_connected, name)
                    } else {
                        string(R.string.watch_disconnected)
                    }
                }
                item(button(R.string.watch_sync_now, plain = true) {
                    if (host.bridge.workspaceReady) host.bridge.watchRefresh()
                    else WearBridge.republishCached(ctx)
                    host.toast(R.string.watch_synced)
                }, 8)
                item(Switch(ctx).apply {
                    setText(R.string.watch_bg_wake)
                    textSize = 15f
                    minHeight = dp(48)
                    isChecked = host.store.watchBackgroundWake
                    setOnCheckedChangeListener { _, checked ->
                        host.store.watchBackgroundWake = checked
                        if (!checked) HeadlessBrowserPool.shutdownHeadless(ctx)
                    }
                }, 4)
                item(text(R.string.watch_bg_wake_detail, 13, secondary))
            })
            item(card().apply {
                item(text(R.string.link_server, 18, primary, true))
                item(address, 14)
                item(button(R.string.open_link, filled = true) { openLink() }, 12)
            }, 16)
            item(button(R.string.reset_link, plain = true) {
                host.confirm(R.string.reset_link, R.string.reset_confirm, R.string.reset) { host.resetLink() }
            }.apply { setTextColor(danger) }, 14)
            item(button(R.string.support, plain = true) { host.support() })
            val version = ctx.packageManager.getPackageInfo(ctx.packageName, 0).versionName.orEmpty()
            item(row().apply {
                item(text(R.string.version, 14, secondary), width = 0, weight = 1f)
                item(label(version, 14, secondary), width = WRAP_CONTENT)
            }, 10)
        }
        return page(R.string.link_settings, FoldPanes(ctx, controls, server),
            start = icon(R.string.close, R.drawable.ic_close) { host.closePage() })
    }

    private fun section(title: Int, body: Int) = column().apply {
        item(text(title, 19, primary, true))
        item(text(body, 16, secondary), 8)
    }

    fun privacy(): AppPage {
        val local = column(22).apply {
            item(section(R.string.on_device, R.string.on_device_body))
            item(text(R.string.disconnect_detail, 16, secondary), 8)
            item(section(R.string.link_computer, R.string.link_computer_body), 20)
            item(section(R.string.connection_data, R.string.connection_data_body), 20)
        }
        val remote = column(22).apply {
            item(section(R.string.ai_providers, R.string.ai_providers_body))
            item(section(R.string.camera_mic, R.string.camera_mic_body), 20)
            item(button(R.string.website_privacy, plain = true) { host.openBrowser("https://tlbx.ai/privacy") }, 16)
            item(button(R.string.support, plain = true) { host.support() })
        }
        return page(R.string.privacy, FoldPanes(ctx, local, remote),
            start = icon(R.string.back, R.drawable.ic_back) { host.closePage() })
    }
}
