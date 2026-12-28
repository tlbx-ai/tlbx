package ai.tlbx.app.wear

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.graphics.drawable.Icon
import androidx.wear.watchface.complications.data.ComplicationData
import androidx.wear.watchface.complications.data.ComplicationType
import androidx.wear.watchface.complications.data.LongTextComplicationData
import androidx.wear.watchface.complications.data.MonochromaticImage
import androidx.wear.watchface.complications.data.PlainComplicationText
import androidx.wear.watchface.complications.data.RangedValueComplicationData
import androidx.wear.watchface.complications.data.ShortTextComplicationData
import androidx.wear.watchface.complications.datasource.ComplicationRequest
import androidx.wear.watchface.complications.datasource.SuspendingComplicationDataSourceService
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

private fun plainText(value: String) = PlainComplicationText.Builder(value).build()

private fun activityTapIntent(context: Context, intent: Intent, requestCode: Int): PendingIntent =
    PendingIntent.getActivity(
        context,
        requestCode,
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP),
        PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
    )

private fun formatSyncTime(updatedAt: Long): String {
    if (updatedAt <= 0L) return ""
    return SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date(updatedAt))
}

/**
 * Slot 1: Compact session counts ({total} {active} {idle}).
 * RANGED_VALUE carries all three counts independently for color-coded rendering:
 * TITLE = total (white), TEXT = active (green), VALUE = idle (red).
 */
internal class TlbxSessionsComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        val state = WearStateStore.load(this)
        val tap = activityTapIntent(this, Intent(this, WearMainActivity::class.java), 101)
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_tlbx_mono)).build()
        return when (request.complicationType) {
            ComplicationType.RANGED_VALUE -> {
                val offlineEmpty = state.totalSessions == 0 && !state.connected
                val totalLabel = if (offlineEmpty) "--" else "${state.totalSessions}"
                val activeLabel = if (offlineEmpty) "-" else "${state.activeSessions}"
                val maxVal = if (state.totalSessions > 0) state.totalSessions.toFloat() else 1000f
                val idleValue = if (offlineEmpty) 0f else state.inactiveSessions.toFloat().coerceIn(0f, maxVal)
                val desc = "${state.totalSessions} / ${state.activeSessions} / ${state.inactiveSessions}"
                RangedValueComplicationData.Builder(idleValue, 0f, maxVal, plainText(desc))
                    .setTitle(plainText(totalLabel))
                    .setText(plainText(activeLabel))
                    .setTapAction(tap)
                    .build()
            }
            ComplicationType.LONG_TEXT -> {
                val text = if (state.totalSessions == 0 && !state.connected) {
                    getString(R.string.comp_offline)
                } else {
                    val base = getString(
                        R.string.comp_sessions_long_fmt,
                        state.totalSessions,
                        state.activeSessions,
                        state.inactiveSessions,
                    )
                    if (state.approvals.isNotEmpty()) "$base · ⚠ ${state.approvals.size}" else base
                }
                val title = when {
                    state.connected -> state.hostName
                    state.totalSessions > 0 && state.updatedAt > 0L ->
                        "${state.hostName} · ${getString(R.string.as_of_fmt, formatSyncTime(state.updatedAt))}"
                    else -> getString(R.string.app_name)
                }
                LongTextComplicationData.Builder(plainText(text), plainText(text))
                    .setTitle(plainText(title))
                    .setMonochromaticImage(icon)
                    .setTapAction(tap)
                    .build()
            }
            ComplicationType.SHORT_TEXT -> {
                val short = if (state.totalSessions == 0 && !state.connected) "--"
                else "${state.activeSessions}/${state.totalSessions}"
                ShortTextComplicationData.Builder(plainText(short), plainText(getString(R.string.comp_sessions_label)))
                    .setTitle(plainText(state.hostName.take(8)))
                    .setMonochromaticImage(icon)
                    .setTapAction(tap)
                    .build()
            }
            else -> null
        }
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_tlbx_mono)).build()
        return when (type) {
            ComplicationType.RANGED_VALUE -> RangedValueComplicationData.Builder(
                2f,
                0f,
                5f,
                plainText("5 / 3 / 2"),
            ).setTitle(plainText("5")).setText(plainText("3")).build()
            ComplicationType.LONG_TEXT -> LongTextComplicationData.Builder(
                plainText("5 · 3 aktiv · 2 bereit"),
                plainText("tlbx Sessions"),
            ).setTitle(plainText("BRAIN5700")).setMonochromaticImage(icon).build()
            ComplicationType.SHORT_TEXT -> ShortTextComplicationData.Builder(
                plainText("3/5"),
                plainText("tlbx Sessions"),
            ).setTitle(plainText("tlbx")).setMonochromaticImage(icon).build()
            else -> null
        }
    }
}

/**
 * Slot 2: Live tlbx Voice Session launcher button.
 * Non-empty TITLE signals active green styling in watchface.xml.
 */
internal class TlbxVoiceComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val active = WearVoiceService.isRunning
        val intent = Intent(this, WearVoiceSessionActivity::class.java).apply {
            if (!active) putExtra(WearVoiceSessionActivity.EXTRA_AUTO_START, true)
        }
        val tap = activityTapIntent(this, intent, 102)
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_voice_chat)).build()
        val label = if (active) getString(R.string.voice_btn_live) else getString(R.string.voice_btn_idle)
        val builder = ShortTextComplicationData.Builder(plainText(label), plainText(getString(R.string.comp_voice_label)))
            .setMonochromaticImage(icon)
            .setTapAction(tap)
        if (active) {
            builder.setTitle(plainText("LIVE"))
        }
        return builder.build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_voice_chat)).build()
        return ShortTextComplicationData.Builder(
            plainText(getString(R.string.voice_btn_idle)),
            plainText(getString(R.string.comp_voice_label)),
        ).setMonochromaticImage(icon).build()
    }
}

