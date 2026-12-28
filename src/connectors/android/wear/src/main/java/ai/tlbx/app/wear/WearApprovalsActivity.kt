package ai.tlbx.app.wear

import android.app.Activity
import android.os.Bundle
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.LinearLayout
import android.widget.Toast

/** Displays pending Elevated and ACP agent approvals with one-tap Approve / Deny from the Pixel Watch. */
internal class WearApprovalsActivity : Activity() {
    private lateinit var ui: WearUi
    private lateinit var content: LinearLayout
    private val listener: (WearState) -> Unit = { render(it) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ui = WearUi(this)
        val (scroll, list) = ui.scrollContainer()
        content = list
        setContentView(scroll)
    }

    override fun onStart() {
        super.onStart()
        WearStateStore.addListener(listener)
        render(WearStateStore.load(this))
        WearPhoneClient.requestRefresh(this)
    }

    override fun onStop() {
        WearStateStore.removeListener(listener)
        super.onStop()
    }

    private fun render(state: WearState) {
        content.removeAllViews()
        with(ui) {
            content.addItem(
                label(getString(R.string.approvals_title), 14f, amberColor, bold = true, maxLines = 1, center = true)
            )
            if (state.approvals.isEmpty()) {
                content.addItem(
                    card().apply {
                        addItem(label(getString(R.string.no_pending_approvals), 12.5f, textSecondary, maxLines = 2, center = true))
                    },
                    topDp = 12,
                )
            } else {
                for (item in state.approvals) {
                    content.addItem(
                        card(amberBgColor, amberColor).apply {
                            addItem(label(item.label.ifBlank { "tlbx" }, 11f, amberColor, bold = true, maxLines = 1))
                            if (item.purpose.isNotBlank()) {
                                addItem(label(item.purpose, 12.5f, textPrimary, bold = true, maxLines = 3), topDp = 3)
                            }
                            if (item.command.isNotBlank() && item.command != item.purpose) {
                                addItem(label(item.command, 10.5f, textSecondary, maxLines = 2), topDp = 3)
                            }
                            if (item.requiresPassword || !item.canApprove) {
                                addItem(
                                    label(
                                        if (item.requiresPassword) getString(R.string.approval_password_on_phone)
                                        else getString(R.string.approval_handle_on_phone),
                                        10.5f,
                                        textSecondary,
                                        maxLines = 2,
                                    ),
                                    topDp = 5,
                                )
                                addItem(
                                    pillButton(
                                        getString(R.string.open_on_phone),
                                        fill = elevatedColor,
                                        textColor = actionColor,
                                        stroke = borderColor,
                                    ) {
                                        WearPhoneClient.openOnPhone(this@WearApprovalsActivity) { ok ->
                                            toast(if (ok) R.string.opening_on_phone else R.string.phone_unreachable)
                                        }
                                    },
                                    topDp = 8,
                                )
                            } else {
                                val buttons = LinearLayout(this@WearApprovalsActivity).apply {
                                    orientation = LinearLayout.HORIZONTAL
                                }
                                buttons.addView(
                                    pillButton(
                                        getString(R.string.approve_btn),
                                        fill = onlineColor,
                                        textColor = 0xFF06160B.toInt(),
                                        sizeSp = 11f,
                                        hPadDp = 6,
                                        minHeightDp = 34,
                                    ) {
                                        WearPhoneClient.decideApproval(this@WearApprovalsActivity, item, true) { ok ->
                                            toast(if (ok) R.string.approved_sent else R.string.phone_unreachable)
                                        }
                                    },
                                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginEnd = dp(4) },
                                )
                                buttons.addView(
                                    pillButton(
                                        getString(R.string.deny_btn),
                                        fill = dangerBgColor,
                                        textColor = dangerColor,
                                        stroke = dangerColor,
                                        sizeSp = 11f,
                                        hPadDp = 6,
                                        minHeightDp = 34,
                                    ) {
                                        WearPhoneClient.decideApproval(this@WearApprovalsActivity, item, false) { ok ->
                                            toast(if (ok) R.string.denied_sent else R.string.phone_unreachable)
                                        }
                                    },
                                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(4) },
                                )
                                addItem(buttons, topDp = 8)
                            }
                        },
                        topDp = 8,
                    )
                }
            }
            content.addItem(
                pillButton(
                    "↻ ${getString(R.string.sync_now)}",
                    fill = elevatedColor,
                    textColor = textPrimary,
                    stroke = borderColor,
                ) { WearPhoneClient.requestRefresh(this@WearApprovalsActivity) },
                topDp = 10,
                sideInsetDp = 14,
            )
        }
    }

    private fun toast(resId: Int) = runOnUiThread {
        Toast.makeText(this, resId, Toast.LENGTH_SHORT).show()
    }
}
