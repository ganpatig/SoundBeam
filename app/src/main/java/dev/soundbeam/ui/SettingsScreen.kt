package dev.soundbeam.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PersistableBundle
import android.os.PowerManager
import android.provider.Settings
import androidx.compose.animation.animateContentSize
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.KeyboardArrowDown
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.unit.dp
import dev.soundbeam.Engine
import dev.soundbeam.R
import dev.soundbeam.Screen
import dev.soundbeam.core.SpeakerView
import dev.soundbeam.handoff.BtControl
import dev.soundbeam.handoff.Devices
import dev.soundbeam.handoff.HopTile
import dev.soundbeam.handoff.Proto
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlin.math.abs

/** Everything that isn't choosing a place to play. */
@Composable
fun SettingsScreen(screen: Screen?, bluetoothAllowed: Boolean, back: () -> Unit, sound: () -> Unit) = SubPage("Settings", back) {
    val change by Engine.home.changes.collectAsState()
    YourDevices(change)
    YourHeadphones(screen, bluetoothAllowed, change)
    YourSpeakers(change, sound)
    More(screen, change)
    ThisPhone(screen)
    Help(screen)
}

@Composable
private fun ColumnScope.Title(text: String, more: String? = null) {
    Text(text, Modifier.padding(start = 8.dp, top = 12.dp), style = MaterialTheme.typography.titleMedium)
    if (more != null) Text(more, Modifier.padding(horizontal = 8.dp), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
}

@Composable
private fun Line() = HorizontalDivider(Modifier.padding(vertical = 14.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f))

@Composable
private fun Note(text: String, modifier: Modifier = Modifier, problem: Boolean = false) =
    Text(text, modifier, style = MaterialTheme.typography.bodySmall, color = if (problem) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant)

/** [secret]: Android's note about what was copied doesn't show it (13 and later). */
internal fun copy(c: Context, text: String, secret: Boolean = false) = c.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("SoundBeam", text).apply {
    if (secret) description.extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) }
})

// ------------------------------------------------------------------------------ your devices

@Composable
private fun ColumnScope.YourDevices(change: Int) {
    val ctx = LocalContext.current
    var code by remember(change) { mutableStateOf(Devices.code(ctx)) }
    var typing by rememberSaveable { mutableStateOf(false) }
    var typed by rememberSaveable { mutableStateOf("") }
    var said by remember { mutableStateOf<String?>(null) }
    var leaving by remember { mutableStateOf(false) }
    fun join() {
        val c = Proto.normalize(typed)
        said = when {
            c.length < 8 -> "That code is too short. Pair codes look like K7Q2-M9XP-4HDT."
            c == Proto.normalize(code) -> "That's already this phone's code."
            else -> {
                code = c.chunked(4).joinToString("-")
                Devices.setCode(ctx, code)
                typing = false
                typed = ""
                "Joined. Your devices with this code show up here within a few seconds, when they're on the same Wi-Fi."
            }
        }
    }
    Title("Your devices", "Phones and PCs with the same pair code belong together: speakers and headphones move between them, and each can change the other's volume. They talk to each other directly, encrypted. There's no account and no server.")
    Section {
        if (code.isNotEmpty()) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Note("Pair code")
                    Text(code, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.SemiBold)
                }
                TextButton({ copy(ctx, code, secret = true) }) { Text("Copy") }
            }
            val hub = Devices.hub
            val peers = remember(change) { hub?.peers().orEmpty() }
            for (p in peers) {
                Line()
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(painterResource(if (p.isPhone) R.drawable.ic_phone else R.drawable.ic_laptop), null, Modifier.padding(end = 14.dp))
                    SettingRow(p.name, if (!p.here) "Not on this Wi-Fi right now" else if (p.speakers.isNotEmpty()) "Here, plays on " + p.speakers.joinToString { it.name } else "Here") {
                        IconButton({ hub?.forget(p.id) }) { Icon(Icons.Default.Delete, "Forget ${p.name}", tint = MaterialTheme.colorScheme.onSurfaceVariant) }
                    }
                }
            }
            hub?.clockOff?.let { Note("One of your devices has the wrong time, by ${abs(it) / 60_000} minutes, so this phone doesn't trust its messages. Set its clock to automatic.", Modifier.padding(top = 12.dp), problem = true) }
                ?: if (peers.isEmpty()) Note("No other devices yet. Type this code in SoundBeam on your PC, under Settings.", Modifier.padding(top = 12.dp)) else Unit
            Line()
        }
        if (code.isEmpty() || typing) {
            Text(if (code.isEmpty()) "Type the code SoundBeam on your PC shows, under Settings" else "Type the code of your other device", style = MaterialTheme.typography.bodyMedium)
            Row(Modifier.padding(top = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(
                    typed, { typed = it.uppercase().take(20) }, Modifier.weight(1f), singleLine = true, label = { Text("Pair code") },
                    keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters, autoCorrectEnabled = false, imeAction = ImeAction.Done), keyboardActions = KeyboardActions { join() },
                )
                Spacer(Modifier.width(12.dp))
                FilledTonalButton(::join) { Text("Join") }
            }
        }
        FlowButtons {
            if (code.isEmpty()) TextButton({ code = Proto.newCode(); Devices.setCode(ctx, code) }) { Text("Make a code here instead") }
            else {
                if (!typing) TextButton({ typing = true }) { Text("Join another device") }
                TextButton({ leaving = true }) { Text("Leave") }
            }
        }
        said?.let { Note(it, Modifier.padding(top = 4.dp)) }
    }
    if (leaving) AlertDialog(
        onDismissRequest = { leaving = false }, title = { Text("Leave your devices?") },
        text = { Text("This phone forgets the pair code. Speakers and headphones don't move between it and your other devices any more, until you type a code again.") },
        confirmButton = { TextButton({ leaving = false; code = ""; said = null; Devices.setCode(ctx, "") }) { Text("Leave") } }, dismissButton = { TextButton({ leaving = false }) { Text("Cancel") } },
    )
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun FlowButtons(content: @Composable () -> Unit) = FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp)) { content() }

