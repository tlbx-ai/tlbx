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

    private val isRound: Boolean get() = activity.resources.configuration.isScreenRound
    private val screenWidthPx: Int get() = activity.resources.displayMetrics.widthPixels

    fun dp(value: Int): Int =
        TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value.toFloat(), activity.resources.displayMetrics).toInt()

    /** Safe horizontal inset for scrollable lists on round screens (~10.5% of diameter). */
    fun roundSideInsetPx(): Int = if (isRound) maxOf(dp(22), (screenWidthPx * 0.105f).toInt()) else dp(12)

    /** Safe horizontal inset for pinned bottom action bars (~17% of diameter so pill corners stay inside the circle). */
    fun bottomBarSideInsetPx(): Int = if (isRound) maxOf(dp(36), (screenWidthPx * 0.17f).toInt()) else dp(14)

    /** Safe bottom inset for pinned bottom action bars (~10.5% of diameter). */
    fun bottomBarBottomInsetPx(): Int = if (isRound) maxOf(dp(22), (screenWidthPx * 0.105f).toInt()) else dp(10)

    fun scrollContainer(): Pair<ScrollView, LinearLayout> {
        val scroll = ScrollView(activity).apply {
            setBackgroundColor(bgColor)
            isFillViewport = true
            isVerticalScrollBarEnabled = false
        }
        val side = roundSideInsetPx()
        val top = if (isRound) maxOf(dp(32), (screenWidthPx * 0.15f).toInt()) else dp(16)
        val bottom = if (isRound) maxOf(dp(54), (screenWidthPx * 0.25f).toInt()) else dp(24)
        val list = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            // Generous round-safe insets keep top & bottom controls well inside circular bezels.
            setPadding(side, top, side, bottom)
        }
        scroll.addView(list, MATCH_PARENT, WRAP_CONTENT)
        return scroll to list
    }

    /** Round-safe pinned bottom action bar whose left/right pill corners never clip the circular bezel. */
    fun bottomActionBar(): LinearLayout = LinearLayout(activity).apply {
        orientation = LinearLayout.HORIZONTAL
        gravity = Gravity.CENTER
        setBackgroundColor(0xFF0A0E14.toInt())
        val side = bottomBarSideInsetPx()
        val bottom = bottomBarBottomInsetPx()
        setPadding(side, dp(6), side, bottom)
    }

    fun card(bg: Int = surfaceColor, stroke: Int = borderColor): LinearLayout = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        background = roundedRect(bg, stroke, dp(14))
        setPadding(dp(11), dp(9), dp(11), dp(9))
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
        sizeSp: Float = 12f,
        hPadDp: Int = 10,
        minHeightDp: Int = 36,
        onClick: () -> Unit,
    ): Button = Button(activity).apply {
        this.text = text
        isAllCaps = false
        setSingleLine(true)
        maxLines = 1
        ellipsize = TextUtils.TruncateAt.END
        gravity = Gravity.CENTER
        setTextSize(TypedValue.COMPLEX_UNIT_SP, sizeSp)
        setTextColor(textColor)
        typeface = Typeface.DEFAULT_BOLD
        background = roundedRect(fill, stroke, dp(minHeightDp / 2 + 2))
        minHeight = dp(minHeightDp)
        minimumHeight = dp(minHeightDp)
        minWidth = dp(minHeightDp)
        minimumWidth = dp(minHeightDp)
        setPadding(dp(hPadDp), dp(6), dp(hPadDp), dp(6))
        setOnClickListener { onClick() }
    }

    /** Compact circular icon-only button for pinned round bottom bars (Stop, Refresh, etc.). */
    fun iconCircleButton(
        glyph: CharSequence,
        fill: Int = elevatedColor,
        textColor: Int = textPrimary,
        stroke: Int? = borderColor,
        sizeDp: Int = 36,
        onClick: () -> Unit,
    ): Button = pillButton(
        text = glyph,
        fill = fill,
        textColor = textColor,
        stroke = stroke,
        sizeSp = 14f,
        hPadDp = 0,
        minHeightDp = sizeDp,
        onClick = onClick,
    )

    fun LinearLayout.addItem(
        view: View,
        topDp: Int = 0,
        width: Int = MATCH_PARENT,
        weight: Float = 0f,
        sideInsetDp: Int = 0,
    ) {
        val lp = LinearLayout.LayoutParams(width, WRAP_CONTENT, weight).apply {
            topMargin = dp(topDp)
            if (sideInsetDp > 0) {
                marginStart = dp(sideInsetDp)
                marginEnd = dp(sideInsetDp)
            }
        }
        addView(view, lp)
    }
}
