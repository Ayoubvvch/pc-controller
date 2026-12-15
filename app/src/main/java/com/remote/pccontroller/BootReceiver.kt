package com.remote.pccontroller

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        val action = intent?.action ?: return
        if (action == Intent.ACTION_BOOT_COMPLETED || action == Intent.ACTION_MY_PACKAGE_REPLACED) {
            val prefs = context.getSharedPreferences(PcOutboxSyncEngine.PREFS_NAME, Context.MODE_PRIVATE)
            if (prefs.getBoolean("keep_background", true)) {
                PcBackgroundService.start(context)
            }
        }
    }
}
