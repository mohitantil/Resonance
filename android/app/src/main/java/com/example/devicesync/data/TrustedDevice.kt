package com.example.devicesync.data

import androidx.room.ColumnInfo
import androidx.room.Entity
import androidx.room.PrimaryKey

/**
 * Persistent record of a paired peer device pinned by its ECDSA public identity key.
 * Once stored, future connections from this deviceId require a valid signature matching identityKey.
 */
@Entity(tableName = "trusted_devices")
data class TrustedDevice(
    @PrimaryKey
    val deviceId: String,           // Unique ID sent during key_exchange
    val deviceName: String,         // Human-readable machine/device name
    val approvedAt: Long,           // Epoch milliseconds when first approved
    @ColumnInfo(defaultValue = "unknown")
    val platform: String = "unknown",
    @ColumnInfo(defaultValue = "")
    val identityKey: String = ""
)
