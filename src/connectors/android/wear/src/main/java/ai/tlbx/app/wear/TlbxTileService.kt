package ai.tlbx.app.wear

import androidx.concurrent.futures.CallbackToFutureAdapter
import androidx.wear.protolayout.ActionBuilders
import androidx.wear.protolayout.ColorBuilders.argb
import androidx.wear.protolayout.DimensionBuilders.dp
import androidx.wear.protolayout.DimensionBuilders.expand
import androidx.wear.protolayout.DimensionBuilders.sp
import androidx.wear.protolayout.DimensionBuilders.wrap
import androidx.wear.protolayout.LayoutElementBuilders
import androidx.wear.protolayout.ModifiersBuilders
import androidx.wear.protolayout.ResourceBuilders
import androidx.wear.protolayout.TimelineBuilders
import androidx.wear.tiles.RequestBuilders
import androidx.wear.tiles.TileBuilders
import androidx.wear.tiles.TileService
import com.google.common.util.concurrent.ListenableFuture

/**
 * Wear OS Tile (swipeable watch widget) showing tlbx host status, consistent session counts,
 * priority agent + last output snippet, conditional approvals alert, and manual Sync.
 */
internal class TlbxTileService : TileService() {

    override fun onTileRequest(requestParams: RequestBuilders.TileRequest): ListenableFuture<TileBuilders.Tile> {
        return CallbackToFutureAdapter.getFuture { completer ->
            val clickedId = requestParams.currentState.lastClickableId
            if (clickedId == CLICK_REFRESH) {
                WearPhoneClient.requestRefresh(this)
            } else {
                WearPhoneClient.pullLatestState(this)
            }
            val state = WearStateStore.load(this)
            val layout = buildLayout(state)
            val timeline = TimelineBuilders.Timeline.Builder()
                .addTimelineEntry(
                    TimelineBuilders.TimelineEntry.Builder()
                        .setLayout(LayoutElementBuilders.Layout.Builder().setRoot(layout).build())
                        .build()
                )
                .build()
            val tile = TileBuilders.Tile.Builder()
                .setResourcesVersion(RESOURCES_VERSION)
                .setFreshnessIntervalMillis(60_000L)
                .setTileTimeline(timeline)
                .build()
            completer.set(tile)
            "tlbx-tile-request"
        }
    }

    override fun onTileResourcesRequest(
        requestParams: RequestBuilders.ResourcesRequest
    ): ListenableFuture<ResourceBuilders.Resources> {
        return CallbackToFutureAdapter.getFuture { completer ->
            val resources = ResourceBuilders.Resources.Builder()
                .setVersion(RESOURCES_VERSION)
                .build()
            completer.set(resources)
            "tlbx-tile-resources"
        }
    }

