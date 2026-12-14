package ai.tlbx.app

import android.content.res.ColorStateList
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.ImageView

internal class ComputerHome(private val host: MainActivity) : AppViews(host) {
    private val computers = column(24, center = true)
    private val unavailable = column().apply {
        item(text(R.string.unavailable, 15, secondary))
        item(button(R.string.retry, plain = true) { host.retry() })
        visible(false)
    }
    private val actions = column(24).apply {
        item(unavailable)
        item(button(R.string.connect_computer, R.drawable.ic_plus, filled = true) { host.pair() })
        item(button(R.string.explore_demo, R.drawable.ic_demo) { host.demo() }, 12)
        item(text(R.string.demo_detail, 14, secondary), 14)
        item(row().apply {
            item(button(R.string.privacy, plain = true) { host.privacy() }, width = 0, weight = 1f)
            item(button(R.string.manage_link, plain = true) { host.manage() }, width = 0, weight = 1.4f)
        }, 12)
    }
    val page = page(R.string.app_name, FoldPanes(ctx, computers, actions, center = true),
        end = icon(R.string.settings, R.drawable.ic_settings) { host.settings() })
    private var connections: List<Connection>? = null

    init { update(emptyList(), false) }

    fun update(groups: List<Connection>, failed: Boolean) {
        unavailable.visible(failed)
        if (connections == groups) return
        connections = groups
        computers.removeAllViews()
        if (groups.isEmpty()) {
            computers.item(ImageView(ctx).apply {
                setImageResource(R.mipmap.ic_launcher)
                importantForAccessibility = ImageView.IMPORTANT_FOR_ACCESSIBILITY_NO
            }, width = dp(84), height = dp(84))
            computers.item(text(R.string.workspace_title, 32, primary, true), 20)
            computers.item(text(R.string.workspace_subtitle, 17, secondary), 14)
            return
        }
        computers.item(text(R.string.computers, 30, primary, true))
        for (group in groups) {
            computers.item(row().apply {
                item(label(group.name, 18, primary, true), width = 0, weight = 1f)
                item(icon(R.string.remove_connection, R.drawable.ic_remove) {
                    host.confirm(R.string.remove_prompt, R.string.recovery_key, R.string.remove) {
                        host.bridge.action(group.scope, null)
                    }
                }, width = dp(48))
            }, 12)
            if (group.computers.isEmpty()) computers.item(text(R.string.no_computers, 15, secondary))
            group.computers.forEach { computer ->
                computers.item(row().apply {
                    setBackgroundResource(R.drawable.bg_card)
                    setPadding(dp(16), dp(14), dp(16), dp(14))
                    item(ImageView(ctx).apply {
                        setImageResource(R.drawable.ic_monitor)
                        imageTintList = ColorStateList.valueOf(if (computer.online) accent else secondary)
                    }, width = dp(26), height = dp(26))
                    item(column().apply {
                        setPadding(dp(14), 0, 0, 0)
                        item(label(computer.name, 17, primary, true))
                        val status = string(if (computer.online) R.string.online else R.string.offline)
                        item(label(listOf(status, computer.platform).filter(String::isNotBlank).joinToString(" · "),
                            14, if (computer.online) success else secondary), 4)
                    }, width = 0, weight = 1f)
                    if (computer.online) {
                        isFocusable = true
                        foreground = ctx.obtainStyledAttributes(intArrayOf(android.R.attr.selectableItemBackground))
                            .let { array -> try { array.getDrawable(0) } finally { array.recycle() } }
                        setOnClickListener { host.connect(group.scope, computer.node) }
                    }
                }, 8)
            }
        }
    }
}
