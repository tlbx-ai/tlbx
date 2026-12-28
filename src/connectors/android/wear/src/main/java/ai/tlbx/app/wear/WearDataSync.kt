package ai.tlbx.app.wear

import android.content.Context
import android.net.Uri
import com.google.android.gms.wearable.DataEvent
import com.google.android.gms.wearable.DataEventBuffer
import com.google.android.gms.wearable.DataMapItem
import com.google.android.gms.wearable.MessageEvent
import com.google.android.gms.wearable.Wearable
import com.google.android.gms.wearable.WearableListenerService
import org.json.JSONObject

internal object WearPhoneClient {
    const val PATH_STATE = "/tlbx/state"
    const val PATH_VOICE_CHANNEL = "/tlbx/voice/audio"
    const val PATH_RECORDING_PREFIX = "/tlbx/recording/"
    const val PATH_RES_SESSION_HISTORY = "/tlbx/res/session_history"
    const val PATH_RES_INSTANT_SESSION = "/tlbx/res/instant_session"
    const val PATH_ACK_RECORDING = "/tlbx/ack/recording"

    private const val PATH_CMD_REFRESH = "/tlbx/cmd/refresh"
    private const val PATH_CMD_APPROVAL = "/tlbx/cmd/approval"
    private const val PATH_CMD_SEND_PROMPT = "/tlbx/cmd/send_prompt"
    private const val PATH_CMD_INSTANT_SESSION = "/tlbx/cmd/instant_session"
    private const val PATH_CMD_CTRL_C = "/tlbx/cmd/ctrl_c"
    private const val PATH_CMD_INTERRUPT = "/tlbx/cmd/interrupt"
    private const val PATH_CMD_SESSION_HISTORY = "/tlbx/cmd/session_history"
    private const val PATH_CMD_OPEN_PHONE = "/tlbx/cmd/open_phone"

    fun pullLatestState(context: Context) {
        val app = context.applicationContext
        runCatching {
            val uri = Uri.Builder().scheme("wear").path(PATH_STATE).build()
            Wearable.getDataClient(app).getDataItems(uri)
                .addOnSuccessListener { buffer ->
                    try {
                        for (item in buffer) {
                            if (item.uri.path == PATH_STATE) {
                                val json = DataMapItem.fromDataItem(item).dataMap.getString("json")
                                if (!json.isNullOrBlank()) {
                                    WearStateStore.saveAndBroadcast(app, json)
                                }
                            }
                        }
                    } finally {
                        buffer.release()
                    }
                }
        }
    }

    fun requestRefresh(context: Context, onResult: ((Boolean) -> Unit)? = null) {
        pullLatestState(context)
        sendCommand(context, PATH_CMD_REFRESH, "{}", onResult)
    }

    fun requestSessionHistory(context: Context, sessionId: String, onResult: ((Boolean) -> Unit)? = null) {
        val payload = JSONObject().put("sessionId", sessionId).toString()
        sendCommand(context, PATH_CMD_SESSION_HISTORY, payload, onResult)
    }

    fun decideApproval(
        context: Context,
        approval: WearApproval,
        approve: Boolean,
        onResult: ((Boolean) -> Unit)? = null,
    ) {
        val payload = JSONObject()
            .put("kind", approval.kind)
            .put("id", approval.id)
            .put("sessionId", approval.sessionId)
            .put("peerNodeId", approval.peerNodeId)
            .put("approve", approve)
            .toString()
        sendCommand(context, PATH_CMD_APPROVAL, payload, onResult)
    }

    fun sendPrompt(
        context: Context,
        sessionId: String,
        text: String,
        onResult: ((Boolean) -> Unit)? = null,
    ) {
        val payload = JSONObject()
            .put("sessionId", sessionId)
            .put("text", text)
            .toString()
        sendCommand(context, PATH_CMD_SEND_PROMPT, payload, onResult)
    }

