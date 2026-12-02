package com.example.devicesync.data

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.util.Log
import androidx.documentfile.provider.DocumentFile
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStream

/**
 * Manages destination storage locations for files received on Android.
 * Supports:
 *  1. Default: Zero-permission automatic categorization into MediaStore
 *     (Pictures/SyncDevice, Movies/SyncDevice, Music/SyncDevice, Download/SyncDevice)
 *  2. Custom: User-selected folder via Storage Access Framework (SAF)
 */
object StoragePreferences {

    private const val TAG = "StoragePrefs"
    private const val PREFS_NAME = "devicesync_storage"
    private const val KEY_CUSTOM_URI = "custom_storage_tree_uri"
    private const val KEY_USE_CUSTOM = "use_custom_storage"
    private const val KEY_DEVICE_NAME = "device_display_name"
    private const val KEY_DEVICE_ID = "persistent_device_id"
    private const val KEY_LAST_PEER_IP = "last_connected_peer_ip"

    fun getOrCreateDeviceId(context: Context): String {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val existing = prefs.getString(KEY_DEVICE_ID, null)
        if (!existing.isNullOrBlank()) return existing
        val created = java.util.UUID.randomUUID().toString()
        prefs.edit().putString(KEY_DEVICE_ID, created).apply()
        return created
    }

    fun getLastPeerIp(context: Context): String? {
        return context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getString(KEY_LAST_PEER_IP, null)?.takeIf { it.isNotBlank() }
    }

