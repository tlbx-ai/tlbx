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
                val idleValue = if (offlineEmpty) 0f else state.inactiveSessions.toFloat().coerceIn(0f, 1000f)
                val desc = "${state.totalSessions} / ${state.activeSessions} / ${state.inactiveSessions}"
                RangedValueComplicationData.Builder(idleValue, 0f, 1000f, plainText(desc))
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
                1000f,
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
        val label = if (active) getString(R.string.voice_btn_live) else getString(R.string.voice_btn_idle)
        val builder = ShortTextComplicationData.Builder(plainText(label), plainText(getString(R.string.comp_voice_label)))
            .setTapAction(tap)
        if (active) {
            builder.setTitle(plainText("LIVE"))
        }
        return builder.build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        return ShortTextComplicationData.Builder(
            plainText(getString(R.string.voice_btn_idle)),
            plainText(getString(R.string.comp_voice_label)),
        ).build()
    }
}

/**
 * Slot 3: Meeting Audio Recorder launcher button.
 * Non-empty TITLE signals active red REC styling in watchface.xml.
 */
internal class TlbxRecorderComplicationService : SuspendingComplicationDataSourceService() {
    override suspend fun onComplicationRequest(request: ComplicationRequest): ComplicationData? {
        if (request.complicationType != ComplicationType.SHORT_TEXT) return null
        val recording = WearMeetingRecorderService.isRecording
        val pendingCount = WearRecordingStore.pendingCount(this)
        val intent = Intent(this, WearRecorderActivity::class.java).apply {
            if (!recording) putExtra(WearRecorderActivity.EXTRA_AUTO_START, true)
        }
        val tap = activityTapIntent(this, intent, 103)
        val text = when {
            recording -> {
                val started = WearMeetingRecorderService.startedAtMs
                if (started > 0L) "REC ${formatSyncTime(started)}" else "REC"
            }
            pendingCount > 0 -> "${getString(R.string.rec_btn_idle)} ↑$pendingCount"
            else -> getString(R.string.rec_btn_idle)
        }
        val builder = ShortTextComplicationData.Builder(plainText(text), plainText(getString(R.string.comp_recorder_label)))
            .setTapAction(tap)
        if (recording) {
            builder.setTitle(plainText("REC"))
        }
        return builder.build()
    }

    override fun getPreviewData(type: ComplicationType): ComplicationData? {
        if (type != ComplicationType.SHORT_TEXT) return null
        return ShortTextComplicationData.Builder(
            plainText(getString(R.string.rec_btn_idle)),
            plainText(getString(R.string.comp_recorder_label)),
        ).build()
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
