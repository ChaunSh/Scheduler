package com.scheduler.app.notifications

import android.app.AlarmManager
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.edit
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.ExistingWorkPolicy
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.PeriodicWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import com.scheduler.app.MainActivity
import com.scheduler.app.R
import com.scheduler.app.data.ScheduleRepositoryHolder
import com.scheduler.app.widget.TodayScheduleWidgetUpdater
import java.time.ZoneId
import java.util.concurrent.TimeUnit

object ReminderAlarmScheduler {
    const val CHANNEL_ID = "scheduler_reminders"
    const val EXTRA_TITLE = "extra_title"
    const val EXTRA_BODY = "extra_body"
    const val EXTRA_NOTIF_ID = "extra_notif_id"
    const val EXTRA_DATE_ISO = "extra_date_iso"
    private const val PERIODIC_WORK_NAME = "scheduler_reminder_refresh"

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        val channel = NotificationChannel(
            CHANNEL_ID,
            context.getString(R.string.notif_channel_name),
            NotificationManager.IMPORTANCE_HIGH,
        ).apply {
            description = context.getString(R.string.notif_channel_desc)
        }
        manager.createNotificationChannel(channel)
    }

    fun canScheduleExact(context: Context): Boolean {
        val alarm = context.getSystemService(AlarmManager::class.java) ?: return false
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            alarm.canScheduleExactAlarms()
        } else {
            true
        }
    }

    fun enqueuePeriodicRefresh(context: Context) {
        val request = PeriodicWorkRequestBuilder<ReminderRescheduleWorker>(6, TimeUnit.HOURS).build()
        WorkManager.getInstance(context).enqueueUniquePeriodicWork(
            PERIODIC_WORK_NAME,
            ExistingPeriodicWorkPolicy.KEEP,
            request,
        )
    }

    fun refreshInBackground(context: Context) {
        WorkManager.getInstance(context).enqueueUniqueWork(
            "scheduler_update_alarms", ExistingWorkPolicy.REPLACE,
            OneTimeWorkRequestBuilder<ReminderRescheduleWorker>().build(),
        )
    }

    @Synchronized
    fun rescheduleAll(context: Context) {
        ensureChannel(context)
        val alarmManager = context.getSystemService(AlarmManager::class.java) ?: return
        val engine = ScheduleRepositoryHolder.getOrOpen(context)
        val nowMs = System.currentTimeMillis()
        val offsetSeconds = ZoneId.systemDefault().rules.getOffset(java.time.Instant.ofEpochMilli(nowMs)).totalSeconds
        val reminders = try {
            engine.computeUpcomingReminders(nowMs, 14u, offsetSeconds / 60)
        } catch (_: Exception) {
            return
        }

        // Reconcile only after a successful query. Removed occurrences and
        // changed offsets have different request IDs and must be cancelled.
        val prefs = context.getSharedPreferences("reminder_alarms", Context.MODE_PRIVATE)
        val previous = prefs.getStringSet("scheduled", emptySet()).orEmpty()
        val next = reminders.mapTo(mutableSetOf()) { it.notificationId.toString() }
        for (key in previous - next) {
            val id = key.toIntOrNull() ?: continue
            val obsolete = PendingIntent.getBroadcast(context, id,
                Intent(context, ReminderAlarmReceiver::class.java),
                PendingIntent.FLAG_NO_CREATE or PendingIntent.FLAG_IMMUTABLE) ?: continue
            alarmManager.cancel(obsolete)
            obsolete.cancel()
        }
        prefs.edit { putStringSet("scheduled", next) }
        val exactAllowed = canScheduleExact(context)
        for (rem in reminders) {
            val intent = Intent(context, ReminderAlarmReceiver::class.java).apply {
                putExtra(EXTRA_TITLE, rem.title)
                putExtra(EXTRA_BODY, rem.body)
                putExtra(EXTRA_NOTIF_ID, rem.notificationId)
                putExtra(EXTRA_DATE_ISO, rem.occurrenceDateIso)
            }
            val pending = PendingIntent.getBroadcast(
                context,
                rem.notificationId,
                intent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
            )
            try {
                if (exactAllowed) {
                    alarmManager.setExactAndAllowWhileIdle(
                        AlarmManager.RTC_WAKEUP,
                        rem.triggerEpochMillis,
                        pending,
                    )
                } else {
                    alarmManager.setAndAllowWhileIdle(
                        AlarmManager.RTC_WAKEUP,
                        rem.triggerEpochMillis,
                        pending,
                    )
                }
            } catch (_: SecurityException) {
                alarmManager.setAndAllowWhileIdle(
                    AlarmManager.RTC_WAKEUP,
                    rem.triggerEpochMillis,
                    pending,
                )
            }
        }
    }
}

class ReminderAlarmReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        ReminderAlarmScheduler.ensureChannel(context)
        val title = intent.getStringExtra(ReminderAlarmScheduler.EXTRA_TITLE) ?: return
        val body = intent.getStringExtra(ReminderAlarmScheduler.EXTRA_BODY) ?: ""
        val notifId = intent.getIntExtra(ReminderAlarmScheduler.EXTRA_NOTIF_ID, 1)

        val openIntent = Intent(context, MainActivity::class.java).apply {
            putExtra(MainActivity.EXTRA_WIDGET_DATE_ISO, intent.getStringExtra(ReminderAlarmScheduler.EXTRA_DATE_ISO))
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val contentIntent = PendingIntent.getActivity(
            context,
            notifId,
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        val notification = NotificationCompat.Builder(context, ReminderAlarmScheduler.CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_lock_idle_alarm)
            .setContentTitle(title)
            .setContentText(body)
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setAutoCancel(true)
            .setContentIntent(contentIntent)
            .build()

        try {
            NotificationManagerCompat.from(context).notify(notifId, notification)
        } catch (_: SecurityException) {
            // POST_NOTIFICATIONS denied on Android 13+; ignore safely.
        }
    }
}

class BootCompletedReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action !in setOf(Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_TIME_CHANGED, Intent.ACTION_TIMEZONE_CHANGED)) return
        ReminderAlarmScheduler.enqueuePeriodicRefresh(context)
        ReminderAlarmScheduler.refreshInBackground(context)
    }
}

class ReminderRescheduleWorker(
    context: Context,
    params: WorkerParameters,
) : Worker(context, params) {
    override fun doWork(): Result {
        ReminderAlarmScheduler.rescheduleAll(applicationContext)
        TodayScheduleWidgetUpdater.requestUpdate(applicationContext)
        return Result.success()
    }
}
