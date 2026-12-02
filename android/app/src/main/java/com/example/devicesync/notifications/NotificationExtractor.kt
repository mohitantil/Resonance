package com.example.devicesync.notifications

import android.app.Notification
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.service.notification.StatusBarNotification
import com.example.devicesync.crypto.SessionCrypto

/**
 * Pure-Kotlin snapshot of an Android notification, decoupled from framework Parcelable/Bundle types
 * so filtering, precedence, formatting, and redaction rules can be unit-tested on the JVM.
 */
data class NotificationInput(
    val key: String,
    val packageName: String,
    val appName: String,
    val postTimeMs: Long,
    val category: String? = null,
    val templateClass: String? = null,
    val flags: Int = 0,
    val visibility: Int = Notification.VISIBILITY_PRIVATE,
    val isTestNotification: Boolean = false,
    val conversationTitle: String? = null,
    val messages: List<Pair<String?, String>> = emptyList(),
    val title: String? = null,
    val bigText: String? = null,
    val text: String? = null,
    val textLines: List<String> = emptyList(),
    val tickerText: String? = null,
    val isSensitiveContentHidden: Boolean = false
)

data class NotificationFilterConfig(
    val mirroringEnabled: Boolean = true,
    val mirrorAllApps: Boolean = false,
    val allowedPackages: Set<String> = emptySet(),
    val blockedPackages: Set<String> = emptySet()
)

data class MirroredNotificationPayload(
    val key: String,
    val packageName: String,
    val appName: String,
    val title: String,
    val text: String,
    val timestamp: Long,
    val contentHash: String
)

/**
 * Deterministic notification filtering, extraction, and debounce/dedup tracker (Android -> Windows).
 */
object NotificationExtractor {

    const val SELF_PACKAGE = "com.example.devicesync"
    const val EXTRA_TEST_NOTIFICATION = "devicesync_test"
    const val PROTECTED_PLACEHOLDER = "Protected notification \u2014 view on phone"
    const val MESSAGING_STYLE_CLASS = "android.app.Notification\$MessagingStyle"
    const val CALL_STYLE_CLASS = "android.app.Notification\$CallStyle"
    const val CATEGORY_MISSED_CALL_COMPAT = "missed_call"

    private const val MAX_TITLE_CHARS = 200
    private const val MAX_TEXT_CHARS = 2_000

    val DEFAULT_ELIGIBLE_PACKAGES: Set<String> = setOf(
        "com.whatsapp",
        "com.whatsapp.w4b",
        "org.telegram.messenger",
        "org.thoughtcrime.securesms",
        "com.Slack",
        "com.microsoft.teams",
        "com.discord",
        "com.google.android.gm",
        "com.google.android.apps.messaging",
        "com.samsung.android.messaging",
        "com.android.mms",
        "com.android.dialer",
        "com.google.android.dialer",
        "com.samsung.android.dialer"
    )

    val DEFAULT_ELIGIBLE_CATEGORIES: Set<String> = setOf(
        Notification.CATEGORY_MESSAGE,
        Notification.CATEGORY_EMAIL,
        Notification.CATEGORY_CALL,
        CATEGORY_MISSED_CALL_COMPAT
    )

    fun isCallNotification(input: NotificationInput): Boolean {
        return input.category == Notification.CATEGORY_CALL ||
            input.category == CATEGORY_MISSED_CALL_COMPAT ||
            input.templateClass == CALL_STYLE_CLASS
    }

    /**
     * Checks structural / privacy eligibility before app-level preferences, so noisy system
     * summaries and self-echo alerts do not clutter the "recently seen apps" list.
     */
    fun isStructurallyEligible(input: NotificationInput): Boolean {
        if ((input.flags and Notification.FLAG_GROUP_SUMMARY) != 0) return false
        if ((input.flags and Notification.FLAG_LOCAL_ONLY) != 0) return false
        if (input.visibility == Notification.VISIBILITY_SECRET) return false
        if (input.packageName == SELF_PACKAGE && !input.isTestNotification) return false
        if ((input.flags and Notification.FLAG_ONGOING_EVENT) != 0 && !isCallNotification(input)) return false
        return true
    }

