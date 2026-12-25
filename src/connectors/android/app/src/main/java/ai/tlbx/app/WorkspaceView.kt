package ai.tlbx.app

import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.widget.FrameLayout

/** Keep key actions out of the web editor and preserve its focus during a tap. */
internal class WorkspaceView(private val host: MainActivity, private val root: FrameLayout) : AppViews(host) {
    private var ime = false
    private var focused = false
    private var top = canvas
    private var bottom = canvas
    private val navigation = row().apply {
        item(button(R.string.return_computers, R.drawable.ic_back, plain = true) { host.computers() },
            width = 0, weight = 1f)
        item(icon(R.string.link_settings, R.drawable.ic_settings) { host.settings() }, width = dp(50))
        visible(false)
    }
    private val keys = row().apply {
        val actions = listOf("esc" to "Esc", "tab" to "Tab", "ctrlc" to "Ctrl C",
            "left" to "←", "up" to "↑", "down" to "↓", "right" to "→")
        for ((key, title) in actions) {
            item(button(R.string.command, plain = true) { host.bridge.sendKey(key) }.apply {
                text = title
                textSize = if (title.length == 1) 21f else 13f
                setPadding(0, 0, 0, 0)
                isFocusable = false
            }, width = 0, height = dp(46), weight = if (key == "ctrlc") 1.4f else 1f)
        }
        visible(false)
    }
    val view = column().apply {
        item(navigation)
        item(keys)
        setBackgroundColor(canvas)
    }

    fun attach(browser: LinkBrowser) {
        view.addView(browser, 1, android.widget.LinearLayout.LayoutParams(-1, 0, 1f))
        browser.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> update() }
    }

    fun detach(browser: LinkBrowser) {
        view.removeView(browser)
    }

    fun show(managing: Boolean, visible: Boolean) {
        navigation.visible(managing)
        view.importantForAccessibility = if (visible) View.IMPORTANT_FOR_ACCESSIBILITY_AUTO
            else View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS
        view.descendantFocusability = if (visible) FrameLayout.FOCUS_AFTER_DESCENDANTS
            else FrameLayout.FOCUS_BLOCK_DESCENDANTS
        // Restoring a workspace directly can leave Android's input connection on
        // the decor view even when the terminal's HTML editor already has focus.
        if (visible && !view.hasFocus()) host.browser.requestFocus()
        update()
    }

    fun focus(value: Boolean) {
        if (value == focused) return
        focused = value
        update()
    }

    fun theme(header: Int = canvas, footer: Int = canvas) {
        top = header or Color.BLACK
        bottom = footer or Color.BLACK
        keys.setBackgroundColor(bottom)
        for (i in 0 until keys.childCount) {
            (keys.getChildAt(i) as android.widget.Button).setTextColor(if (light(bottom)) canvas else accent)
        }
        update()
    }

    private fun light(color: Int) = Color.luminance(color) > 0.4f
    private var currentColors: Pair<Int, Int>? = null
    fun update() {
        val browser = host.browser
        val show = host.workspaceVisible && navigation.visibility != View.VISIBLE
        val header = if (show) top else canvas
        val footer = if (show) bottom else canvas
        if (header to footer != currentColors) {
            currentColors = header to footer
            root.background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                intArrayOf(header, header, footer, footer))
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val status = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                val nav = WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS
                host.window.insetsController?.setSystemBarsAppearance(
                    (if (light(header)) status else 0) or (if (light(footer)) nav else 0), status or nav)
            }
        }
        val nativeKeys = show && focused && ime && view.height > dp(128)
        keys.visible(nativeKeys)
        browser.bridge.update(Fold.inside(browser, host.feature), nativeKeys,
            show && ime && browser.height in 1 until dp(220))
    }

    @Suppress("DEPRECATION")
    fun applyInsets() {
        root.setOnApplyWindowInsetsListener { content, insets ->
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val safe = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                val keyboard = insets.getInsets(WindowInsets.Type.ime())
                ime = insets.isVisible(WindowInsets.Type.ime()) && keyboard.bottom > 0
                content.setPadding(safe.left, safe.top, safe.right, maxOf(safe.bottom, keyboard.bottom))
                update()
                WindowInsets.CONSUMED
            } else {
                ime = insets.systemWindowInsetBottom > dp(100)
                content.setPadding(insets.systemWindowInsetLeft, insets.systemWindowInsetTop,
                    insets.systemWindowInsetRight, insets.systemWindowInsetBottom)
                update()
                insets.consumeSystemWindowInsets()
            }
        }
        root.requestApplyInsets()
    }
}