// ------------------------------------------------------------------------------ headphones

@Composable
private fun ColumnScope.YourHeadphones(screen: Screen?, allowed: Boolean, change: Int) {
    val ctx = LocalContext.current
    Title("Headphones")
    Section {
        if (!allowed) {
            SettingRow("Show Bluetooth headphones and speakers", "Android calls it \"${if (Build.VERSION.SDK_INT >= 31) "Nearby devices" else "Location"}\". SoundBeam doesn't use it to find out where you are.") {
                FilledTonalButton({ screen?.askForBluetooth() }) { Text("Allow") }
            }
            return@Section
        }
        val prefs = remember { Devices.prefs(ctx) }
        var follow by remember { mutableStateOf(prefs.getBoolean("auto", true)) }
        SettingRow("Follow me", "Play something here and your headphones come to this phone; play on your PC and they go there. Calls come first.") {
            Switch(follow, { follow = it; prefs.edit().putBoolean("auto", it).apply(); Devices.hub?.settingsChanged() })
        }
        val worn = remember(change) { Devices.hub?.headsets.orEmpty().filter { it.worn } }
        if (worn.size > 1) {
            Line()
            Text("Which headphones", style = MaterialTheme.typography.bodyLarge)
            for (h in worn) Row(Modifier.fillMaxWidth().clickable { prefs.edit().putString("headset", h.mac).apply(); Devices.hub?.settingsChanged() }, verticalAlignment = Alignment.CenterVertically) {
                RadioButton(h.mac == Devices.hub?.following?.mac, null, Modifier.padding(vertical = 10.dp).padding(end = 12.dp))
                Text(h.name, style = MaterialTheme.typography.bodyMedium)
            }
        }
        if (Devices.paired(ctx)) {
            if (prefs.getBoolean("hiddenConnectBlocked", false)) {
                Line()
                Note(if (remember { BtControl(ctx).canToggle }) "This phone's Android doesn't let an app move headphones directly, so SoundBeam switches Bluetooth off and on for a moment. Other Bluetooth devices reconnect by themselves."
                    else "This phone's Android doesn't let an app move headphones directly. Headphones that connect to two devices at once (dual connection, multipoint) still follow you; for others, use the version of SoundBeam from GitHub.")
            }
            val free = remember(change) { ctx.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(ctx.packageName) }
            if (!free) {
                Line()
                SettingRow("Keep it going in the background", "Android may stop SoundBeam after a while. Set its battery use to \"Unrestricted\". It only does something when something happens.") {
                    TextButton({ screen?.openAppDetails() }) { Text("Open") }
                }
            }
        }
    }
}

// ------------------------------------------------------------------------------ speakers

