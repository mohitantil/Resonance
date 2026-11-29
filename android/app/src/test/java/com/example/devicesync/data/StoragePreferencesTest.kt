package com.example.devicesync.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StoragePreferencesTest {

    @Test
    fun `downloads use MediaStore Files fallback on API 26 through 28`() {
        for (sdk in listOf(26, 27, 28)) {
            val pdfSpec = StoragePreferences.selectStorageTargetSpec("application/pdf", sdk)
            assertEquals(StoragePreferences.MediaCategory.DOWNLOAD, pdfSpec.category)
            assertEquals("Download/SyncDevice", pdfSpec.relativePath)
            assertFalse("Expected API $sdk to avoid MediaStore.Downloads", pdfSpec.useMediaStoreDownloadsApi)

            val binSpec = StoragePreferences.selectStorageTargetSpec("application/octet-stream", sdk)
            assertEquals(StoragePreferences.MediaCategory.DOWNLOAD, binSpec.category)
            assertFalse("Expected API $sdk to avoid MediaStore.Downloads", binSpec.useMediaStoreDownloadsApi)
        }
    }

    @Test
    fun `downloads use MediaStore Downloads API on API 29 and above`() {
        for (sdk in listOf(29, 30, 34, 36)) {
            val spec = StoragePreferences.selectStorageTargetSpec("application/pdf", sdk)
            assertEquals(StoragePreferences.MediaCategory.DOWNLOAD, spec.category)
            assertEquals("Download/SyncDevice", spec.relativePath)
            assertTrue("Expected API $sdk to use MediaStore.Downloads", spec.useMediaStoreDownloadsApi)
        }
    }

    @Test
    fun `media mime types map to Pictures Movies and Music across API levels`() {
        for (sdk in listOf(26, 28, 29, 36)) {
            val img = StoragePreferences.selectStorageTargetSpec("image/png", sdk)
            assertEquals(StoragePreferences.MediaCategory.IMAGE, img.category)
            assertEquals("Pictures/SyncDevice", img.relativePath)
            assertFalse(img.useMediaStoreDownloadsApi)

            val vid = StoragePreferences.selectStorageTargetSpec("video/mp4", sdk)
            assertEquals(StoragePreferences.MediaCategory.VIDEO, vid.category)
            assertEquals("Movies/SyncDevice", vid.relativePath)
            assertFalse(vid.useMediaStoreDownloadsApi)

            val aud = StoragePreferences.selectStorageTargetSpec("audio/mpeg", sdk)
            assertEquals(StoragePreferences.MediaCategory.AUDIO, aud.category)
            assertEquals("Music/SyncDevice", aud.relativePath)
            assertFalse(aud.useMediaStoreDownloadsApi)
        }
    }
}
