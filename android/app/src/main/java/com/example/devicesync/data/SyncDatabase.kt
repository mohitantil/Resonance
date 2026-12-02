package com.example.devicesync.data

import android.content.Context
import androidx.room.Database
import androidx.room.Room
import androidx.room.RoomDatabase
import androidx.room.migration.Migration
import androidx.sqlite.db.SupportSQLiteDatabase

@Database(
    entities = [ClipboardItem::class, TransferItem::class, TrustedDevice::class],
    version = 4,
    exportSchema = false
)
abstract class SyncDatabase : RoomDatabase() {

    abstract fun clipboardDao(): ClipboardDao
    abstract fun transferDao(): TransferDao
    abstract fun trustedDeviceDao(): TrustedDeviceDao

    companion object {
        @Volatile
        private var INSTANCE: SyncDatabase? = null

        internal val MIGRATION_3_4_SQL = arrayOf(
            "ALTER TABLE trusted_devices ADD COLUMN platform TEXT NOT NULL DEFAULT 'unknown'",
            "ALTER TABLE trusted_devices ADD COLUMN identityKey TEXT NOT NULL DEFAULT ''"
        )

        val MIGRATION_3_4 = object : Migration(3, 4) {
            override fun migrate(db: SupportSQLiteDatabase) {
                for (sql in MIGRATION_3_4_SQL) {
                    db.execSQL(sql)
                }
            }
        }

        fun getInstance(context: Context): SyncDatabase {
            return INSTANCE ?: synchronized(this) {
                val instance = Room.databaseBuilder(
                    context.applicationContext,
                    SyncDatabase::class.java,
                    "sync_database"
                )
                .addMigrations(MIGRATION_3_4)
                .fallbackToDestructiveMigrationOnDowngrade(true)
                .build()
                INSTANCE = instance
                instance
            }
        }
    }
}