    fun createInstantSession(
        context: Context,
        text: String,
        onResult: ((Boolean) -> Unit)? = null,
    ) {
        val payload = JSONObject()
            .put("text", text)
            .toString()
        sendCommand(context, PATH_CMD_INSTANT_SESSION, payload, onResult)
    }

    fun sendInterrupt(
        context: Context,
        sessionId: String,
        isAcp: Boolean,
        onResult: ((Boolean) -> Unit)? = null,
    ) {
        val payload = JSONObject()
            .put("sessionId", sessionId)
            .put("isAcp", isAcp)
            .toString()
        sendCommand(context, if (isAcp) PATH_CMD_INTERRUPT else PATH_CMD_CTRL_C, payload, onResult)
    }

    fun sendCtrlC(
        context: Context,
        sessionId: String,
        onResult: ((Boolean) -> Unit)? = null,
    ) {
        val payload = JSONObject().put("sessionId", sessionId).toString()
        sendCommand(context, PATH_CMD_CTRL_C, payload, onResult)
    }

    fun openOnPhone(context: Context, onResult: ((Boolean) -> Unit)? = null) {
        sendCommand(context, PATH_CMD_OPEN_PHONE, "{}", onResult)
    }

    fun findTargetNode(context: Context, onResult: (String?) -> Unit) {
        val app = context.applicationContext
        runCatching {
            Wearable.getNodeClient(app).connectedNodes
                .addOnSuccessListener { nodes ->
                    val target = nodes.firstOrNull { it.isNearby } ?: nodes.firstOrNull()
                    onResult(target?.id)
                }
                .addOnFailureListener { onResult(null) }
        }.onFailure { onResult(null) }
    }

    private fun sendCommand(
        context: Context,
        path: String,
        payload: String,
        onResult: ((Boolean) -> Unit)?,
    ) {
        val app = context.applicationContext
        val bytes = payload.toByteArray(Charsets.UTF_8)
        findTargetNode(app) { nodeId ->
            if (nodeId == null) {
                onResult?.invoke(false)
                return@findTargetNode
            }
            runCatching {
                Wearable.getMessageClient(app).sendMessage(nodeId, path, bytes)
                    .addOnSuccessListener { onResult?.invoke(true) }
                    .addOnFailureListener { onResult?.invoke(false) }
            }.onFailure { onResult?.invoke(false) }
        }
    }
}

internal class WearDataListenerService : WearableListenerService() {
    override fun onDataChanged(dataEvents: DataEventBuffer) {
        try {
            for (event in dataEvents) {
                if (event.type == DataEvent.TYPE_CHANGED && event.dataItem.uri.path == WearPhoneClient.PATH_STATE) {
                    val json = DataMapItem.fromDataItem(event.dataItem).dataMap.getString("json")
                    if (!json.isNullOrBlank()) {
                        WearStateStore.saveAndBroadcast(applicationContext, json)
                    }
                    if (WearRecordingStore.pendingCount(applicationContext) > 0) {
                        WearRecordingStore.uploadPendingAsync(applicationContext)
                    }
                }
            }
        } finally {
            dataEvents.release()
        }
    }

    override fun onMessageReceived(messageEvent: MessageEvent) {
        when (messageEvent.path) {
            WearPhoneClient.PATH_RES_SESSION_HISTORY -> {
                val json = messageEvent.data.toString(Charsets.UTF_8)
                WearStateStore.updateSessionHistory(json)
            }
            WearPhoneClient.PATH_RES_INSTANT_SESSION -> {
                val json = messageEvent.data.toString(Charsets.UTF_8)
                WearStateStore.notifyInstantSessionResult(json)
            }
            WearPhoneClient.PATH_ACK_RECORDING -> {
                val id = messageEvent.data.toString(Charsets.UTF_8).trim()
                if (id.isNotBlank()) {
                    WearRecordingStore.markUploaded(applicationContext, id)
                }
            }
        }
    }
}
