package org.weaveworld.axes

import android.app.Application
import androidx.room.Room

class AxesApplication : Application() {
    val repository by lazy {
        Repository(this, Room.databaseBuilder(this, AxesDatabase::class.java, "axes.db")
            .addMigrations(AxesDatabase.migration1To2, AxesDatabase.migration2To3, AxesDatabase.migration3To4).build(), CredentialVault(this))
    }
    override fun onCreate() {
        super.onCreate()
        schedulePeriodicSync(this)
    }
}