@Composable
private fun ColumnScope.YourSpeakers(change: Int, sound: () -> Unit) {
    val ask by Engine.askBeforeMoving.collectAsState()
    val all by produceState(emptyList<SpeakerView>(), change) { value = withContext(Dispatchers.IO) { Engine.speakers.list() } }
    Title("Speakers")
    SyncCard(change)
    Section {
        SettingRow("Equalizer", "For everything SoundBeam plays on speakers", Modifier.clickable(onClick = sound)) { Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, null) }
        Line()
        SettingRow("Ask before moving a speaker", "When your PC plays on it, tap twice to move it to this phone") { Switch(ask, Engine::setAskBeforeMoving) }
        Line()
        val latency by Engine.airplayLatencyMs.collectAsState()
        var ahead by remember(latency) { mutableFloatStateOf(latency.toFloat()) }
        Text("AirPlay buffer", style = MaterialTheme.typography.bodyLarge)
        Note("%.1f s ahead. Shorter reacts faster, longer survives weak Wi-Fi. Counts from the next time it plays.".format(ahead / 1000))
        Slider(ahead, { ahead = (it / 50).toInt() * 50f }, onValueChangeFinished = { Engine.setAirplayLatency(ahead.toInt()) }, valueRange = 250f..4000f)
    }
    if (all.isNotEmpty()) Section { all.forEachIndexed { i, v -> if (i > 0) Line(); OneSpeaker(v) } }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun OneSpeaker(v: SpeakerView) {
    var open by rememberSaveable(v.id) { mutableStateOf(false) }
    Column(Modifier.animateContentSize()) {
        SettingRow(v.name, v.kind + if (v.delayMs > 0) ", ${v.delayMs} ms later" else "", Modifier.clickable { open = !open }) {
            Icon(if (open) Icons.Default.KeyboardArrowUp else Icons.Default.KeyboardArrowDown, if (open) "Close the options" else "Options of ${v.name}")
        }
        if (!open) return@Column
        Note("Connection", Modifier.padding(top = 12.dp))
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            for ((id, title) in v.ways) FilterChip(id == v.viaId, { Engine.later { Engine.speakers.setVia(v.id, id) } }, { Text(title) })
        }
        var delay by remember(v.delayMs) { mutableFloatStateOf(v.delayMs.toFloat()) }
        Note("Delay, to line it up with the others: ${delay.toInt()} ms", Modifier.padding(top = 8.dp))
        Slider(delay, { delay = (it / 10).toInt() * 10f }, onValueChangeFinished = { Engine.later { Engine.speakers.setDelay(v.id, delay.toInt()) } }, valueRange = 0f..3000f)
    }
}

// ------------------------------------------------------------------------------ more

@Composable
private fun ColumnScope.More(screen: Screen?, change: Int) {
    val ctx = LocalContext.current
    val access by Engine.notificationAccess.collectAsState()
    val urls = remember(change) { Engine.extras.urls }
    val recording = remember(change) { Engine.extras.recording }
    Title("More")
    Section {
        SettingRow("Song titles and covers", "Shows what plays, here and on speakers and TVs that can. Android only tells apps with notification access; SoundBeam asks it for no notifications at all.") {
            if (access) Text("On", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary)
            else FilledTonalButton({ screen?.open(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }) { Text("Allow") }
        }
        Line()
        SettingRow("Listen in a browser", "Makes a link for a browser or VLC on your Wi-Fi. Anyone you give it to can listen; it's a new one every time.") {
            Switch(remember(change) { Engine.extras.listening }, Engine.extras::setListen)
        }
        for (u in urls) Row(verticalAlignment = Alignment.CenterVertically) {
            SelectionContainer(Modifier.weight(1f)) { Text(u, style = MaterialTheme.typography.bodySmall) }
            TextButton({ copy(ctx, u) }) { Text("Copy") }
        }
        Line()
        SettingRow("Record", if (recording != null) "Recording what this phone plays…" else "Saves what this phone plays as a WAV file, in Android/data/${ctx.packageName}/files/Music") {
            FilledTonalButton(Engine.extras::toggleRecording) { Text(if (recording != null) "Stop" else "Record") }
        }
    }
}

// ------------------------------------------------------------------------------ this phone

private const val OLD_APP = "dev.bluehop"

@Composable
private fun ColumnScope.ThisPhone(screen: Screen?) {
    val ctx = LocalContext.current
    var name by remember { mutableStateOf(Engine.phoneName) }
    var naming by remember { mutableStateOf(false) }
    val silent by Engine.fullySilent.collectAsState()
    Title("This phone")
    Section {
        SettingRow("Name", "$name: what your other devices and speakers call it") { TextButton({ naming = true }) { Text("Change") } }
        if (Build.VERSION.SDK_INT >= 33) {
            Line()
            SettingRow("Quick Settings tile", "Choose where to play from anywhere, with a swipe from the top") { TextButton({ screen?.let(HopTile::requestAdd) }) { Text("Add") } }
        }
        Line()
        SettingRow("Silent while a speaker plays", "Off: this phone stays at its lowest volume instead. For apps that pause on a silent phone, like Spotify's free version during ads.") {
            Switch(silent, Engine::setFullySilent)
        }
        Line()
        AskOnce()
        if (remember { runCatching { ctx.packageManager.getPackageInfo(OLD_APP, 0); true }.getOrDefault(false) }) {
            Line()
            SettingRow("The old BlueHop app is still here", "SoundBeam does all it did. Both at once get in each other's way.") {
                TextButton({ screen?.open(Intent(Intent.ACTION_DELETE, Uri.fromParts("package", OLD_APP, null))) }) { Text("Remove") }
            }
        }
    }
    if (naming) {
        var v by remember { mutableStateOf(name) }
        AlertDialog(
            onDismissRequest = { naming = false }, title = { Text("This phone's name") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(16.dp)) {
                    Text("Leave it empty to use the name from Android's settings.")
                    OutlinedTextField(v, { v = it.take(40) }, Modifier.fillMaxWidth(), singleLine = true)
                }
            },
            confirmButton = { TextButton({ naming = false; Engine.setPhoneName(v); name = Engine.phoneName }) { Text("Save") } },
            dismissButton = { TextButton({ naming = false }) { Text("Cancel") } },
        )
    }
}

