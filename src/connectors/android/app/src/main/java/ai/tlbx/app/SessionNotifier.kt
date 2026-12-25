package ai.tlbx.app

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build

/**
 * Native Android notification bridge for browser Notification API calls emitted from the
 * tlbx workspace (e.g. completed agent turns, terminal bells, approval prompts).
 */
internal object SessionNotifier {
    const val CHANNEL_ID = "tlbx_sessions"
    const val EXTRA_NOTIFICATION_ID = "tlbx_notif_id"
    const val EXTRA_NOTIFICATION_TAG = "tlbx_notif_tag"

    @Volatile
    private var channelCreated = false

    fun hasPermission(context: Context): Boolean =
        Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU ||
            context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED

    private fun ensureChannel(nm: NotificationManager) {
        if (channelCreated) return
        val channel = NotificationChannel(
            CHANNEL_ID,
            "tlbx Sessions",
            NotificationManager.IMPORTANCE_HIGH,
        ).apply {
            description = "Notifications when tlbx sessions finish or need input"
            enableVibration(true)
            setShowBadge(true)
        }
        nm.createNotificationChannel(channel)
        channelCreated = true
    }

    fun show(
        context: Context,
        id: String,
        tag: String,
        title: String,
        body: String,
        important: Boolean,
    ) {
        if (!hasPermission(context)) return
        val nm = context.getSystemService(NotificationManager::class.java) ?: return
        ensureChannel(nm)

        val key = tag.ifBlank { id.ifBlank { title } }
        val notifyId = key.hashCode()
        val notifyTag = tag.ifBlank { "tlbx" }

        val launch = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            putExtra(EXTRA_NOTIFICATION_ID, id)
            putExtra(EXTRA_NOTIFICATION_TAG, tag)
        }
        val pi = PendingIntent.getActivity(
            context,
            notifyId,
            launch,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        val cleanTitle = title.trim().ifEmpty { "tlbx" }
        val cleanBody = body.trim()
        val builder = Notification.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_launcher_monochrome)
            .setContentTitle(cleanTitle)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .setCategory(if (important) Notification.CATEGORY_MESSAGE else Notification.CATEGORY_STATUS)
            .setVisibility(Notification.VISIBILITY_PRIVATE)

        if (cleanBody.isNotEmpty()) {
            builder.setContentText(cleanBody)
            builder.setStyle(Notification.BigTextStyle().bigText(cleanBody))
        }

        nm.notify(notifyTag, notifyId, builder.build())
    }

    fun cancel(context: Context, tag: String, id: String) {
        val nm = context.getSystemService(NotificationManager::class.java) ?: return
        val key = tag.ifBlank { id }
        if (key.isBlank()) return
        nm.cancel(tag.ifBlank { "tlbx" }, key.hashCode())
    }

    fun cancelAll(context: Context) {
        context.getSystemService(NotificationManager::class.java)?.cancelAll()
    }
}
