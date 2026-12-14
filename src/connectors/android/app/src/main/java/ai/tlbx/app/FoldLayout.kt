package ai.tlbx.app

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.ScrollView
import androidx.window.layout.FoldingFeature
import kotlin.math.min
import kotlin.math.roundToInt

internal fun Context.dp(value: Int) = (value * resources.displayMetrics.density).roundToInt()

/** WindowManager reports physical pixels in the activity window, including zero-width creases.
 * Intersect in window coordinates, after system bars, the toolbar and the IME have taken space. */
internal data class Fold(val axis: String, val start: Int, val end: Int, val extent: Int) {
    companion object {
        fun inside(view: View, feature: FoldingFeature?): Fold? {
            if (feature == null || view.width == 0 || view.height == 0) return null
            val bounds = feature.bounds
            val vertical = feature.orientation == FoldingFeature.Orientation.VERTICAL
            val origin = IntArray(2)
            view.getLocationInWindow(origin)
            val extent = if (vertical) view.width else view.height
            val start = if (vertical) bounds.left - origin[0] else bounds.top - origin[1]
            val end = if (vertical) bounds.right - origin[0] else bounds.bottom - origin[1]
            if (end <= 0 || start >= extent) return null
            if (!feature.isSeparating && feature.occlusionType != FoldingFeature.OcclusionType.FULL) {
                return Fold("flat", 0, 0, extent)
            }
            return Fold(if (vertical) "vertical" else "horizontal", start.coerceAtLeast(0), end.coerceAtMost(extent), extent)
        }
    }
}

/** Two independently scrollable regions on the inner screen. In compact mode either stack
 * the sections in one scroll view or select a tab. Never reparent the active editor. */
@SuppressLint("ViewConstructor") // Built with already mounted content, never inflated.
internal class FoldPanes(
    context: Context,
    private val first: View,
    second: View,
    private val tabs: View? = null,
    private val center: Boolean = false
) : FrameLayout(context) {
    private val lower = LinearLayout(context).apply {
        orientation = LinearLayout.VERTICAL
        gravity = if (center) Gravity.CENTER_VERTICAL else Gravity.TOP
        addView(second, LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT)
    }
    private val leading = pane(first)
    val trailing = pane(lower)
    var feature: FoldingFeature? = null
        set(value) {
            field = value
            arrange()
        }
    var selectedSecond = false
        set(value) {
            field = value
            arrange()
        }

    init {
        addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> arrange() }
    }

    private fun pane(content: View) = ScrollView(context).also { scroll ->
        scroll.isFillViewport = center
        scroll.addView(content, LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT)
        addView(scroll)
    }

    private fun arrange() {
        if (width <= 0 || height <= 0) return
        val available = Rect(0, 0, width, height)
        val a = Rect(available)
        val b = Rect(available)
        val fold = Fold.inside(this, feature)
        val split = when (fold?.axis) {
            "vertical" -> {
                a.right = fold.start
                b.left = fold.end
                min(a.width(), b.width()) >= context.dp(270)
            }
            "horizontal" -> {
                a.bottom = fold.start
                b.top = fold.end
                min(a.height(), b.height()) >= context.dp(150)
            }
            else -> {
                a.right = width / 2
                b.left = a.right
                // A wide landscape window can use both columns without any hinge controls.
                width >= context.dp(if (fold?.axis == "flat") 540 else 720)
            }
        }
        if (!split && fold != null && fold.axis != "flat") {
            available.set(if (a.width() * a.height() >= b.width() * b.height()) a else b)
        }
        if (tabs == null) {
            val parent: ViewGroup = if (split) leading else lower
            if (first.parent !== parent) {
                (first.parent as ViewGroup).removeView(first)
                parent.addView(first, 0, ViewGroup.LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT))
            }
        } else {
            tabs.visibility = if (split) GONE else VISIBLE
        }
        leading.visibility = if (split || (tabs != null && !selectedSecond)) VISIBLE else GONE
        trailing.visibility = if (split || tabs == null || selectedSecond) VISIBLE else GONE
        place(leading, if (split) a else available, wide = split && tabs != null && fold?.axis == "horizontal")
        place(trailing, if (split) b else available)
    }

    private fun place(view: View, area: Rect, wide: Boolean = false) {
        val width = min(area.width(), context.dp(if (wide) 920 else 560))
        val left = area.centerX() - width / 2
        val old = view.layoutParams as LayoutParams
        if (old.width == width && old.height == area.height() &&
            old.leftMargin == left && old.topMargin == area.top) return
        view.layoutParams = LayoutParams(width, area.height(), Gravity.TOP or Gravity.LEFT).apply {
            leftMargin = left
            topMargin = area.top
        }
    }
}