    /**
     * Evaluates the 7-step precedence table and builds a sanitized MirroredNotificationPayload,
     * or returns null if filtered out / empty.
     */
    fun evaluateAndExtract(
        input: NotificationInput,
        config: NotificationFilterConfig
    ): MirroredNotificationPayload? {
        // 1. Global switch
        if (!config.mirroringEnabled) return null
        // 2. Explicit user blocklist wins over everything
        if (input.packageName in config.blockedPackages) return null
        // 3-5. Structural flags, self-package guard, ongoing event filter (with incoming call exemption)
        if (!isStructurallyEligible(input)) return null

        // 6. Explicit test notification OR Mirror-All OR user allowlist OR default Messaging/Email/Call
        val isDefault = input.category in DEFAULT_ELIGIBLE_CATEGORIES ||
            input.templateClass == MESSAGING_STYLE_CLASS ||
            input.templateClass == CALL_STYLE_CLASS ||
            input.packageName in DEFAULT_ELIGIBLE_PACKAGES
        val allowed = input.isTestNotification ||
            config.mirrorAllApps ||
            input.packageName in config.allowedPackages ||
            isDefault
        if (!allowed) return null

        // 7. Text extraction & Android 15 OTP redaction normalization
        val cleanAppName = input.appName.trim().ifBlank { input.packageName }
        val baseTitle = input.title?.trim().orEmpty()

        val rawTextCandidates = listOfNotNull(
            input.bigText?.trim()?.takeIf { it.isNotEmpty() },
            input.text?.trim()?.takeIf { it.isNotEmpty() },
            input.textLines.map { it.trim() }.filter { it.isNotEmpty() }.takeLast(3).joinToString("\n").takeIf { it.isNotEmpty() },
            input.tickerText?.trim()?.takeIf { it.isNotEmpty() }
        )
        val firstRawBody = rawTextCandidates.firstOrNull().orEmpty()
        val redactedByMarker = input.isSensitiveContentHidden ||
            firstRawBody.equals("Sensitive notification content hidden", ignoreCase = true)

        val finalTitle: String
        val finalText: String

        if (redactedByMarker) {
            finalTitle = baseTitle.ifBlank { cleanAppName }
            finalText = PROTECTED_PLACEHOLDER
        } else if (input.messages.isNotEmpty()) {
            val latest = input.messages.last()
            val sender = latest.first?.trim().orEmpty()
            val convTitle = input.conversationTitle?.trim().orEmpty()
            finalTitle = when {
                convTitle.isNotEmpty() && sender.isNotEmpty() && convTitle != sender -> "$convTitle \u00B7 $sender"
                sender.isNotEmpty() -> sender
                convTitle.isNotEmpty() -> convTitle
                baseTitle.isNotEmpty() -> baseTitle
                else -> cleanAppName
            }
            finalText = latest.second.trim().ifBlank { firstRawBody }
        } else {
            finalTitle = baseTitle.ifBlank { cleanAppName }
            finalText = when {
                firstRawBody.isNotEmpty() -> firstRawBody
                input.category == Notification.CATEGORY_CALL -> "Incoming call"
                input.category == CATEGORY_MISSED_CALL_COMPAT -> "Missed call"
                else -> ""
            }
        }

        if (finalTitle.isBlank() && finalText.isBlank()) return null

        val clippedTitle = finalTitle.take(MAX_TITLE_CHARS)
        val clippedText = finalText.take(MAX_TEXT_CHARS)
        val contentHash = SessionCrypto.sha256Hex("$clippedTitle\u0000$clippedText")

        return MirroredNotificationPayload(
            key = input.key,
            packageName = input.packageName,
            appName = cleanAppName,
            title = clippedTitle,
            text = clippedText,
            timestamp = input.postTimeMs,
            contentHash = contentHash
        )
    }

