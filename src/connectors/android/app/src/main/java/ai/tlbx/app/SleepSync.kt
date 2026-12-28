package ai.tlbx.app

import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.health.connect.HealthConnectException
import android.health.connect.HealthConnectManager
import android.health.connect.ReadRecordsRequestUsingFilters
import android.health.connect.ReadRecordsResponse
import android.health.connect.TimeInstantRangeFilter
import android.health.connect.datatypes.SleepSessionRecord
import android.os.Build
import android.os.OutcomeReceiver
import android.os.ext.SdkExtensions
import androidx.annotation.RequiresExtension
import java.time.Duration
import java.time.Instant
import java.util.concurrent.Executors

/**
 * Reads last night's sleep duration from Android Health Connect (e.g. synced by Fitbit)
 * on Android 14+ (API 34+) with zero extra dependencies, throttled to once per 20 minutes.
 */
internal object SleepSync {
    const val PERMISSION_READ_SLEEP = "android.permission.health.READ_SLEEP"
    private const val PREFS = "tlbx_watch_sync"
    private const val KEY_SLEEP_MIN = "last_sleep_minutes"
    private const val KEY_SLEEP_CHECKED_AT = "last_sleep_checked_at"
    private const val MIN_REFRESH_INTERVAL_MS = 20L * 60L * 1000L

    private val io = Executors.newSingleThreadExecutor()
    @Volatile
    private var inFlight = false

    private fun isHealthConnectSupported(): Boolean =
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE &&
            SdkExtensions.getExtensionVersion(Build.VERSION_CODES.UPSIDE_DOWN_CAKE) >= 7

    fun hasPermission(context: Context): Boolean =
        isHealthConnectSupported() &&
            context.checkSelfPermission(PERMISSION_READ_SLEEP) == PackageManager.PERMISSION_GRANTED

    fun cachedMinutes(context: Context): Int =
        context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getInt(KEY_SLEEP_MIN, -1)

    fun refreshAsync(context: Context, force: Boolean = false, onUpdated: ((Int) -> Unit)? = null) {
        if (!isHealthConnectSupported()) return
        val app = context.applicationContext
        if (!hasPermission(app)) return
        val prefs = app.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val nowMs = System.currentTimeMillis()
        if (!force && nowMs - prefs.getLong(KEY_SLEEP_CHECKED_AT, 0L) < MIN_REFRESH_INTERVAL_MS) return
        if (inFlight) return
        inFlight = true

        io.execute {
            runCatching {
                val hcm = app.getSystemService(HealthConnectManager::class.java)
                if (hcm == null) {
                    inFlight = false
                    return@execute
                }
                val end = Instant.now()
                val start = end.minus(Duration.ofHours(30))
                val request = ReadRecordsRequestUsingFilters.Builder(SleepSessionRecord::class.java)
                    .setTimeRangeFilter(
                        TimeInstantRangeFilter.Builder()
                            .setStartTime(start)
                            .setEndTime(end)
                            .build(),
                    )
                    .setAscending(false)
                    .setPageSize(10)
                    .build()

                hcm.readRecords(
                    request,
                    io,
                    object : OutcomeReceiver<ReadRecordsResponse<SleepSessionRecord>, HealthConnectException> {
                        override fun onResult(result: ReadRecordsResponse<SleepSessionRecord>) {
                            inFlight = false
                            val minutes = extractLastNightMinutes(result.records)
                            val prev = prefs.getInt(KEY_SLEEP_MIN, -1)
                            prefs.edit()
                                .putLong(KEY_SLEEP_CHECKED_AT, System.currentTimeMillis())
                                .apply { if (minutes >= 0) putInt(KEY_SLEEP_MIN, minutes) }
                                .apply()
                            if (minutes >= 0 && minutes != prev) {
                                onUpdated?.invoke(minutes)
                            }
                        }

                        override fun onError(error: HealthConnectException) {
                            inFlight = false
                            prefs.edit().putLong(KEY_SLEEP_CHECKED_AT, System.currentTimeMillis()).apply()
                        }
                    },
                )
            }.onFailure { inFlight = false }
        }
    }

    @RequiresExtension(extension = Build.VERSION_CODES.UPSIDE_DOWN_CAKE, version = 7)
    @SuppressLint("InlinedApi")
    private fun extractLastNightMinutes(records: List<SleepSessionRecord>): Int {
        if (records.isEmpty()) return -1
        val latest = records.maxByOrNull { it.endTime } ?: return -1
        // Sum asleep minutes across sessions belonging to the latest night (within 3h of latest session).
        val cluster = records.filter { rec ->
            Duration.between(rec.endTime, latest.endTime).abs() <= Duration.ofHours(4)
        }
        var totalMinutes = 0L
        for (rec in cluster) {
            val stages = rec.stages
            if (stages.isNotEmpty()) {
                var asleep = 0L
                for (stage in stages) {
                    val awake = stage.type == SleepSessionRecord.StageType.STAGE_TYPE_AWAKE ||
                        stage.type == SleepSessionRecord.StageType.STAGE_TYPE_AWAKE_OUT_OF_BED ||
                        stage.type == SleepSessionRecord.StageType.STAGE_TYPE_AWAKE_IN_BED
                    if (!awake) {
                        asleep += Duration.between(stage.startTime, stage.endTime).toMinutes().coerceAtLeast(0L)
                    }
                }
                totalMinutes += if (asleep > 0L) asleep else Duration.between(rec.startTime, rec.endTime).toMinutes().coerceAtLeast(0L)
            } else {
                totalMinutes += Duration.between(rec.startTime, rec.endTime).toMinutes().coerceAtLeast(0L)
            }
        }
        return totalMinutes.toInt().coerceIn(0, 24 * 60)
    }
}