/**
 * Slot 3: Direct 1-tap background recording toggle with neutral notepad icon.
 * - Idle: blank notepad icon (ic_note_blank), empty TITLE.
 * - Recording: notepad icon with text lines (ic_note_lines), non-empty TITLE.
 * Tapping toggles recording directly on the watch face without opening an Activity.
 */
internal class TlbxRecorderComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val recording = WearMeetingRecorderService.isRecording
        // Starting a microphone FGS on Wear OS requires a foreground Activity PendingIntent;
        // WearRecorderToggleActivity is translucent with zero animation and finishes immediately.
        // Stopping an active recording uses a direct BroadcastReceiver with zero Activity launch.
        val tap = if (recording) {
            val stopIntent = Intent(this, WearRecorderToggleReceiver::class.java)
                .setAction(WearRecorderToggleReceiver.ACTION_TOGGLE)
            PendingIntent.getBroadcast(
                this,
                103,
                stopIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
            )
        } else {
            val startIntent = Intent(this, WearRecorderToggleActivity::class.java).apply {
                addFlags(
                    Intent.FLAG_ACTIVITY_NEW_TASK or
                        Intent.FLAG_ACTIVITY_NO_ANIMATION or
                        Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS
                )
            }
            PendingIntent.getActivity(
                this,
                103,
                startIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
            )
        }
        val iconRes = if (recording) R.drawable.ic_note_lines else R.drawable.ic_note_blank
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, iconRes)).build()
        val label = getString(R.string.comp_recorder_label)
        val builder = ShortTextComplicationData.Builder(plainText(" "), plainText(label))
            .setMonochromaticImage(icon)
            .setTapAction(tap)
        if (recording) {
            builder.setTitle(plainText("1"))
        }
        return builder.build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_note_blank)).build()
        return ShortTextComplicationData.Builder(
            plainText(" "),
            plainText(getString(R.string.comp_recorder_label)),
        ).setMonochromaticImage(icon).build()
    }
}

/**
 * Slot 4: tlbx Watch App launcher button (switches to amber highlight when approvals are pending).
 */
internal class TlbxAppLauncherComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val state = WearStateStore.load(this)
        val approvals = state.approvals.size
        val tap = activityTapIntent(this, Intent(this, WearMainActivity::class.java), 104)
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_tlbx_mono)).build()
        val text = if (approvals > 0) "tlbx · ⚠ $approvals" else "tlbx"
        val builder = ShortTextComplicationData.Builder(plainText(text), plainText(getString(R.string.comp_app_label)))
            .setMonochromaticImage(icon)
            .setTapAction(tap)
        if (approvals > 0) {
            builder.setTitle(plainText("$approvals"))
        }
        return builder.build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_tlbx_mono)).build()
        return ShortTextComplicationData.Builder(
            plainText("tlbx"),
            plainText(getString(R.string.comp_app_label)),
        ).setMonochromaticImage(icon).build()
    }
}

/**
 * Slot 7: Instant Session button (Magic Star icon) -> dictate a prompt to start a new tlbx session
 * in the host's configured Default Agent Start Directory.
 */
internal class TlbxInstantSessionComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val tap = activityTapIntent(this, Intent(this, WearInstantSessionActivity::class.java), 107)
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_magic_star)).build()
        return ShortTextComplicationData.Builder(
            plainText(getString(R.string.instant_session_btn)),
            plainText(getString(R.string.comp_instant_session_label)),
        )
            .setMonochromaticImage(icon)
            .setTapAction(tap)
            .build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        val icon = MonochromaticImage.Builder(Icon.createWithResource(this, R.drawable.ic_magic_star)).build()
        return ShortTextComplicationData.Builder(
            plainText(getString(R.string.instant_session_btn)),
            plainText(getString(R.string.comp_instant_session_label)),
        ).setMonochromaticImage(icon).build()
    }
}

/**
 * Slot 6: Last night's sleep duration in hours (synced via Health Connect from phone).
 */
internal class TlbxSleepComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val state = WearStateStore.load(this)
        val label = formatSleepHours(state.sleepMinutes)
        val tap = activityTapIntent(this, Intent(this, WearMainActivity::class.java), 105)
        return ShortTextComplicationData.Builder(
            plainText(label),
            plainText("${getString(R.string.comp_sleep_label)}: $label"),
        )
            .setTitle(plainText(getString(R.string.comp_sleep_label)))
            .setTapAction(tap)
            .build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        return ShortTextComplicationData.Builder(
            plainText("7,4h"),
            plainText("Sleep: 7.4h"),
        ).setTitle(plainText(getString(R.string.comp_sleep_label))).build()
    }

    private fun formatSleepHours(minutes: Int): String {
        if (minutes < 0) return "--h"
        val tenths = ((minutes * 10) + 30) / 60
        val whole = tenths / 10
        val frac = tenths % 10
        val sep = if (Locale.getDefault().language == "de") "," else "."
        return if (frac == 0) "${whole}h" else "${whole}${sep}${frac}h"
    }
}
