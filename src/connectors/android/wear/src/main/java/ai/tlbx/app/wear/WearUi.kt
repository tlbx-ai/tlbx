package ai.tlbx.app.wear

import android.app.Activity
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView

/** Lightweight dark UI helpers tailored for round Wear OS displays (Pixel Watch). */
internal open class WearUi(protected val activity: Activity) {
    val bgColor = 0xFF0D1117.toInt()
    val surfaceColor = 0xFF161B22.toInt()
    val elevatedColor = 0xFF1F2630.toInt()
    val borderColor = 0xFF30363D.toInt()
    val accentColor = 0xFF388BFD.toInt()
    val onlineColor = 0xFF3FB950.toInt()
    val actionColor = 0xFF8EB5FF.toInt()
    val textPrimary = 0xFFE6EDF3.toInt()
    val textSecondary = 0xFFA5AFBE.toInt()
    val amberColor = 0xFFF0B429.toInt()
    val amberBgColor = 0xFF2D2108.toInt()
    val dangerColor = 0xFFFF9292.toInt()
    val dangerBgColor = 0xFF4A1D1D.toInt()

    fun dp(value: Int): Int =
        TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), activity.resources.displayMetrics).toInt()

    fun scrollContainer(): Pair<ScrollView, LinearLayout> {
        val scroll = ScrollView(activity).apply {
            setBackgroundColor(bgColor)
            isFillViewport = true
            isVerticalScrollBarEnabled = false
        }
        val list = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            // Generous vertical insets keep top & bottom items comfortably inside round bezels.
            setPadding(dp(18), dp(28), dp(18), dp(40))
        }
        scroll.addView(list, MATCH_PARENT, WRAP_CONTENT)
        return scroll to list
    }

    fun card(bg: Int = surfaceColor, stroke: Int = borderColor): LinearLayout = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        background = roundedRect(bg, stroke, dp(14))
        setPadding(dp(12), dp(10), dp(12), dp(10))
    }

    fun roundedRect(fill: Int, stroke: Int? = null, radiusPx: Int = dp(14)): GradientDrawable =
        GradientDrawable().apply {
            setColor(fill)
            cornerRadius = radiusPx.toFloat()
            if (stroke != null) setStroke(dp(1), stroke)
        }

    fun label(
        text: CharSequence,
        sizeSp: Float = 13f,
        color: Int = textPrimary,
        bold: Boolean = false,
        maxLines: Int = 3,
        center: Boolean = false,
    ): TextView = TextView(activity).apply {
        this.text = text
        setTextSize(TypedValue.COMPLEX_UNIT_SP, sizeSp)
        setTextColor(color)
        if (bold) typeface = Typeface.DEFAULT_BOLD
        this.maxLines = maxLines
        ellipsize = TextUtils.TruncateAt.END
        if (center) gravity = Gravity.CENTER_HORIZONTAL
    }

    fun pillButton(
        text: CharSequence,
        fill: Int = accentColor,
        textColor: Int = 0xFFFFFFFF.toInt(),
        stroke: Int? = null,
        onClick: () -> Unit,
    ): Button = Button(activity).apply {
        this.text = text
        isAllCaps = false
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
        setTextColor(textColor)
        typeface = Typeface.DEFAULT_BOLD
        background = roundedRect(fill, stroke, dp(22))
        minHeight = dp(38)
        minimumHeight = dp(38)
        setPadding(dp(14), dp(8), dp(14), dp(8))
        setOnClickListener { onClick() }
    }

    fun LinearLayout.addItem(view: View, topDp: Int = 0, width: Int = MATCH_PARENT, weight: Float = 0f) {
        val lp = LinearLayout.LayoutParams(width, WRAP_CONTENT, weight).apply {
            topMargin = dp(topDp)
        }
        addView(view, lp)
    }
}
