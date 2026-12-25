package ai.tlbx.app

import com.google.android.gms.wearable.ChannelClient
import com.google.android.gms.wearable.MessageEvent
import com.google.android.gms.wearable.WearableListenerService

/** Receives Wear OS commands, live voice channels, and meeting recordings from the paired Pixel Watch. */
internal class PhoneWearListenerService : WearableListenerService() {
    override fun onMessageReceived(messageEvent: MessageEvent) {
        val path = messageEvent.path
        if (!path.startsWith("/tlbx/cmd/")) return
        val payload = messageEvent.data.toString(Charsets.UTF_8)
        WearBridge.handleWatchCommand(applicationContext, path, payload)
    }

    override fun onChannelOpened(channel: ChannelClient.Channel) {
        val path = channel.path
        when {
            path == WearBridge.PATH_VOICE_CHANNEL -> WearVoiceRelay.handleChannel(applicationContext, channel)
            path.startsWith(WearBridge.PATH_RECORDING_PREFIX) ->
                PhoneRecordingUploader.handleIncomingChannel(applicationContext, channel)
        }
    }
}
