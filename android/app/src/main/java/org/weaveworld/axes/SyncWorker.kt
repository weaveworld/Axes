package org.weaveworld.axes

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.work.*
import kotlinx.coroutines.*
import java.util.concurrent.TimeUnit

fun syncConstraints(context: Context, manual: Boolean = false): Constraints {
    val preferences = context.getSharedPreferences("transfers", Context.MODE_PRIVATE)
    return Constraints.Builder().setRequiredNetworkType(if (!manual && preferences.getBoolean("unmeteredOnly", false))
        NetworkType.UNMETERED else NetworkType.CONNECTED)
        .setRequiresCharging(!manual && preferences.getBoolean("chargingOnly", false)).build()
}

fun schedulePeriodicSync(context: Context) {
    WorkManager.getInstance(context).enqueueUniquePeriodicWork("periodic-sync", ExistingPeriodicWorkPolicy.UPDATE,
        PeriodicWorkRequestBuilder<SyncWorker>(15, TimeUnit.MINUTES).setConstraints(syncConstraints(context))
            .setInputData(workDataOf("scheduleOnly" to true)).build())
}

fun requestSync(context: Context, manual: Boolean = false, offlineConnectionId: String? = null) {
    WorkManager.getInstance(context).enqueueUniqueWork("requested-sync",
        if (manual) ExistingWorkPolicy.REPLACE else ExistingWorkPolicy.APPEND_OR_REPLACE,
        OneTimeWorkRequestBuilder<SyncWorker>().setConstraints(syncConstraints(context, manual))
            .setInputData(workDataOf("manual" to manual, "offlineConnection" to offlineConnectionId)).build())
}

class SyncWorker(context: Context, parameters: WorkerParameters) : CoroutineWorker(context, parameters) {
    override suspend fun getForegroundInfo(): ForegroundInfo {
        val repository = (applicationContext as AxesApplication).repository
        val manager = applicationContext.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel("synchronization", "Synchronization", NotificationManager.IMPORTANCE_LOW))
        val progress = repository.transfers.progress.value
        val open = PendingIntent.getActivity(applicationContext, 0, Intent(applicationContext, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val notification = NotificationCompat.Builder(applicationContext, "synchronization")
            .setSmallIcon(android.R.drawable.stat_sys_upload).setContentTitle("Axes synchronization")
            .setContentText(repository.busy.value ?: "Checking for changes").setContentIntent(open)
            .setSubText(progress?.path).setOngoing(true).setOnlyAlertOnce(true)
            .setProgress(100, if (progress != null && progress.total > 0) (100.0 * progress.bytes / progress.total).toInt() else 0,
                progress == null || progress.total <= 0)
            .addAction(android.R.drawable.ic_menu_close_clear_cancel, "Stop this run",
                WorkManager.getInstance(applicationContext).createCancelPendingIntent(id)).build()
        return if (Build.VERSION.SDK_INT >= 29)
            ForegroundInfo(4101, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC) else ForegroundInfo(4101, notification)
    }

    override suspend fun doWork(): Result = coroutineScope {
        // Periodic triggers enter the same unique queue as user requests; only one transfer worker owns the notification.
        if (inputData.getBoolean("scheduleOnly", false)) {
            requestSync(applicationContext)
            return@coroutineScope Result.success()
        }
        val repository = (applicationContext as AxesApplication).repository
        var foreground = false
        try { setForeground(getForegroundInfo()); foreground = true } catch (e: IllegalStateException) {
            // Some background starts are restricted. Ordinary work can still run and its checkpoints permit retry.
            repository.dao.put(Event(connectionId = "", message = "Background notification deferred: ${e.message}", error = true))
        }
        val workerJob = currentCoroutineContext().job
        val requestOwner = Any()
        val monitor = launch(Dispatchers.Default) {
            try {
                while (isActive) {
                    delay(1000)
                    if (isStopped) { DavClient.cancelTransfers(repository.transfers, requestOwner); break }
                    if (foreground) setForeground(getForegroundInfo())
                }
            } finally { if (isStopped || !workerJob.isActive) DavClient.cancelTransfers(repository.transfers, requestOwner) }
        }
        try {
            val successful = repository.sync(inputData.getString("offlineConnection"), inputData.getBoolean("manual", false),
                background = true, requestOwner = requestOwner)
            val operations = repository.dao.connections().filterNot(Connection::paused).flatMap { repository.dao.operations(it.id) }
            val next = operations.mapNotNull(Operation::automaticRetryAt).minOrNull() ?: if (!successful && operations.isEmpty() &&
                repository.storageError.value == null)
                System.currentTimeMillis() + 60_000 else null
            if (next != null) {
                // A failed file schedules a later trigger instead of holding the unique queue in WorkManager backoff.
                WorkManager.getInstance(applicationContext).enqueueUniqueWork("retry-sync", ExistingWorkPolicy.REPLACE,
                    OneTimeWorkRequestBuilder<SyncWorker>().setConstraints(syncConstraints(applicationContext))
                        .setInitialDelay((next - System.currentTimeMillis()).coerceAtLeast(1000), TimeUnit.MILLISECONDS)
                        .setInputData(workDataOf("scheduleOnly" to true)).build())
            }
            Result.success()
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            Result.retry()
        } finally { monitor.cancelAndJoin() }
    }
}
