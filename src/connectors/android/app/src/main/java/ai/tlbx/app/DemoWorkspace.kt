package ai.tlbx.app

import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Paint
import android.graphics.Typeface
import android.text.InputFilter
import android.text.InputType
import android.view.View
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.EditorInfo
import android.widget.CheckBox
import android.widget.HorizontalScrollView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView

/** Local sample only. No shell, WebView, credentials or network access. */
internal class DemoWorkspace(context: Context, close: () -> Unit) : AppViews(context) {
    private val addition = "+ <progress value={done} max={3} />"
    private val transcript = ArrayDeque<String>()
    private val output = label("", 14).apply {
        typeface = Typeface.MONOSPACE
        setTextIsSelectable(true)
    }
    private val command = field(R.string.command).apply {
        inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        typeface = Typeface.MONOSPACE
        imeOptions = EditorInfo.IME_ACTION_GO or EditorInfo.IME_FLAG_NO_EXTRACT_UI
        filters = arrayOf(InputFilter.LengthFilter(128))
        setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_GO) {
                execute(text.toString())
                true
            } else false
        }
    }

    private val reviewTab = button(R.string.review, plain = true) { select(false) }
    private val terminalTab = button(R.string.terminal, plain = true) { select(true) }
    private val tabs = row().apply {
        setPadding(dp(16), 0, dp(16), 0)
        item(reviewTab, width = 0, weight = 1f)
        item(terminalTab, width = 0, weight = 1f)
    }
    private val question = text(R.string.progress_question, 17)
    private var applied = false
    private val applyButton = button(R.string.apply_change, filled = true) {
        select(false)
        setApplied(!applied)
    }
    private val count = label("", 15, secondary)
    private val progress = ProgressBar(ctx, null, android.R.attr.progressBarStyleHorizontal).apply {
        max = 3
        progressTintList = ColorStateList.valueOf(success)
        visibility = View.GONE
    }
    private val tasks = listOf(R.string.plan, R.string.build, R.string.ship).map { title ->
        CheckBox(ctx).apply {
            minHeight = dp(48)
            setText(title)
            textSize = 16f
            setTextColor(primary)
            setOnCheckedChangeListener { _, done ->
                paintFlags = if (done) paintFlags or Paint.STRIKE_THRU_TEXT_FLAG
                else paintFlags and Paint.STRIKE_THRU_TEXT_FLAG.inv()
                refreshTasks()
            }
            setOnClickListener { select(false) }
        }
    }

    private val review = column(16).apply {
        item(card().apply {
            item(row().apply {
                item(text(R.string.agent, 15, accent, true), width = 0, weight = 1f)
                item(code("tasks / main", secondary), width = WRAP_CONTENT)
            })
            item(question, 14)
            item(column().apply {
                background = surface(canvas, 9)
                item(code("src/Tasks.jsx", secondary).apply { setPadding(dp(10), dp(10), dp(10), dp(10)) })
                item(code(addition, success).apply {
                    setPadding(dp(10), dp(10), dp(10), dp(10))
                    setBackgroundColor(0x153FB950)
                })
            }, 12)
            item(applyButton, 14)
        })
        item(card().apply {
            item(text(R.string.preview, 14, secondary, true))
            item(row().apply {
                item(text(R.string.tasks, 22, primary, true), width = 0, weight = 1f)
                item(count, width = WRAP_CONTENT)
            }, 12)
            item(progress, 6)
            tasks.forEach { item(it) }
        }, 14)
        // In tabletop posture the upper half is wide and short. Keep the diff and
        // its preview together above the hinge, with the terminal on the lower half.
        addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            val wide = width >= dp(680)
            if (wide == (orientation == LinearLayout.HORIZONTAL)) return@addOnLayoutChangeListener
            orientation = if (wide) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
            for (i in 0 until childCount) {
                getChildAt(i).layoutParams = if (wide) {
                    LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(14 * i) }
                } else {
                    LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, WRAP_CONTENT)
                        .apply { topMargin = dp(14 * i) }
                }
            }
        }
    }

    private fun code(value: String, ink: Int) = label(value, 13, ink).apply { typeface = Typeface.MONOSPACE }

    private val terminal = column(16).apply {
        item(card().apply {
            item(text(R.string.terminal, 18, primary, true))
            item(text(R.string.simulated_terminal, 14, secondary), 8)
            item(HorizontalScrollView(ctx).apply {
                isHorizontalScrollBarEnabled = false
                addView(row().apply {
                    listOf("git status", "git diff", "clear").forEach { line ->
                        item(button(R.string.run, plain = true) { execute(line) }.apply {
                            text = line
                            typeface = Typeface.MONOSPACE
                            textSize = 13f
                            setPadding(dp(8), 0, dp(8), 0)
                        }, width = WRAP_CONTENT)
                    }
                })
            }, 6)
            item(output)
            item(row().apply {
                item(code("$ ", accent), width = WRAP_CONTENT)
                item(command, width = 0, weight = 1f)
                item(icon(R.string.run, R.drawable.ic_run) { execute(command.text.toString()) }, width = dp(48))
            }, 12)
        })
    }

    private val panes = FoldPanes(ctx, review, terminal, tabs)
    val page = page(R.string.offline_demo, panes,
        start = icon(R.string.reset_demo, R.drawable.ic_reset) { reset() },
        end = button(R.string.done, plain = true, action = close), tabs = tabs)

    init {
        command.setOnFocusChangeListener { _, focused -> if (focused) select(true) }
        panes.trailing.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            if (command.isFocused) scrollToInput()
        }
        reset()
    }

    private fun reset() {
        setApplied(false)
        tasks.forEachIndexed { index, task -> task.isChecked = index == 0 }
        refreshTasks()
        command.setText("")
        transcript.clear()
        output.text = ""
        output.visible(false)
        select(false)
    }

    private fun refreshTasks() {
        val done = tasks.count { it.isChecked }
        progress.progress = done
        count.text = ctx.getString(R.string.task_count, done, tasks.size)
    }

    private fun setApplied(value: Boolean) {
        applied = value
        applyButton.setText(if (value) R.string.undo_change else R.string.apply_change)
        question.setText(if (value) R.string.change_applied else R.string.progress_question)
        question.setTextColor(if (value) success else primary)
        progress.visible(value)
        // The preview can sit just below the fold on a short clamshell.
        // Scroll only the review, leaving the terminal and its input intact.
        review.post {
            val pane = review.parent as? ScrollView ?: return@post
            pane.smoothScrollTo(0, if (applied) review.bottom else 0)
        }
    }

    private fun select(second: Boolean) {
        if (!second && command.hasFocus()) command.dismissKeyboard()
        panes.selectedSecond = second
        listOf(reviewTab, terminalTab).forEachIndexed { index, tab ->
            tab.isSelected = (index == 1) == second
            tab.setTextColor(if (tab.isSelected) accent else secondary)
            tab.background = if (tab.isSelected) surface(ctx.getColor(R.color.surface_elevated), 10) else null
        }
    }

    private fun scrollToInput() {
        panes.trailing.post { panes.trailing.scrollTo(0, terminal.height) }
    }

    private fun execute(raw: String) {
        val line = raw.trim()
        if (line.isEmpty()) return
        select(true)
        command.setText("")
        if (line == "clear") {
            transcript.clear()
        } else {
            val result = when (line) {
                "git status" -> "On branch main\n" + if (applied) "modified: src/Tasks.jsx"
                    else "nothing to commit, working tree clean"
                "git diff" -> if (applied) "--- a/src/Tasks.jsx\n+++ b/src/Tasks.jsx\n@@ -3,0 +4 @@\n$addition" else ""
                else -> string(R.string.try_commands)
            }
            transcript.addLast(("$ $line\n$result").trimEnd())
            if (transcript.size > 30) transcript.removeFirst()
        }
        output.text = transcript.joinToString("\n\n")
        output.visible(transcript.isNotEmpty())
        scrollToInput()
    }
}
