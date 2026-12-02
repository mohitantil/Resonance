package com.example.devicesync.notifications

import android.app.NotificationChannel
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.Drawable
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.example.devicesync.MainActivity
import com.example.devicesync.SyncForegroundService
import com.example.devicesync.data.StoragePreferences
import com.google.gson.Gson
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

/**
 * Strictly read-only NotificationListenerService forwarding new alerts from Android to Windows.
 * Coalesces edits with a 300ms per-key debounce, skips duplicates, and lazily encodes 48x48 PNG app icons.
 */
class DeviceSyncNotificationListener : NotificationListenerService() {

    companion object {
        private const val TAG = "DeviceSyncNotifListener"
        private const val DEBOUNCE_MS = 300L
        private const val REBIND_COOLDOWN_MS = 15_000L
        private const val MAX_ICON_BYTES = 32 * 1024
        private const val TEST_CHANNEL_ID = "devicesync_mirror_test"
        private const val TEST_NOTIF_ID = 9901

        @Volatile
        var isListenerBound: Boolean = false
            private set

        @Volatile
        private var lastRebindAttemptMs: Long = 0L

        private val testCounter = AtomicInteger(0)

        fun isPermissionGranted(context: Context): Boolean {
            return try {
                val enabled = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners")
                    ?: return false
                val component = ComponentName(context, DeviceSyncNotificationListener::class.java)
                val full = component.flattenToString()
                val shortName = component.flattenToShortString()
                enabled.split(':').any { it.equals(full, ignoreCase = true) || it.equals(shortName, ignoreCase = true) }
            } catch (_: Exception) {
                false
            }
        }

        fun sendTestNotification(context: Context) {
            val nm = context.getSystemService(NotificationManager::class.java) ?: return
            val channel = NotificationChannel(
                TEST_CHANNEL_ID,
                "Notification Mirroring Test",
                NotificationManager.IMPORTANCE_HIGH
            ).apply {
                description = "Tests live Android-to-Windows notification mirroring"
            }
            nm.createNotificationChannel(channel)

            val extras = Bundle().apply {
                putBoolean(NotificationExtractor.EXTRA_TEST_NOTIFICATION, true)
            }
            val openApp = android.app.PendingIntent.getActivity(
                context,
                TEST_NOTIF_ID,
                Intent(context, MainActivity::class.java),
                android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE
            )
            val seq = testCounter.incrementAndGet()
            val notification = NotificationCompat.Builder(context, TEST_CHANNEL_ID)
                .setSmallIcon(android.R.drawable.ic_dialog_info)
                .setContentTitle("DeviceSync Mirror Test")
                .setContentText("Read-only notification mirroring from Android to Windows is active (#$seq).")
                .setCategory(NotificationCompat.CATEGORY_MESSAGE)
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setAutoCancel(true)
                .setContentIntent(openApp)
                .addExtras(extras)
                .build()
            nm.notify(TEST_NOTIF_ID, notification)
        }
    }

    private val gson = Gson()
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val dispatchTracker = NotificationDispatchTracker()
    private val pendingJobs = ConcurrentHashMap<String, Job>()

    override fun onListenerConnected() {
        super.onListenerConnected()
        isListenerBound = true
        dispatchTracker.onBindReset(System.currentTimeMillis())
        Log.i(TAG, "NotificationListenerService connected")

        if (StoragePreferences.isNotificationMirroringEnabled(applicationContext)) {
            try {
                ContextCompat.startForegroundService(
                    applicationContext,
                    Intent(applicationContext, SyncForegroundService::class.java)
                )
            } catch (e: Exception) {
                Log.w(TAG, "Unable to auto-start SyncForegroundService from listener: ${e.message}")
            }
        }
    }

    override fun onListenerDisconnected() {
        isListenerBound = false
        for (job in pendingJobs.values) job.cancel()
        pendingJobs.clear()
        dispatchTracker.clear()

        val now = System.currentTimeMillis()
        if (isPermissionGranted(applicationContext) && (now - lastRebindAttemptMs >= REBIND_COOLDOWN_MS)) {
            lastRebindAttemptMs = now
            try {
                requestRebind(ComponentName(this, DeviceSyncNotificationListener::class.java))
            } catch (e: Exception) {
                Log.w(TAG, "requestRebind failed: ${e.message}")
            }
        }
        super.onListenerDisconnected()
    }

    override fun onDestroy() {
        isListenerBound = false
        for (job in pendingJobs.values) job.cancel()
        pendingJobs.clear()
        dispatchTracker.clear()
        serviceScope.cancel()
        super.onDestroy()
    }