    /**
     * Converts a live Android StatusBarNotification into a NotificationInput snapshot.
     * Guards against BadParcelableException from third-party custom notification extras.
     */
    fun fromStatusBarNotification(sbn: StatusBarNotification, pm: PackageManager): NotificationInput {
        val pkg = sbn.packageName.orEmpty()
        val notif = sbn.notification
        val extras = notif.extras ?: Bundle.EMPTY

        val appLabel = try {
            val appInfo = pm.getApplicationInfo(pkg, 0)
            pm.getApplicationLabel(appInfo).toString()
        } catch (_: PackageManager.NameNotFoundException) {
            pkg
        } catch (_: Exception) {
            pkg
        }

        val messages = safeRead { extractMessagingStylePairs(extras) } ?: emptyList()
        val lines = safeRead {
            extras.getCharSequenceArray(Notification.EXTRA_TEXT_LINES)
                ?.mapNotNull { it?.toString() }
        } ?: emptyList()

        val textVal = safeRead { extras.getCharSequence(Notification.EXTRA_TEXT)?.toString() }
        val bigTextVal = safeRead { extras.getCharSequence(Notification.EXTRA_BIG_TEXT)?.toString() }
        val titleVal = safeRead { extras.getCharSequence(Notification.EXTRA_TITLE)?.toString() }
        val convTitleVal = safeRead { extras.getCharSequence(Notification.EXTRA_CONVERSATION_TITLE)?.toString() }
        val templateVal = safeRead { extras.getString(Notification.EXTRA_TEMPLATE) }
        val isTest = safeRead { extras.getBoolean(EXTRA_TEST_NOTIFICATION, false) } == true

        val localizedRedactedText = safeRead {
            val res = android.content.res.Resources.getSystem()
            val id = res.getIdentifier("redacted_notification_message", "string", "android")
            if (id != 0) res.getString(id) else null
        }
        val isRedacted = if (Build.VERSION.SDK_INT >= 35) {
            safeRead { extras.getBoolean("android.sensitiveContentHidden", false) } == true ||
                textVal?.equals("Sensitive notification content hidden", ignoreCase = true) == true ||
                (!localizedRedactedText.isNullOrBlank() && textVal?.equals(localizedRedactedText, ignoreCase = true) == true)
        } else {
            false
        }

        return NotificationInput(
            key = sbn.key,
            packageName = pkg,
            appName = appLabel,
            postTimeMs = sbn.postTime,
            category = notif.category,
            templateClass = templateVal,
            flags = notif.flags,
            visibility = notif.visibility,
            isTestNotification = isTest,
            conversationTitle = convTitleVal,
            messages = messages,
            title = titleVal,
            bigText = bigTextVal,
            text = textVal,
            textLines = lines,
            tickerText = notif.tickerText?.toString(),
            isSensitiveContentHidden = isRedacted
        )
    }

    private inline fun <T> safeRead(block: () -> T): T? = try {
        block()
    } catch (_: Throwable) {
        null
    }

    @Suppress("DEPRECATION")
    private fun extractMessagingStylePairs(extras: Bundle): List<Pair<String?, String>> {
        val parcelables = try {
            extras.getParcelableArray(Notification.EXTRA_MESSAGES)
        } catch (_: Throwable) {
            null
        } ?: return emptyList()
        val result = mutableListOf<Pair<String?, String>>()
        for (p in parcelables) {
            try {
                val msgBundle = p as? Bundle ?: continue
                val msgText = msgBundle.getCharSequence("text")?.toString()?.takeIf { it.isNotBlank() } ?: continue
                var sender: String? = msgBundle.getCharSequence("sender")?.toString()
                if (sender.isNullOrBlank() && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    val person = msgBundle.getParcelable<android.app.Person>("sender_person")
                    sender = person?.name?.toString()
                }
                result.add(sender to msgText)
            } catch (_: Throwable) {
                continue
            }
        }
        return result
    }
}

/**
 * Pure-Kotlin state tracker preventing duplicate transmissions and suppressing dismissal traffic
 * for alerts that were cancelled inside the debounce window before ever sending.
 */
class NotificationDispatchTracker(private val maxTrackedKeys: Int = 200) {
    private val sentHashByKey = LinkedHashMap<String, String>()
    @Volatile var boundAtMs: Long = 0L

    @Synchronized
    fun onBindReset(nowMs: Long = System.currentTimeMillis()) {
        boundAtMs = nowMs
    }

    fun isStalePreBindNotification(postTimeMs: Long, isTestNotification: Boolean): Boolean {
        if (isTestNotification) return false
        return boundAtMs > 0L && postTimeMs < (boundAtMs - 1_500L)
    }

    @Synchronized
    fun shouldSend(key: String, contentHash: String): Boolean {
        return sentHashByKey[key] != contentHash
    }

    @Synchronized
    fun markSent(key: String, contentHash: String) {
        if (!sentHashByKey.containsKey(key)) {
            while (sentHashByKey.size >= maxTrackedKeys) {
                val eldest = sentHashByKey.keys.firstOrNull() ?: break
                sentHashByKey.remove(eldest)
            }
        }
        sentHashByKey[key] = contentHash
    }

    /** Returns true only if this key had previously been transmitted to Windows. */
    @Synchronized
    fun onRemoved(key: String): Boolean {
        return sentHashByKey.remove(key) != null
    }

    @Synchronized
    fun clear() {
        sentHashByKey.clear()
    }
}