/** Android's question before each session can be answered once and for all, but only from a PC. */
@Composable
private fun AskOnce() {
    val ctx = LocalContext.current
    var open by rememberSaveable { mutableStateOf(false) }
    val command = "adb shell appops set ${ctx.packageName} PROJECT_MEDIA allow"
    Column(Modifier.animateContentSize()) {
        SettingRow("Skip Android's question", "Android asks each time before SoundBeam may hear this phone. It can be answered for good, from a PC.", Modifier.clickable { open = !open }) {
            Icon(if (open) Icons.Default.KeyboardArrowUp else Icons.Default.KeyboardArrowDown, null)
        }
        if (!open) return@Column
        Note("With USB debugging on and the phone connected to a PC that has Android's platform tools, run this once:", Modifier.padding(top = 12.dp))
        Row(verticalAlignment = Alignment.CenterVertically) {
            SelectionContainer(Modifier.weight(1f)) { Text(command, style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace) }
            TextButton({ copy(ctx, command) }) { Text("Copy") }
        }
        Note("To take it back, run it again with \"default\" in place of \"allow\".")
    }
}

// ------------------------------------------------------------------------------ help

@Composable
private fun ColumnScope.Help(screen: Screen?) {
    val ctx = LocalContext.current
    val version = remember { runCatching { ctx.packageManager.getPackageInfo(ctx.packageName, 0).versionName }.getOrNull().orEmpty() }
    Title("Help")
    Section {
        Faq("Which speakers work?", "AirPlay and AirPlay 2 (HomePod, Apple TV, Sonos, many speakers, TVs and receivers), Chromecast and Google Nest, Sonos, Denon and Marantz HEOS, TVs and receivers with DLNA, Music Assistant (AriaCast), and Fire TV or Android TV with the free SoundBeam Receiver app.")
        Faq("The volume keys", "While a speaker plays, this phone's volume keys change the speakers, with the screen off too. Several speakers keep their balance. On another of your devices, use the slider next to the speaker.")
        Faq("Why is there a delay?", "Speakers on Wi-Fi keep a little sound in reserve so the music doesn't stutter. For videos that can be a little late. A shorter AirPlay buffer helps.")
        Faq("Speakers are out of step", "AirPlay speakers stay together by themselves. When you mix kinds, SoundBeam can line them up by ear: start them, then tap \"Sync now\" above.")
        Faq("One app stays silent", "A few apps tell Android not to let others hear them, mostly for films. No app can get around that.")
        Faq("A speaker won't connect", "Open it under Speakers above. If it has more than one kind of connection, try another. Restarting the speaker helps more often than you'd think.")
        Faq("What happens when my Wi-Fi drops?", "The same as with AirPlay on an iPhone: SoundBeam reconnects by itself. If every speaker is gone, your music pauses. Back within half a minute, it carries on; later, you press play. After 5 minutes SoundBeam lets go.")
        Faq("Does it use much battery?", "Nothing runs until something happens: you play on a speaker, or your headphones move. Your devices tell each other about changes with short messages, and there's no server to keep in touch with.")
        Faq("Use a Fire TV or Android TV as a speaker", "Install the free SoundBeam Receiver on it, from the download page (the Downloader app can do that). Open it once; after that it's in your list.", "Open download page" to { screen?.openUrl(RELEASES_URL) })
        Text("SoundBeam $version, free and open source", Modifier.padding(top = 16.dp), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        TextButton({ screen?.openUrl(PROJECT_URL) }) { Text("Updates, source code and feedback") }
    }
}

@Composable
private fun Faq(question: String, answer: String, action: Pair<String, () -> Unit>? = null) {
    var open by rememberSaveable(question) { mutableStateOf(false) }
    Column(Modifier.animateContentSize()) {
        Row(Modifier.fillMaxWidth().clickable { open = !open }.padding(vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(question, Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge)
            Icon(if (open) Icons.Default.KeyboardArrowUp else Icons.Default.KeyboardArrowDown, null, Modifier.size(24.dp))
        }
        if (open) {
            Text(answer, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            action?.let { (label, click) -> TextButton(click) { Text(label) } }
            Spacer(Modifier.height(8.dp))
        }
        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f))
    }
}