    override fun onNotificationPosted(sbn: StatusBarNotification?) {
        if (sbn == null) return
        val ctx = applicationContext
        if (!StoragePreferences.isNotificationMirroringEnabled(ctx)) {
            pendingJobs.remove(sbn.key)?.cancel()
            return
        }

        val input = NotificationExtractor.fromStatusBarNotification(sbn, packageManager)
        if (NotificationExtractor.isStructurallyEligible(input) && !input.isTestNotification) {
            StoragePreferences.recordRecentlySeenMirrorPackage(ctx, input.packageName, input.appName)
        }

        if (dispatchTracker.isStalePreBindNotification(input.postTimeMs, input.isTestNotification)) return

        val config = NotificationFilterConfig(
            mirroringEnabled = StoragePreferences.isNotificationMirroringEnabled(ctx),
            mirrorAllApps = StoragePreferences.isMirrorAllApps(ctx),
            allowedPackages = StoragePreferences.getAllowedMirrorPackages(ctx),
            blockedPackages = StoragePreferences.getBlockedMirrorPackages(ctx)
        )
        val payload = NotificationExtractor.evaluateAndExtract(input, config)
        if (payload == null) {
            pendingJobs.remove(sbn.key)?.cancel()
            return
        }
        if (!SyncForegroundService.hasConnectedWindowsPeer()) return

        pendingJobs.remove(payload.key)?.cancel()
        lateinit var currentJob: Job
        currentJob = serviceScope.launch {
            try {
                delay(DEBOUNCE_MS)
                if (!SyncForegroundService.hasConnectedWindowsPeer()) return@launch
                if (!dispatchTracker.shouldSend(payload.key, payload.contentHash)) return@launch

                val lazyIconB64 by lazy(LazyThreadSafetyMode.SYNCHRONIZED) {
                    extractAppIconBase64(sbn, payload.packageName)
                }

                withContext(NonCancellable) {
                    dispatchTracker.markSent(payload.key, payload.contentHash)
                    SyncForegroundService.sendNotificationToWindowsPeers(payload.packageName) { includeIcon ->
                        val map = LinkedHashMap<String, Any>(8)
                        map["type"] = "notification"
                        map["key"] = payload.key
                        map["packageName"] = payload.packageName
                        map["appName"] = payload.appName
                        map["title"] = payload.title
                        map["text"] = payload.text
                        if (includeIcon) {
                            val b64 = lazyIconB64
                            if (!b64.isNullOrBlank()) map["iconBase64"] = b64
                        }
                        map["timestamp"] = payload.timestamp
                        gson.toJson(map)
                    }
                }
            } finally {
                pendingJobs.remove(payload.key, currentJob)
            }
        }
        pendingJobs[payload.key] = currentJob
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification?) {
        if (sbn == null) return
        pendingJobs.remove(sbn.key)?.cancel()
        val wasSent = dispatchTracker.onRemoved(sbn.key)
        if (wasSent && SyncForegroundService.hasConnectedWindowsPeer()) {
            serviceScope.launch {
                SyncForegroundService.sendNotificationDismissedToWindowsPeers(sbn.key)
            }
        }
    }

    private fun extractAppIconBase64(sbn: StatusBarNotification, packageName: String): String? {
        val drawable: Drawable = try {
            packageManager.getApplicationIcon(packageName)
        } catch (_: PackageManager.NameNotFoundException) {
            try {
                sbn.notification.smallIcon?.loadDrawable(applicationContext)
            } catch (_: Exception) {
                null
            }
        } catch (_: Exception) {
            null
        } ?: return null

        return try {
            val bitmap = drawableToScaledBitmap(drawable, 48, 48)
            val baos = ByteArrayOutputStream()
            bitmap.compress(Bitmap.CompressFormat.PNG, 90, baos)
            val bytes = baos.toByteArray()
            if (bytes.isEmpty() || bytes.size > MAX_ICON_BYTES) null
            else Base64.getEncoder().encodeToString(bytes)
        } catch (_: Exception) {
            null
        }
    }

    private fun drawableToScaledBitmap(drawable: Drawable, width: Int, height: Int): Bitmap {
        if (drawable is BitmapDrawable && drawable.bitmap != null) {
            val src = drawable.bitmap
            return if (src.width == width && src.height == height) src
            else Bitmap.createScaledBitmap(src, width, height, true)
        }
        val safeW = drawable.intrinsicWidth.coerceAtLeast(1).coerceAtMost(256)
        val safeH = drawable.intrinsicHeight.coerceAtLeast(1).coerceAtMost(256)
        val raw = Bitmap.createBitmap(safeW, safeH, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(raw)
        drawable.setBounds(0, 0, canvas.width, canvas.height)
        drawable.draw(canvas)
        return if (safeW == width && safeH == height) raw else Bitmap.createScaledBitmap(raw, width, height, true)
    }
}
