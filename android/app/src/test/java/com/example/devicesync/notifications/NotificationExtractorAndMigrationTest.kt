package com.example.devicesync.notifications

import android.app.Notification
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationExtractorAndMigrationTest {

    @Test
    fun `precedence filter blocks disabled, blocklist, summaries, local-only, secret, and non-call ongoing alerts`() {
        val whatsappInput = NotificationInput(
            key = "0|com.whatsapp|1|null|100",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            postTimeMs = 10_000L,
            category = Notification.CATEGORY_MESSAGE,
            title = "Alice",
            text = "Hey there!"
        )

        // Global toggle off drops all
        assertNull(NotificationExtractor.evaluateAndExtract(whatsappInput, NotificationFilterConfig(mirroringEnabled = false)))

        // Blocked overrides mirrorAllApps AND default package allowlist
        assertNull(
            NotificationExtractor.evaluateAndExtract(
                whatsappInput,
                NotificationFilterConfig(mirroringEnabled = true, mirrorAllApps = true, blockedPackages = setOf("com.whatsapp"))
            )
        )

        // Group summary dropped
        assertNull(
            NotificationExtractor.evaluateAndExtract(
                whatsappInput.copy(flags = Notification.FLAG_GROUP_SUMMARY),
                NotificationFilterConfig()
            )
        )

        // Local-only dropped
        assertNull(
            NotificationExtractor.evaluateAndExtract(
                whatsappInput.copy(flags = Notification.FLAG_LOCAL_ONLY),
                NotificationFilterConfig()
            )
        )

        // VISIBILITY_SECRET dropped
        assertNull(
            NotificationExtractor.evaluateAndExtract(
                whatsappInput.copy(visibility = Notification.VISIBILITY_SECRET),
                NotificationFilterConfig()
            )
        )

        // Generic ongoing (e.g., music player / download progress) dropped even if mirrorAllApps=true
        val downloadOngoing = NotificationInput(
            key = "0|com.example.browser|1|null|101",
            packageName = "com.example.browser",
            appName = "Browser",
            postTimeMs = 10_000L,
            flags = Notification.FLAG_ONGOING_EVENT,
            title = "Downloading...",
            text = "42%"
        )
        assertNull(NotificationExtractor.evaluateAndExtract(downloadOngoing, NotificationFilterConfig(mirrorAllApps = true)))

        // Ongoing CALL is EXEMPTED from FLAG_ONGOING_EVENT drop!
        val incomingCall = NotificationInput(
            key = "0|com.google.android.dialer|10|null|102",
            packageName = "com.google.android.dialer",
            appName = "Phone",
            postTimeMs = 10_000L,
            category = Notification.CATEGORY_CALL,
            templateClass = NotificationExtractor.CALL_STYLE_CLASS,
            flags = Notification.FLAG_ONGOING_EVENT,
            title = "Mom",
            text = ""
        )
        val extractedCall = NotificationExtractor.evaluateAndExtract(incomingCall, NotificationFilterConfig())
        assertNotNull(extractedCall)
        assertEquals("Mom", extractedCall!!.title)
        assertEquals("Incoming call", extractedCall.text)
    }

    @Test
    fun `self package is filtered unless tagged devicesync_test`() {
        val selfNormal = NotificationInput(
            key = "0|com.example.devicesync|1|null|1",
            packageName = NotificationExtractor.SELF_PACKAGE,
            appName = "DeviceSync",
            postTimeMs = 1_000L,
            category = Notification.CATEGORY_MESSAGE,
            title = "Connected",
            text = "Background service running"
        )
        assertNull(NotificationExtractor.evaluateAndExtract(selfNormal, NotificationFilterConfig(mirrorAllApps = true)))

        val selfTest = selfNormal.copy(isTestNotification = true, title = "DeviceSync Test", text = "Works!")
        val res = NotificationExtractor.evaluateAndExtract(selfTest, NotificationFilterConfig(mirrorAllApps = false))
        assertNotNull(res)
        assertEquals("DeviceSync Test", res!!.title)
    }

    @Test
    fun `MessagingStyle and Android 15 sensitive OTP redaction normalize cleanly`() {
        val groupMsg = NotificationInput(
            key = "0|com.whatsapp|55|null|100",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            postTimeMs = 20_000L,
            category = Notification.CATEGORY_MESSAGE,
            templateClass = NotificationExtractor.MESSAGING_STYLE_CLASS,
            conversationTitle = "Family Group",
            messages = listOf("Bob" to "Old msg", "Carol" to "Dinner at 8?")
        )
        val groupOut = NotificationExtractor.evaluateAndExtract(groupMsg, NotificationFilterConfig())!!
        assertEquals("Family Group \u00B7 Carol", groupOut.title)
        assertEquals("Dinner at 8?", groupOut.text)

        val otpRedacted = NotificationInput(
            key = "0|com.google.android.apps.messaging|99|null|100",
            packageName = "com.google.android.apps.messaging",
            appName = "Messages",
            postTimeMs = 30_000L,
            category = Notification.CATEGORY_MESSAGE,
            title = "Bank OTP",
            text = "Sensitive notification content hidden",
            isSensitiveContentHidden = true
        )
        val otpOut = NotificationExtractor.evaluateAndExtract(otpRedacted, NotificationFilterConfig())!!
        assertEquals("Bank OTP", otpOut.title)
        assertEquals(NotificationExtractor.PROTECTED_PLACEHOLDER, otpOut.text)
    }

    @Test
    fun `dispatch tracker deduplicates edits, filters stale rebind items, and suppresses unsent removals`() {
        val tracker = NotificationDispatchTracker()
        tracker.onBindReset(nowMs = 10_000L)

        // Pre-bind stale notification suppressed; fresh & test pass
        assertTrue(tracker.isStalePreBindNotification(postTimeMs = 5_000L, isTestNotification = false))
        assertFalse(tracker.isStalePreBindNotification(postTimeMs = 5_000L, isTestNotification = true))
        assertFalse(tracker.isStalePreBindNotification(postTimeMs = 9_500L, isTestNotification = false))

        // Removal before send -> false (no notification_dismissed frame needed)
        assertFalse(tracker.onRemoved("k1"))

        assertTrue(tracker.shouldSend("k1", "hash-a"))
        tracker.markSent("k1", "hash-a")
        assertFalse(tracker.shouldSend("k1", "hash-a"))
        assertTrue(tracker.shouldSend("k1", "hash-b"))

        // Removal after send -> true AND resets dedup cache so identical text later sends
        assertTrue(tracker.onRemoved("k1"))
        assertTrue(tracker.shouldSend("k1", "hash-a"))
    }

    @Test
    fun `SyncDatabase MIGRATION_3_4 exposes exact 3-to-4 migration bounds and additive ALTER SQL`() {
        assertEquals(3, com.example.devicesync.data.SyncDatabase.MIGRATION_3_4.startVersion)
        assertEquals(4, com.example.devicesync.data.SyncDatabase.MIGRATION_3_4.endVersion)
        val sqlList = com.example.devicesync.data.SyncDatabase.MIGRATION_3_4_SQL.toList()
        assertEquals(2, sqlList.size)
        assertTrue(sqlList.any { it.contains("ADD COLUMN platform TEXT NOT NULL DEFAULT 'unknown'") })
        assertTrue(sqlList.any { it.contains("ADD COLUMN identityKey TEXT NOT NULL DEFAULT ''") })
    }

    @Test
    fun `CATEGORY_EMAIL alerts from arbitrary email clients mirror by default unless blocked`() {
        val emailInput = NotificationInput(
            key = "0|com.fastmail.app|7|null|100",
            packageName = "com.fastmail.app",
            appName = "Fastmail",
            postTimeMs = 15_000L,
            category = Notification.CATEGORY_EMAIL,
            title = "Invoice #42",
            text = "Attached is your receipt."
        )
        val extracted = NotificationExtractor.evaluateAndExtract(emailInput, NotificationFilterConfig(mirrorAllApps = false))
        assertNotNull(extracted)
        assertEquals("Invoice #42", extracted!!.title)
        assertNull(
            NotificationExtractor.evaluateAndExtract(
                emailInput,
                NotificationFilterConfig(blockedPackages = setOf("com.fastmail.app"))
            )
        )
    }
}
