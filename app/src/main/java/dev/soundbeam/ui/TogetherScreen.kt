package dev.soundbeam.ui

import android.content.Intent
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.unit.dp
import dev.soundbeam.Engine
import dev.soundbeam.PlaceKind
import dev.soundbeam.R
import dev.soundbeam.Screen
import dev.soundbeam.live.DualAudio
import dev.soundbeam.live.LiveReceiverService
import dev.soundbeam.live.LiveReceiverState
import dev.soundbeam.live.LiveTiming
import kotlinx.coroutines.delay

@Composable
fun TogetherScreen(screen: Screen?, back: () -> Unit) = SubPage("Watch together", back) {
    Text(
        "Two people, one movie, each with their own headphones. Made for trips, flights and late nights.", Modifier.padding(horizontal = 8.dp),
        style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
    )
    TwoHeadphonesCard()
    FriendPhoneCard(screen)
}

@Composable
private fun Badge(text: String, good: Boolean) {
    Box(
        Modifier.clip(RoundedCornerShape(50))
            .background(if (good) MaterialTheme.colorScheme.primary.copy(alpha = 0.14f) else MaterialTheme.colorScheme.surfaceVariant)
            .padding(horizontal = 10.dp, vertical = 4.dp),
    ) {
        Text(
            text,
            style = MaterialTheme.typography.labelMedium,
            color = if (good) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

@Composable
private fun NumberedStep(n: Int, text: String, button: String? = null, onClick: () -> Unit = {}) {
    Row(Modifier.padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
        Box(
            Modifier.size(26.dp).clip(CircleShape).background(MaterialTheme.colorScheme.primary),
            contentAlignment = Alignment.Center,
        ) { Text("$n", color = MaterialTheme.colorScheme.onPrimary, style = MaterialTheme.typography.labelLarge) }
        Spacer(Modifier.width(12.dp))
        Text(text, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.weight(1f))
        if (button != null) {
            Spacer(Modifier.width(8.dp))
            FilledTonalButton(onClick = onClick) { Text(button) }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun TwoHeadphonesCard() {
    val ctx = LocalContext.current
    val kind = remember { DualAudio.kind(ctx) }
    var headphones by remember { mutableStateOf(DualAudio.connectedHeadphones(ctx)) }
    LaunchedEffect(Unit) {
        while (true) {
            delay(2000)
            headphones = DualAudio.connectedHeadphones(ctx)
        }
    }

    Card(shape = RoundedCornerShape(24.dp), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLowest)) {
        Column(Modifier.padding(20.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(painterResource(R.drawable.ic_headphones), null, tint = MaterialTheme.colorScheme.primary)
                Spacer(Modifier.width(10.dp))
                Text("Two headphones on this phone", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
            }
            Spacer(Modifier.height(8.dp))
            if (kind == DualAudio.Kind.NONE) {
                Badge("Not available on this phone", good = false)
                Spacer(Modifier.height(8.dp))
                Text(
                    "This phone can only play to one Bluetooth headphone at a time. Use your friend's phone instead, see below.",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                return@Column
            }
            Badge("Best choice · no extra delay", good = true)
            Spacer(Modifier.height(8.dp))
            Text(
                if (kind == DualAudio.Kind.SAMSUNG) {
                    "Your Samsung phone can play to two Bluetooth headphones at once (Dual Audio). " +
                        "The phone keeps both perfectly in sync with the video."
                } else {
                    "Your phone can share audio to two LE Audio headphones at once (Audio sharing). " +
                        "Works with newer headphones such as Pixel Buds Pro 2, Galaxy Buds 2 Pro and later, and recent Sony models."
                },
                style = MaterialTheme.typography.bodyMedium,
            )
            Spacer(Modifier.height(8.dp))
            NumberedStep(1, "Connect both headphones to this phone.", "Bluetooth") { DualAudio.openBluetoothSettings(ctx) }
            if (kind == DualAudio.Kind.SAMSUNG) {
                NumberedStep(2, "Tick both headphones in the list that opens.", "Choose") { DualAudio.openOutputPicker(ctx) }
            } else {
                NumberedStep(2, "Turn on Audio sharing and add the second headphones.", "Open") { DualAudio.openAudioSharing(ctx) }
            }
            NumberedStep(3, "Start your movie in any app. That's all: SoundBeam isn't needed for the sound.")
            Spacer(Modifier.height(4.dp))
            Text(
                if (headphones.isEmpty()) "No Bluetooth headphones connected right now." else "Connected now:",
                style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            if (headphones.isNotEmpty()) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    headphones.forEach { h ->
                        AssistChip(
                            onClick = {},
                            label = { Text(h) },
                            leadingIcon = { Icon(painterResource(R.drawable.ic_headphones), null, Modifier.size(18.dp)) },
                        )
                    }
                }
            }
        }
    }
}

private enum class Role { SHARE, LISTEN }

@Composable
private fun FriendPhoneCard(screen: Screen?) {
    val listening by LiveReceiverState.listening.collectAsState()
    var role by rememberSaveable { mutableStateOf(if (listening) Role.LISTEN else Role.SHARE) }

    Card(shape = RoundedCornerShape(24.dp), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLowest)) {
        Column(Modifier.padding(20.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(painterResource(R.drawable.ic_phone), null, tint = MaterialTheme.colorScheme.primary)
                Spacer(Modifier.width(10.dp))
                Text("Use your friend's phone", style = MaterialTheme.typography.titleMedium)
            }
            Spacer(Modifier.height(8.dp))
            Badge("Any phone, any headphones", good = true)
            Spacer(Modifier.height(8.dp))
            Text(
                "Your phone sends the movie's sound straight to your friend's phone, which plays it on their headphones. " +
                    "Both phones need SoundBeam.",
                style = MaterialTheme.typography.bodyMedium,
            )
            Spacer(Modifier.height(14.dp))
            SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                SegmentedButton(
                    selected = role == Role.SHARE, onClick = { role = Role.SHARE },
                    shape = SegmentedButtonDefaults.itemShape(0, 2),
                ) { Text("I have the movie") }
                SegmentedButton(
                    selected = role == Role.LISTEN, onClick = { role = Role.LISTEN },
                    shape = SegmentedButtonDefaults.itemShape(1, 2),
                ) { Text("I'm listening") }
            }
            Spacer(Modifier.height(12.dp))
            if (role == Role.SHARE) ShareSide() else ListenSide(screen)
        }
    }
}

@Composable
private fun ShareSide() {
    val board by Engine.home.board.collectAsState()
    val friends = board.places.filter { it.kind == PlaceKind.FRIEND }

    NumberedStep(1, "On your friend's phone: open SoundBeam, tap the two people at the top, then \"I'm listening\".")
    NumberedStep(2, "Tap their phone below. Your own headphones stay connected to this phone.")
    NumberedStep(3, "Start your movie in any app.")
    val ctx = LocalContext.current
    val dual = remember { DualAudio.kind(ctx) != DualAudio.Kind.NONE }
    Text(
        "Your friend hears the movie 0.2 to 0.4 seconds late: Android hands its sound on slowly, and Bluetooth headphones take their time. " +
            "It's less if you wear Bluetooth headphones yourself, since the picture waits for yours." + if (dual) " Two headphones on this phone, above, have no such delay." else "",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 6.dp),
    )
    Text(
        "No Wi-Fi (plane, train, car)? Turn on this phone's hotspot and let your friend's phone join it.",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(vertical = 6.dp),
    )
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text("Phones that listen", style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
        if (board.searching) CircularProgressIndicator(Modifier.padding(14.dp).size(20.dp), strokeWidth = 2.dp)
        else IconButton(onClick = { Engine.home.search() }) { Icon(Icons.Default.Refresh, "Look for phones again") }
    }
    if (friends.isEmpty()) Text(
        if (board.searching) "Looking…" else "None found yet. Is your friend's phone listening, and on the same Wi-Fi or your hotspot?",
        style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
    )
    for (p in friends) PlaceRow(p, others = true, askFirst = false, play = { Engine.home.toggle(p.id) }, toggle = { Engine.home.toggle(p.id) }, setVolume = { Engine.home.setVolume(p.id, it) })
}

@Composable
private fun ListenSide(screen: Screen?) {
    val listening by LiveReceiverState.listening.collectAsState()
    val sender by LiveReceiverState.sender.collectAsState()
    val timing by LiveReceiverState.timing.collectAsState()
    val error by LiveReceiverState.error.collectAsState()

    NumberedStep(1, "Connect your headphones to this phone.")
    NumberedStep(2, "Tap Start listening, then ask your friend to pick \"${Engine.phoneName}\" on their phone or PC.")
    Spacer(Modifier.height(8.dp))

    if (listening) {
        Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer), shape = RoundedCornerShape(16.dp)) {
            Row(Modifier.padding(16.dp).fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                if (sender == null) {
                    CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.5.dp)
                } else {
                    Icon(Icons.Default.CheckCircle, null, tint = MaterialTheme.colorScheme.primary)
                }
                Spacer(Modifier.width(14.dp))
                Column {
                    Text(
                        if (sender == null) "Waiting for your friend…" else "Listening to $sender",
                        style = MaterialTheme.typography.titleMedium,
                    )
                    Text(
                        if (sender == null) "This phone shows up as \"${Engine.phoneName}\"." else timing?.let(::inStep) ?: "Nothing plays there right now.",
                        style = MaterialTheme.typography.bodySmall,
                    )
                }
            }
        }
        timing?.let(::closer)?.let {
            Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 10.dp))
        }
        Spacer(Modifier.height(12.dp))
        Button(
            onClick = { screen?.run { startService(Intent(this, LiveReceiverService::class.java).setAction(LiveReceiverService.ACTION_STOP)) } },
            modifier = Modifier.fillMaxWidth().height(52.dp),
            colors = ButtonDefaults.buttonColors(
                containerColor = MaterialTheme.colorScheme.errorContainer,
                contentColor = MaterialTheme.colorScheme.onErrorContainer,
            ),
        ) { Text("Stop listening", style = MaterialTheme.typography.titleMedium) }
    } else {
        Button(onClick = { screen?.run { startForegroundService(Intent(this, LiveReceiverService::class.java)) } }, modifier = Modifier.fillMaxWidth().height(52.dp)) {
            Icon(painterResource(R.drawable.ic_headphones), null)
            Spacer(Modifier.width(8.dp))
            Text("Start listening", style = MaterialTheme.typography.titleMedium)
        }
    }
    error?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(top = 8.dp)) }
}

/** How the sound fits the picture, for the one who listens. */
internal fun inStep(t: LiveTiming): String {
    val b = t.behind ?: return "Delay about ${tens(t.delay)} ms" + own(t)
    return when {
        b <= 60 -> "In step with the picture"
        !t.noticed -> "In step with the picture (${tens(b)} ms, too little to notice)"
        else -> "About ${tens(b)} ms behind the picture" + own(t)
    }
}

/** What brings the sound closer to the picture, if it's late. */
internal fun closer(t: LiveTiming): String? = when {
    !t.noticed -> null
    t.headphones >= 60 -> "Bluetooth headphones are always a little late, and the picture doesn't wait for yours. Wired ones or this phone's speaker have no such delay. " +
        "Or your friend plays the movie's sound on Bluetooth headphones too: the picture waits for those."
    else -> "It's less when your friend plays the movie's sound on Bluetooth headphones: the picture waits for those."
}

private fun own(t: LiveTiming) = when {
    t.headphones < 60 -> ""
    t.headphones > (t.behind ?: t.delay) - 10 -> ", because of the Bluetooth headphones"
    else -> ", ${tens(t.headphones)} of them from the Bluetooth headphones"
}

private fun tens(ms: Int) = (ms + 5) / 10 * 10
