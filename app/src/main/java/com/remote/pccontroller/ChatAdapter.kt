package com.remote.pccontroller

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.util.LruCache
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.ProgressBar
import android.widget.SeekBar
import android.widget.TextView
import androidx.recyclerview.widget.RecyclerView
import okhttp3.Call
import okhttp3.Callback
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import java.io.IOException

class ChatAdapter(
    private val messages: List<ChatMessage>,
    private val client: OkHttpClient,
    private val onImageClick: ((String) -> Unit)? = null,
    private val onImageDownload: ((String) -> Unit)? = null,
    private val onImageGallery: ((String) -> Unit)? = null,
    private val onVolumeChanged: ((Int) -> Unit)? = null,
    private val onMuteClick: (() -> Unit)? = null,
    private val onCancelTransfer: ((ChatMessage) -> Unit)? = null
) : RecyclerView.Adapter<RecyclerView.ViewHolder>() {

    companion object {
        private const val TYPE_USER = 1
        private const val TYPE_PC = 2
        const val PAYLOAD_TRANSFER_PROGRESS = "PAYLOAD_TRANSFER_PROGRESS"
        val imageMemoryCache = LruCache<String, Bitmap>(16 * 1024 * 1024)
    }

    override fun getItemViewType(position: Int): Int {
        return if (messages[position].isUser) TYPE_USER else TYPE_PC
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
        val inflater = LayoutInflater.from(parent.context)
        return if (viewType == TYPE_USER) {
            UserViewHolder(inflater.inflate(R.layout.item_message_user, parent, false))
        } else {
            PcViewHolder(inflater.inflate(R.layout.item_message_pc, parent, false))
        }
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int, payloads: MutableList<Any>) {
        if (payloads.contains(PAYLOAD_TRANSFER_PROGRESS) && holder is PcViewHolder) {
            bindTransferCard(holder, messages[position])
            return
        }
        super.onBindViewHolder(holder, position, payloads)
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
        val item = messages[position]
        if (holder is UserViewHolder) {
            holder.tvMessage.text = item.message
            holder.tvTime.text = item.time
        } else if (holder is PcViewHolder) {
            holder.tvMessage.visibility = if (item.message.isNotEmpty()) View.VISIBLE else View.GONE
            holder.tvMessage.text = item.message
            holder.tvTime.text = item.time

            bindTransferCard(holder, item)

            val imageUrl = item.imageUrl
            if (!imageUrl.isNullOrEmpty()) {
                holder.layoutImageContainer.visibility = View.VISIBLE
                holder.layoutImageActions.visibility = View.VISIBLE
                holder.ivScreenshot.tag = imageUrl

                val cached = imageMemoryCache.get(imageUrl)
                if (cached != null) {
                    holder.ivScreenshot.setImageBitmap(cached)
                    holder.pbImageLoading.visibility = View.GONE
                } else {
                    holder.ivScreenshot.setImageDrawable(null)
                    holder.pbImageLoading.visibility = View.VISIBLE

                    val req = Request.Builder().url(imageUrl).build()
                    client.newCall(req).enqueue(object : Callback {
                        override fun onFailure(call: Call, e: IOException) {
                            holder.ivScreenshot.post {
                                if (holder.ivScreenshot.tag == imageUrl) {
                                    holder.pbImageLoading.visibility = View.GONE
                                }
                            }
                        }

                        override fun onResponse(call: Call, response: Response) {
                            if (response.isSuccessful) {
                                val bytes = response.body?.bytes()
                                response.close()
                                if (bytes != null) {
                                    val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                                    if (bitmap != null) {
                                        imageMemoryCache.put(imageUrl, bitmap)
                                        holder.ivScreenshot.post {
                                            if (holder.ivScreenshot.tag == imageUrl) {
                                                holder.ivScreenshot.setImageBitmap(bitmap)
                                                holder.pbImageLoading.visibility = View.GONE
                                            }
                                        }
                                        return
                                    }
                                }
                            } else {
                                response.close()
                            }
                            holder.ivScreenshot.post {
                                if (holder.ivScreenshot.tag == imageUrl) {
                                    holder.pbImageLoading.visibility = View.GONE
                                }
                            }
                        }
                    })
                }

                holder.ivScreenshot.setOnClickListener { onImageClick?.invoke(imageUrl) }
                holder.btnQuickZoom.setOnClickListener { onImageClick?.invoke(imageUrl) }
                holder.btnQuickDownload.setOnClickListener { onImageDownload?.invoke(imageUrl) }
                holder.btnQuickGallery.setOnClickListener { onImageGallery?.invoke(imageUrl) }
            } else {
                holder.layoutImageContainer.visibility = View.GONE
                holder.layoutImageActions.visibility = View.GONE
                holder.ivScreenshot.setOnClickListener(null)
            }

            if (item.isVolumeControl) {
                holder.layoutVolumeControl.visibility = View.VISIBLE
                holder.tvVolumePercent.text = "${item.volumeLevel}%"
                holder.sbVolume.progress = item.volumeLevel

                holder.sbVolume.setOnTouchListener { v, _ ->
                    v.parent?.requestDisallowInterceptTouchEvent(true)
                    false
                }

                holder.sbVolume.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                    override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                        if (fromUser) {
                            item.volumeLevel = progress
                            holder.tvVolumePercent.text = "$progress%"
                            onVolumeChanged?.invoke(progress)
                        }
                    }

                    override fun onStartTrackingTouch(seekBar: SeekBar?) {}

                    override fun onStopTrackingTouch(seekBar: SeekBar?) {
                        val progress = seekBar?.progress ?: item.volumeLevel
                        item.volumeLevel = progress
                        holder.tvVolumePercent.text = "$progress%"
                        onVolumeChanged?.invoke(progress)
                    }
                })

                val applyPreset = { vol: Int ->
                    item.volumeLevel = vol
                    holder.sbVolume.progress = vol
                    holder.tvVolumePercent.text = "$vol%"
                    onVolumeChanged?.invoke(vol)
                }

                holder.btnVolMute.setOnClickListener { onMuteClick?.invoke() }
                holder.btnVol15.setOnClickListener { applyPreset(15) }
                holder.btnVol30.setOnClickListener { applyPreset(30) }
                holder.btnVol50.setOnClickListener { applyPreset(50) }
                holder.btnVol75.setOnClickListener { applyPreset(75) }
                holder.btnVol100.setOnClickListener { applyPreset(100) }
            } else {
                holder.layoutVolumeControl.visibility = View.GONE
                holder.sbVolume.setOnSeekBarChangeListener(null)
                holder.sbVolume.setOnTouchListener(null)
            }
        }
    }

    private fun bindTransferCard(holder: PcViewHolder, item: ChatMessage) {
        if (!item.isTransferCard) {
            holder.layoutTransferCard.visibility = View.GONE
            return
        }
        holder.layoutTransferCard.visibility = View.VISIBLE
        holder.tvTransferTitle.text = item.transferTitle
        holder.tvTransferDetail.text = item.transferDetail
        holder.tvTransferBadge.text = item.transferBadge

        val badgeColor = when (item.transferState) {
            "completed" -> Color.parseColor("#10B981")
            "failed" -> Color.parseColor("#F43F5E")
            "cancelled" -> Color.parseColor("#F59E0B")
            else -> Color.parseColor("#38BDF8")
        }
        holder.tvTransferBadge.setTextColor(badgeColor)
        holder.pbTransfer.progressTintList = android.content.res.ColorStateList.valueOf(badgeColor)

        if (item.transferProgress < 0) {
            holder.pbTransfer.isIndeterminate = true
        } else {
            holder.pbTransfer.isIndeterminate = false
            holder.pbTransfer.progress = item.transferProgress.coerceIn(0, 100)
        }

        if (item.transferCanCancel && item.transferState == "running") {
            holder.btnCancelTransferCard.visibility = View.VISIBLE
            holder.btnCancelTransferCard.setOnClickListener { onCancelTransfer?.invoke(item) }
        } else {
            holder.btnCancelTransferCard.visibility = View.GONE
            holder.btnCancelTransferCard.setOnClickListener(null)
        }
    }

    override fun getItemCount(): Int = messages.size

    class UserViewHolder(itemView: View) : RecyclerView.ViewHolder(itemView) {
        val tvMessage: TextView = itemView.findViewById(R.id.tvMessage)
        val tvTime: TextView = itemView.findViewById(R.id.tvTime)
    }

    class PcViewHolder(itemView: View) : RecyclerView.ViewHolder(itemView) {
        val tvMessage: TextView = itemView.findViewById(R.id.tvMessage)
        val tvTime: TextView = itemView.findViewById(R.id.tvTime)
        val tvSender: TextView = itemView.findViewById(R.id.tvSender)

        val layoutTransferCard: View = itemView.findViewById(R.id.layoutTransferCard)
        val tvTransferTitle: TextView = itemView.findViewById(R.id.tvTransferTitle)
        val tvTransferBadge: TextView = itemView.findViewById(R.id.tvTransferBadge)
        val pbTransfer: ProgressBar = itemView.findViewById(R.id.pbTransfer)
        val tvTransferDetail: TextView = itemView.findViewById(R.id.tvTransferDetail)
        val btnCancelTransferCard: TextView = itemView.findViewById(R.id.btnCancelTransferCard)

        val layoutImageContainer: View = itemView.findViewById(R.id.layoutImageContainer)
        val ivScreenshot: ImageView = itemView.findViewById(R.id.ivScreenshot)
        val pbImageLoading: ProgressBar = itemView.findViewById(R.id.pbImageLoading)
        val layoutImageActions: View = itemView.findViewById(R.id.layoutImageActions)
        val btnQuickZoom: TextView = itemView.findViewById(R.id.btnQuickZoom)
        val btnQuickDownload: TextView = itemView.findViewById(R.id.btnQuickDownload)
        val btnQuickGallery: TextView = itemView.findViewById(R.id.btnQuickGallery)

        val layoutVolumeControl: View = itemView.findViewById(R.id.layoutVolumeControl)
        val tvVolumePercent: TextView = itemView.findViewById(R.id.tvVolumePercent)
        val sbVolume: SeekBar = itemView.findViewById(R.id.sbVolume)
        val btnVolMute: TextView = itemView.findViewById(R.id.btnVolMute)
        val btnVol15: TextView = itemView.findViewById(R.id.btnVol15)
        val btnVol30: TextView = itemView.findViewById(R.id.btnVol30)
        val btnVol50: TextView = itemView.findViewById(R.id.btnVol50)
        val btnVol75: TextView = itemView.findViewById(R.id.btnVol75)
        val btnVol100: TextView = itemView.findViewById(R.id.btnVol100)
    }
}
