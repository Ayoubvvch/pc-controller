package com.remote.pccontroller

import android.content.res.ColorStateList
import android.graphics.Color
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ProgressBar
import android.widget.TextView
import androidx.recyclerview.widget.RecyclerView

class TransferCardAdapter(
    private val items: List<ChatMessage>,
    private val onCancel: (ChatMessage) -> Unit
) : RecyclerView.Adapter<TransferCardAdapter.ViewHolder>() {

    companion object {
        const val PAYLOAD_PROGRESS = "PAYLOAD_PROGRESS"
    }

    class ViewHolder(view: View) : RecyclerView.ViewHolder(view) {
        val tvTitle: TextView = view.findViewById(R.id.tvTransferTitle)
        val tvBadge: TextView = view.findViewById(R.id.tvTransferBadge)
        val pb: ProgressBar = view.findViewById(R.id.pbTransfer)
        val tvDetail: TextView = view.findViewById(R.id.tvTransferDetail)
        val btnCancel: TextView = view.findViewById(R.id.btnCancelTransferCard)
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): ViewHolder {
        return ViewHolder(LayoutInflater.from(parent.context).inflate(R.layout.item_transfer_card, parent, false))
    }

    override fun onBindViewHolder(holder: ViewHolder, position: Int, payloads: MutableList<Any>) {
        if (payloads.contains(PAYLOAD_PROGRESS)) {
            bind(holder, items[position])
            return
        }
        super.onBindViewHolder(holder, position, payloads)
    }

    override fun onBindViewHolder(holder: ViewHolder, position: Int) {
        bind(holder, items[position])
    }

    private fun bind(holder: ViewHolder, item: ChatMessage) {
        holder.tvTitle.text = item.transferTitle
        holder.tvDetail.text = item.transferDetail
        holder.tvBadge.text = item.transferBadge

        val color = when (item.transferState) {
            "completed" -> Color.parseColor("#10B981")
            "failed" -> Color.parseColor("#F43F5E")
            "cancelled" -> Color.parseColor("#F59E0B")
            else -> Color.parseColor("#38BDF8")
        }
        holder.tvBadge.setTextColor(color)
        holder.pb.progressTintList = ColorStateList.valueOf(color)

        if (item.transferProgress < 0) {
            holder.pb.isIndeterminate = true
        } else {
            holder.pb.isIndeterminate = false
            holder.pb.progress = item.transferProgress.coerceIn(0, 100)
        }

        if (item.transferCanCancel && item.transferState == "running") {
            holder.btnCancel.visibility = View.VISIBLE
            holder.btnCancel.setOnClickListener { onCancel(item) }
        } else {
            holder.btnCancel.visibility = View.GONE
            holder.btnCancel.setOnClickListener(null)
        }
    }

    override fun getItemCount(): Int = items.size
}
