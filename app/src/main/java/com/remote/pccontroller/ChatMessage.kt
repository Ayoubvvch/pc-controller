package com.remote.pccontroller

import org.json.JSONObject
import java.util.UUID

data class ChatMessage(
    var message: String,
    val isUser: Boolean,
    val time: String,
    val isSuccess: Boolean = true,
    val imageUrl: String? = null,
    val attachmentName: String? = null,
    val isVolumeControl: Boolean = false,
    var volumeLevel: Int = 50,
    val id: String = UUID.randomUUID().toString(),
    val isTransferCard: Boolean = false,
    var transferJobId: String? = null,
    var transferTitle: String = "",
    var transferDetail: String = "",
    var transferProgress: Int = 0,
    var transferBadge: String = "0%",
    var transferCanCancel: Boolean = false,
    var transferState: String = "running" // running, completed, failed, cancelled
) {
    fun toJson(): JSONObject? {
        if (isTransferCard && transferState == "running") return null
        return JSONObject().apply {
            put("message", message)
            put("isUser", isUser)
            put("time", time)
            put("isSuccess", isSuccess)
            if (imageUrl != null) put("imageUrl", imageUrl)
            put("isVolumeControl", isVolumeControl)
            put("volumeLevel", volumeLevel)
            if (isTransferCard) {
                put("isTransferCard", true)
                put("transferTitle", transferTitle)
                put("transferDetail", transferDetail)
                put("transferProgress", if (transferState == "completed") 100 else 0)
                put("transferBadge", transferBadge)
                put("transferState", transferState)
            }
        }
    }

    companion object {
        fun fromJson(obj: JSONObject): ChatMessage {
            return ChatMessage(
                message = obj.optString("message", ""),
                isUser = obj.optBoolean("isUser", false),
                time = obj.optString("time", ""),
                isSuccess = obj.optBoolean("isSuccess", true),
                imageUrl = if (obj.has("imageUrl") && !obj.isNull("imageUrl")) obj.optString("imageUrl") else null,
                isVolumeControl = obj.optBoolean("isVolumeControl", false),
                volumeLevel = obj.optInt("volumeLevel", 50),
                isTransferCard = obj.optBoolean("isTransferCard", false),
                transferTitle = obj.optString("transferTitle", ""),
                transferDetail = obj.optString("transferDetail", ""),
                transferProgress = obj.optInt("transferProgress", 0),
                transferBadge = obj.optString("transferBadge", ""),
                transferCanCancel = false,
                transferState = obj.optString("transferState", "completed")
            )
        }
    }
}
