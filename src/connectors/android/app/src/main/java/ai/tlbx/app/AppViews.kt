package ai.tlbx.app

import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.TextView

internal fun View.dismissKeyboard() {
    context.getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(windowToken, 0)
    clearFocus()
}

internal fun View.visible(show: Boolean) {
    visibility = if (show) View.VISIBLE else View.GONE
}

internal fun LinearLayout.item(view: View, top: Int = 0, width: Int = MATCH_PARENT, height: Int = WRAP_CONTENT, weight: Float = 0f) {
    addView(view, LinearLayout.LayoutParams(width, height, weight).apply { topMargin = context.dp(top) })
}

internal class AppPage(val view: LinearLayout, val panes: FoldPanes)

/** Shared native controls use the same palette and mark as the Link workspace. */
internal open class AppViews(protected val ctx: Context) {
    protected fun dp(size: Int) = ctx.dp(size)
    protected fun string(resource: Int) = ctx.getString(resource)
    protected val primary = ctx.getColor(R.color.text_primary)
    protected val secondary = ctx.getColor(R.color.text_secondary)
    protected val accent = ctx.getColor(R.color.action)
    protected val canvas = ctx.getColor(R.color.bg_dark)
    protected val success = ctx.getColor(R.color.status_online)
    protected val danger = ctx.getColor(R.color.destructive)

    protected fun column(padding: Int = 0, center: Boolean = false) = LinearLayout(ctx).apply {
        orientation = LinearLayout.VERTICAL
        if (center) gravity = Gravity.CENTER_VERTICAL
        val inset = dp(padding)
        setPadding(inset, inset, inset, inset)
    }

    protected fun row() = LinearLayout(ctx).apply { gravity = Gravity.CENTER_VERTICAL }

    protected fun card() = column(16).apply { setBackgroundResource(R.drawable.bg_card) }

    protected fun label(value: String, size: Int = 16, color: Int = primary, bold: Boolean = false) =
        TextView(ctx).apply {
            text = value
            textSize = size.toFloat()
            setTextColor(color)
            if (bold) typeface = Typeface.DEFAULT_BOLD
            includeFontPadding = false
            setLineSpacing(0f, 1.09f)
        }

    protected fun text(resource: Int, size: Int = 16, color: Int = primary, bold: Boolean = false) =
        label(string(resource), size, color, bold)

    protected fun field(hint: Int) = EditText(ctx).apply {
        setHint(hint)
        setTextColor(primary)
        setHintTextColor(secondary)
        textSize = 16f
        setBackgroundResource(R.drawable.bg_input)
        setPadding(dp(13), dp(12), dp(13), dp(12))
        minHeight = dp(50)
        isSingleLine = true
    }

    protected fun surface(color: Int, radius: Int = 14) = GradientDrawable().apply {
        setColor(color)
        cornerRadius = dp(radius).toFloat()
    }

    protected fun button(
        title: Int, icon: Int = 0, filled: Boolean = false, plain: Boolean = false, action: () -> Unit
    ) = Button(ctx, null, android.R.attr.borderlessButtonStyle).apply {
        setText(title)
        isAllCaps = false
        textSize = 16f
        setTypeface(Typeface.DEFAULT, Typeface.BOLD)
        minHeight = dp(if (plain) 48 else 54)
        minimumWidth = 0
        minWidth = 0
        val ink = if (filled) canvas else accent
        setTextColor(ink)
        setPadding(dp(12), dp(10), dp(12), dp(10))
        if (!plain) {
            val face = surface(if (filled) accent else ctx.getColor(R.color.surface_elevated))
            background = RippleDrawable(ColorStateList.valueOf(0x337F99D6), face, null)
        }
        if (icon != 0) {
            val glyph = ctx.getDrawable(icon)?.mutate()?.apply { setTint(ink) }
            setCompoundDrawablesRelativeWithIntrinsicBounds(glyph, null, null, null)
            compoundDrawablePadding = dp(8)
        }
        setOnClickListener { action() }
    }

    protected fun icon(title: Int, glyph: Int, action: () -> Unit) =
        ImageButton(ctx, null, android.R.attr.borderlessButtonStyle).apply {
            setImageResource(glyph)
            contentDescription = string(title)
            minimumHeight = dp(48)
            minimumWidth = dp(48)
            setPadding(dp(12), dp(12), dp(12), dp(12))
            setOnClickListener { action() }
        }

    protected fun page(
        title: Int,
        panes: FoldPanes,
        start: View? = null,
        end: View? = null,
        tabs: View? = null
    ) = AppPage(column().apply {
        setBackgroundColor(canvas)
        isClickable = true
        isFocusableInTouchMode = true
        defaultFocusHighlightEnabled = false
        item(row().apply {
            setPadding(dp(if (start == null) 22 else 6), dp(4), dp(8), dp(4))
            start?.let { item(it, width = WRAP_CONTENT) }
            item(text(title, 19, primary, true).apply {
                setPadding(dp(if (start == null) 0 else 6), dp(8), dp(8), dp(8))
            }, width = 0, weight = 1f)
            end?.let { item(it, width = WRAP_CONTENT) }
        })
        tabs?.let { item(it) }
        item(panes, height = 0, weight = 1f)
    }, panes)
}
