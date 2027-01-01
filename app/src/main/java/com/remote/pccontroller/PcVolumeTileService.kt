package com.remote.pccontroller

import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

/**
 * Quick Settings Tile to toggle hardware-volume-key PC control + lock-screen media controls
 * from anywhere without opening the app.
 */
class PcVolumeTileService : TileService() {

    override fun onStartListening() {
        super.onStartListening()
        refreshTile()
    }

    override fun onClick() {
        super.onClick()
        PcMediaRemoteManager.toggle(this)
        refreshTile()
    }

    private fun refreshTile() {
        val tile = qsTile ?: return
        val enabled = PcMediaRemoteManager.isEnabled(this)
        tile.state = if (enabled) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        tile.label = "PC Volume"
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            tile.subtitle = if (enabled) {
                if (PcMediaRemoteManager.isMuted) "Muted" else "${PcMediaRemoteManager.currentVolume}%"
            } else {
                "Off"
            }
        }
        tile.updateTile()
    }
}