    fun setLastPeerIp(context: Context, ip: String?) {
        val editor = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE).edit()
        if (ip.isNullOrBlank()) editor.remove(KEY_LAST_PEER_IP) else editor.putString(KEY_LAST_PEER_IP, ip.trim())
        editor.apply()
    }

    fun getDeviceName(context: Context): String {
        val saved = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getString(KEY_DEVICE_NAME, null)
        return if (!saved.isNullOrBlank()) saved else android.os.Build.MODEL
    }

    fun setDeviceName(context: Context, name: String) {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit().putString(KEY_DEVICE_NAME, name.trim().take(64)).apply()
    }

    data class TargetDestination(
        val uri: Uri,
        val outputStream: OutputStream,
        val isMediaStore: Boolean = false
    )

    fun isCustomStorageEnabled(context: Context): Boolean {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val uriString = prefs.getString(KEY_CUSTOM_URI, null)
        return prefs.getBoolean(KEY_USE_CUSTOM, false) && !uriString.isNullOrBlank()
    }

    fun getCustomStorageUri(context: Context): Uri? {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val uriString = prefs.getString(KEY_CUSTOM_URI, null) ?: return null
        return Uri.parse(uriString)
    }

    fun setCustomStorageUri(context: Context, treeUri: Uri?) {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        if (treeUri != null) {
            try {
                context.contentResolver.takePersistableUriPermission(
                    treeUri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
                )
            } catch (e: Exception) {
                Log.w(TAG, "Could not take persistable URI permission", e)
            }
            prefs.edit()
                .putString(KEY_CUSTOM_URI, treeUri.toString())
                .putBoolean(KEY_USE_CUSTOM, true)
                .apply()
        } else {
            prefs.edit()
                .remove(KEY_CUSTOM_URI)
                .putBoolean(KEY_USE_CUSTOM, false)
                .apply()
        }
    }

    /**
     * Get a user-friendly description of the current storage path.
     */
    fun getStoragePathDescription(context: Context): String {
        if (isCustomStorageEnabled(context)) {
            val treeUri = getCustomStorageUri(context)
            if (treeUri != null) {
                val doc = DocumentFile.fromTreeUri(context, treeUri)
                val name = doc?.name
                if (!name.isNullOrBlank()) return "Custom: $name"
            }
        }
        return "Default (Pictures, Movies, Download / SyncDevice)"
    }

    /**
     * Creates the destination output stream for an incoming file.
     */
    fun openDestinationStream(
        context: Context,
        fileName: String,
        mimeType: String
    ): TargetDestination? {
        // Option 1: Custom SAF folder if configured
        if (isCustomStorageEnabled(context)) {
            val treeUri = getCustomStorageUri(context)
            if (treeUri != null) {
                try {
                    val rootDir = DocumentFile.fromTreeUri(context, treeUri)
                    if (rootDir != null && rootDir.canWrite()) {
                        val fileDoc = rootDir.createFile(mimeType, fileName)
                        if (fileDoc != null) {
                            val stream = context.contentResolver.openOutputStream(fileDoc.uri)
                            if (stream != null) {
                                return TargetDestination(
                                    uri = fileDoc.uri,
                                    outputStream = stream,
                                    isMediaStore = false
                                )
                            }
                        }
                    }
                } catch (e: Exception) {
                    Log.e(TAG, "Failed writing to custom SAF folder, falling back to default", e)
                }
            }
        }

        // Option 2: Default MediaStore insertion
        return createMediaStoreDestination(context, fileName, mimeType)
    }

    internal enum class MediaCategory {
        IMAGE,
        VIDEO,
        AUDIO,
        DOWNLOAD
    }

    internal data class StorageTargetSpec(
        val category: MediaCategory,
        val relativePath: String,
        val useMediaStoreDownloadsApi: Boolean
    )

    internal fun selectStorageTargetSpec(
        mimeType: String,
        sdkInt: Int = Build.VERSION.SDK_INT
    ): StorageTargetSpec {
        return when {
            mimeType.startsWith("image/") -> StorageTargetSpec(
                category = MediaCategory.IMAGE,
                relativePath = "Pictures/SyncDevice",
                useMediaStoreDownloadsApi = false
            )
            mimeType.startsWith("video/") -> StorageTargetSpec(
                category = MediaCategory.VIDEO,
                relativePath = "Movies/SyncDevice",
                useMediaStoreDownloadsApi = false
            )
            mimeType.startsWith("audio/") -> StorageTargetSpec(
                category = MediaCategory.AUDIO,
                relativePath = "Music/SyncDevice",
                useMediaStoreDownloadsApi = false
            )
            else -> StorageTargetSpec(
                category = MediaCategory.DOWNLOAD,
                relativePath = "Download/SyncDevice",
                useMediaStoreDownloadsApi = sdkInt >= Build.VERSION_CODES.Q
            )
        }
    }

    /**
     * Creates an entry in MediaStore and opens an output stream.
     * On API 26-28 (pre-Scoped Storage), falls back from MediaStore.Downloads (API 29+)
     * to MediaStore.Files and catches SecurityException to fall back to app-specific external files.
     */
    private fun createMediaStoreDestination(
        context: Context,
        fileName: String,
        mimeType: String
    ): TargetDestination? {
        val resolver = context.contentResolver
        val spec = selectStorageTargetSpec(mimeType, Build.VERSION.SDK_INT)

        val collectionUri = when (spec.category) {
            MediaCategory.IMAGE -> MediaStore.Images.Media.EXTERNAL_CONTENT_URI
            MediaCategory.VIDEO -> MediaStore.Video.Media.EXTERNAL_CONTENT_URI
            MediaCategory.AUDIO -> MediaStore.Audio.Media.EXTERNAL_CONTENT_URI
            MediaCategory.DOWNLOAD -> {
                if (spec.useMediaStoreDownloadsApi && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    MediaStore.Downloads.EXTERNAL_CONTENT_URI
                } else {
                    MediaStore.Files.getContentUri("external")
                }
            }
        }

        val contentValues = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, fileName)
            put(MediaStore.MediaColumns.MIME_TYPE, mimeType)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                put(MediaStore.MediaColumns.RELATIVE_PATH, spec.relativePath)
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
        }

        return try {
            val uri = resolver.insert(collectionUri, contentValues)
            val stream = uri?.let { resolver.openOutputStream(it) }
            if (uri != null && stream != null) {
                TargetDestination(
                    uri = uri,
                    outputStream = stream,
                    isMediaStore = true
                )
            } else if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
                createAppExternalFallbackDestination(context, fileName)
            } else {
                null
            }
        } catch (e: SecurityException) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
                Log.w(TAG, "MediaStore insert denied on API < 29, falling back to app external downloads", e)
                createAppExternalFallbackDestination(context, fileName)
            } else {
                Log.e(TAG, "SecurityException creating MediaStore destination", e)
                null
            }
        }
    }

    private fun createAppExternalFallbackDestination(
        context: Context,
        fileName: String
    ): TargetDestination? {
        return try {
            val baseDir = context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: context.filesDir
            val syncDir = File(baseDir, "SyncDevice").apply { mkdirs() }
            val safeName = File(fileName).name.ifBlank { "file_${System.currentTimeMillis()}" }
            var targetFile = File(syncDir, safeName)
            if (targetFile.exists()) {
                val dotIdx = safeName.lastIndexOf('.')
                val stem = if (dotIdx > 0) safeName.substring(0, dotIdx) else safeName
                val ext = if (dotIdx > 0) safeName.substring(dotIdx) else ""
                var counter = 1
                while (targetFile.exists()) {
                    targetFile = File(syncDir, "${stem}_$counter$ext")
                    counter++
                }
            }
            TargetDestination(
                uri = Uri.fromFile(targetFile),
                outputStream = FileOutputStream(targetFile),
                isMediaStore = false
            )
        } catch (e: Exception) {
            Log.e(TAG, "Failed to create fallback destination", e)
            null
        }
    }

    /**
     * Marks the file as finished (clears IS_PENDING so other apps can read it immediately).
     */
    fun finalizeDestination(context: Context, destination: TargetDestination) {
        if (destination.isMediaStore && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try {
                val contentValues = ContentValues().apply {
                    put(MediaStore.MediaColumns.IS_PENDING, 0)
                }
                context.contentResolver.update(destination.uri, contentValues, null, null)
            } catch (e: Exception) {
                Log.e(TAG, "Failed to clear IS_PENDING on ${destination.uri}", e)
            }
        }
    }

    /**
     * Deletes an incomplete destination URI if an incoming upload fails or is cancelled mid-stream.
     */
    fun deleteDestination(context: Context, destination: TargetDestination) {
        try {
            when {
                destination.isMediaStore -> {
                    context.contentResolver.delete(destination.uri, null, null)
                }
                destination.uri.scheme == "file" -> {
                    destination.uri.path?.let { File(it).delete() }
                }
                else -> {
                    DocumentFile.fromSingleUri(context, destination.uri)?.delete()
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "Failed to clean up partial destination ${destination.uri}", e)
        }
    }

    // ─── Identity Keys & Notification Mirroring Preferences ──────────────────

    private const val KEY_IDENTITY_PUB = "identity_ecdsa_pub_spki_b64"
    private const val KEY_IDENTITY_PRIV = "identity_ecdsa_priv_pkcs8_b64"
    private const val KEY_MIRRORING_ENABLED = "notif_mirroring_enabled"
    private const val KEY_MIRROR_ALL_APPS = "notif_mirror_all_apps"
    private const val KEY_ALLOWED_MIRROR_PKGS = "notif_allowed_packages"
    private const val KEY_BLOCKED_MIRROR_PKGS = "notif_blocked_packages"
    private const val KEY_RECENT_MIRROR_PKGS = "notif_recent_packages"

    private val identityLock = Any()
    private val recentPackagesLock = Any()

    fun getOrCreateIdentityKeyPair(context: Context): Pair<String, String> = synchronized(identityLock) {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val existingPub = prefs.getString(KEY_IDENTITY_PUB, null)
        val existingPriv = prefs.getString(KEY_IDENTITY_PRIV, null)
        if (!existingPub.isNullOrBlank() && !existingPriv.isNullOrBlank()) {
            return existingPub to existingPriv
        }
        val (pub, priv) = com.example.devicesync.crypto.SessionCrypto.generateIdentityKeyPair()
        prefs.edit()
            .putString(KEY_IDENTITY_PUB, pub)
            .putString(KEY_IDENTITY_PRIV, priv)
            .apply()
        return pub to priv
    }

    fun getOwnIdentityFingerprint(context: Context): String {
        val (pub, _) = getOrCreateIdentityKeyPair(context)
        return com.example.devicesync.crypto.SessionCrypto.computeIdentityFingerprint(pub)
    }

    fun isNotificationMirroringEnabled(context: Context): Boolean {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        return prefs.getBoolean(KEY_MIRRORING_ENABLED, true)
    }

    fun setNotificationMirroringEnabled(context: Context, enabled: Boolean) {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(KEY_MIRRORING_ENABLED, enabled)
            .apply()
    }

    fun isMirrorAllApps(context: Context): Boolean {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        return prefs.getBoolean(KEY_MIRROR_ALL_APPS, false)
    }

    fun setMirrorAllApps(context: Context, mirrorAll: Boolean) {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(KEY_MIRROR_ALL_APPS, mirrorAll)
            .apply()
    }

    fun getAllowedMirrorPackages(context: Context): Set<String> {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        return prefs.getStringSet(KEY_ALLOWED_MIRROR_PKGS, emptySet())?.toSet() ?: emptySet()
    }

    fun setAllowedMirrorPackages(context: Context, packages: Set<String>) {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putStringSet(KEY_ALLOWED_MIRROR_PKGS, HashSet(packages))
            .apply()
    }

    fun getBlockedMirrorPackages(context: Context): Set<String> {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        return prefs.getStringSet(KEY_BLOCKED_MIRROR_PKGS, emptySet())?.toSet() ?: emptySet()
    }

    fun setBlockedMirrorPackages(context: Context, packages: Set<String>) {
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putStringSet(KEY_BLOCKED_MIRROR_PKGS, HashSet(packages))
            .apply()
    }

    fun getRecentlySeenMirrorPackages(context: Context): Map<String, String> = synchronized(recentPackagesLock) {
        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val raw = prefs.getString(KEY_RECENT_MIRROR_PKGS, null) ?: return emptyMap()
        return try {
            val json = org.json.JSONObject(raw)
            val result = linkedMapOf<String, String>()
            val keys = json.keys()
            while (keys.hasNext()) {
                val k = keys.next()
                val v = json.optString(k, "")
                if (k.isNotBlank() && v.isNotBlank()) result[k] = v
            }
            result
        } catch (_: Exception) {
            emptyMap()
        }
    }

    fun recordRecentlySeenMirrorPackage(context: Context, packageName: String, appName: String) {
        if (packageName.isBlank()) return
        val cleanLabel = appName.ifBlank { packageName }
        synchronized(recentPackagesLock) {
            val existing = getRecentlySeenMirrorPackages(context).toMutableMap()
            if (existing[packageName] == cleanLabel) return
            existing[packageName] = cleanLabel
            // Bound map size to 60 entries
            while (existing.size > 60) {
                val oldest = existing.keys.firstOrNull() ?: break
                existing.remove(oldest)
            }
            val json = org.json.JSONObject()
            for ((k, v) in existing) json.put(k, v)
            context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                .edit()
                .putString(KEY_RECENT_MIRROR_PKGS, json.toString())
                .apply()
        }
    }
}