    private fun buildLayout(state: WearState): LayoutElementBuilders.LayoutElement {
        val openMain = launchActivityAction(WearMainActivity::class.java.name)
        val openApprovals = launchActivityAction(WearApprovalsActivity::class.java.name)
        val refreshAction = ActionBuilders.LoadAction.Builder().build()

        val headerText = if (state.connected) {
            "● ${state.hostName.take(16)}"
        } else if (state.totalSessions > 0) {
            "○ ${state.hostName.take(16)}"
        } else {
            "○ tlbx · ${getString(R.string.offline_short)}"
        }
        val headerColor = if (state.connected) COLOR_ONLINE else COLOR_MUTED

        val focusTitle = when {
            state.approvals.isNotEmpty() -> "⚠ ${getString(R.string.action_approval_needed)}"
            state.focusState == "attention" -> "⚠ ${getString(R.string.action_needs_input)}"
            state.inactiveSessions > 0 -> getString(R.string.action_ready)
            else -> getString(R.string.action_working)
        }
        val focusBody = state.focusTopic.ifBlank { getString(R.string.comp_no_inactive) }
        val outputSnippet = state.focusOutput.trim()

        val col = LayoutElementBuilders.Column.Builder()
            .setWidth(expand())
            .setHorizontalAlignment(LayoutElementBuilders.HORIZONTAL_ALIGN_CENTER)
            .addContent(text(headerText, 12f, headerColor, bold = true, maxLines = 1))
            .addContent(spacer(6f))
            .addContent(
                LayoutElementBuilders.Row.Builder()
                    .setWidth(wrap())
                    .setModifiers(clickable("sessions", openMain))
                    .addContent(metricChip("${state.totalSessions}", getString(R.string.metric_total), COLOR_TEXT))
                    .addContent(hSpacer(5f))
                    .addContent(metricChip("${state.activeSessions}", getString(R.string.metric_active), COLOR_ONLINE))
                    .addContent(hSpacer(5f))
                    .addContent(metricChip("${state.inactiveSessions}", getString(R.string.metric_ready), COLOR_ACTION))
                    .build()
            )
            .addContent(spacer(6f))
            .addContent(
                pillCard(
                    id = "focus",
                    action = openMain,
                    bgColor = COLOR_SURFACE,
                    borderColor = COLOR_BORDER,
                    content = LayoutElementBuilders.Column.Builder()
                        .setWidth(expand())
                        .setHorizontalAlignment(LayoutElementBuilders.HORIZONTAL_ALIGN_START)
                        .addContent(text(focusTitle, 9.5f, COLOR_ACCENT, bold = true, maxLines = 1))
                        .addContent(text(focusBody, 11.5f, COLOR_TEXT, bold = true, maxLines = 1))
                        .apply {
                            if (outputSnippet.isNotBlank()) {
                                addContent(text(outputSnippet, 10f, COLOR_MUTED, bold = false, maxLines = 2))
                            }
                        }
                        .build()
                )
            )

        if (state.approvals.isNotEmpty()) {
            val first = state.approvals.first()
            col.addContent(spacer(5f))
            col.addContent(
                pillCard(
                    id = "approvals",
                    action = openApprovals,
                    bgColor = COLOR_AMBER_BG,
                    borderColor = COLOR_AMBER,
                    content = text(
                        "⚠ ${state.approvals.size} · ${first.purpose.ifBlank { first.label }}",
                        11f,
                        COLOR_AMBER,
                        bold = true,
                        maxLines = 1,
                    )
                )
            )
        }

        col.addContent(spacer(7f))
        col.addContent(
            LayoutElementBuilders.Box.Builder()
                .setModifiers(
                    ModifiersBuilders.Modifiers.Builder()
                        .setBackground(
                            ModifiersBuilders.Background.Builder()
                                .setColor(argb(COLOR_SURFACE_ELEVATED))
                                .setCorner(ModifiersBuilders.Corner.Builder().setRadius(dp(18f)).build())
                                .build()
                        )
                        .setPadding(
                            ModifiersBuilders.Padding.Builder()
                                .setStart(dp(14f))
                                .setEnd(dp(14f))
                                .setTop(dp(6f))
                                .setBottom(dp(6f))
                                .build()
                        )
                        .setClickable(
                            ModifiersBuilders.Clickable.Builder()
                                .setId(CLICK_REFRESH)
                                .setOnClick(refreshAction)
                                .build()
                        )
                        .build()
                )
                .addContent(text("↻ ${getString(R.string.sync_now)}", 11.5f, COLOR_TEXT, bold = true, maxLines = 1))
                .build()
        )

        return LayoutElementBuilders.Box.Builder()
            .setWidth(expand())
            .setHeight(expand())
            .setHorizontalAlignment(LayoutElementBuilders.HORIZONTAL_ALIGN_CENTER)
            .setVerticalAlignment(LayoutElementBuilders.VERTICAL_ALIGN_CENTER)
            .setModifiers(
                ModifiersBuilders.Modifiers.Builder()
                    .setBackground(ModifiersBuilders.Background.Builder().setColor(argb(COLOR_BG)).build())
                    .setPadding(
                        ModifiersBuilders.Padding.Builder()
                            .setStart(dp(14f))
                            .setEnd(dp(14f))
                            .setTop(dp(16f))
                            .setBottom(dp(14f))
                            .build()
                    )
                    .build()
            )
            .addContent(col.build())
            .build()
    }

    private fun metricChip(value: String, label: String, color: Int): LayoutElementBuilders.LayoutElement =
        LayoutElementBuilders.Box.Builder()
            .setModifiers(
                ModifiersBuilders.Modifiers.Builder()
                    .setBackground(
                        ModifiersBuilders.Background.Builder()
                            .setColor(argb(COLOR_SURFACE))
                            .setCorner(ModifiersBuilders.Corner.Builder().setRadius(dp(10f)).build())
                            .build()
                    )
                    .setBorder(
                        ModifiersBuilders.Border.Builder()
                            .setWidth(dp(1f))
                            .setColor(argb(COLOR_BORDER))
                            .build()
                    )
                    .setPadding(
                        ModifiersBuilders.Padding.Builder()
                            .setStart(dp(9f))
                            .setEnd(dp(9f))
                            .setTop(dp(4f))
                            .setBottom(dp(4f))
                            .build()
                    )
                    .build()
            )
            .addContent(
                LayoutElementBuilders.Column.Builder()
                    .setHorizontalAlignment(LayoutElementBuilders.HORIZONTAL_ALIGN_CENTER)
                    .addContent(text(value, 13.5f, color, bold = true, maxLines = 1))
                    .addContent(text(label, 8.5f, COLOR_MUTED, bold = false, maxLines = 1))
                    .build()
            )
            .build()

    private fun pillCard(
        id: String,
        action: ActionBuilders.Action,
        bgColor: Int,
        borderColor: Int,
        content: LayoutElementBuilders.LayoutElement,
    ): LayoutElementBuilders.LayoutElement =
        LayoutElementBuilders.Box.Builder()
            .setWidth(expand())
            .setHorizontalAlignment(LayoutElementBuilders.HORIZONTAL_ALIGN_START)
            .setModifiers(
                ModifiersBuilders.Modifiers.Builder()
                    .setBackground(
                        ModifiersBuilders.Background.Builder()
                            .setColor(argb(bgColor))
                            .setCorner(ModifiersBuilders.Corner.Builder().setRadius(dp(11f)).build())
                            .build()
                    )
                    .setBorder(
                        ModifiersBuilders.Border.Builder()
                            .setWidth(dp(1f))
                            .setColor(argb(borderColor))
                            .build()
                    )
                    .setPadding(
                        ModifiersBuilders.Padding.Builder()
                            .setStart(dp(10f))
                            .setEnd(dp(10f))
                            .setTop(dp(6f))
                            .setBottom(dp(6f))
                            .build()
                    )
                    .setClickable(
                        ModifiersBuilders.Clickable.Builder()
                            .setId(id)
                            .setOnClick(action)
                            .build()
                    )
                    .build()
            )
            .addContent(content)
            .build()

    private fun text(value: String, sizeSp: Float, color: Int, bold: Boolean, maxLines: Int) =
        LayoutElementBuilders.Text.Builder()
            .setText(value)
            .setMaxLines(maxLines)
            .setOverflow(LayoutElementBuilders.TEXT_OVERFLOW_ELLIPSIZE)
            .setFontStyle(
                LayoutElementBuilders.FontStyle.Builder()
                    .setSize(sp(sizeSp))
                    .setColor(argb(color))
                    .setWeight(
                        if (bold) LayoutElementBuilders.FONT_WEIGHT_BOLD
                        else LayoutElementBuilders.FONT_WEIGHT_NORMAL
                    )
                    .build()
            )
            .build()

    private fun spacer(heightDp: Float) = LayoutElementBuilders.Spacer.Builder().setHeight(dp(heightDp)).build()
    private fun hSpacer(widthDp: Float) = LayoutElementBuilders.Spacer.Builder().setWidth(dp(widthDp)).build()

    private fun clickable(id: String, action: ActionBuilders.Action) =
        ModifiersBuilders.Modifiers.Builder()
            .setClickable(ModifiersBuilders.Clickable.Builder().setId(id).setOnClick(action).build())
            .build()

    private fun launchActivityAction(className: String): ActionBuilders.Action =
        ActionBuilders.LaunchAction.Builder()
            .setAndroidActivity(
                ActionBuilders.AndroidActivity.Builder()
                    .setPackageName(packageName)
                    .setClassName(className)
                    .build()
            )
            .build()

    companion object {
        private const val RESOURCES_VERSION = "2"
        private const val CLICK_REFRESH = "refresh"
        private const val COLOR_BG = 0xFF0D1117.toInt()
        private const val COLOR_SURFACE = 0xFF161B22.toInt()
        private const val COLOR_SURFACE_ELEVATED = 0xFF1F2630.toInt()
        private const val COLOR_BORDER = 0xFF30363D.toInt()
        private const val COLOR_ACCENT = 0xFF388BFD.toInt()
        private const val COLOR_ACTION = 0xFF8EB5FF.toInt()
        private const val COLOR_ONLINE = 0xFF3FB950.toInt()
        private const val COLOR_TEXT = 0xFFE6EDF3.toInt()
        private const val COLOR_MUTED = 0xFFA5AFBE.toInt()
        private const val COLOR_AMBER = 0xFFF0B429.toInt()
        private const val COLOR_AMBER_BG = 0xFF2D2108.toInt()
    }
}
