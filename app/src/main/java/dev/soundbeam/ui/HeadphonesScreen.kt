package dev.soundbeam.ui

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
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
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Close
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.LifecycleResumeEffect
import dev.soundbeam.Engine
import dev.soundbeam.R
import dev.soundbeam.handoff.HandoffState
import dev.soundbeam.handoff.HopService
import dev.soundbeam.handoff.HopTile
import dev.soundbeam.handoff.Proto
import dev.soundbeam.handoff.SystemChecks
import dev.soundbeam.live.DualAudio

private val Green = Color(0xFF2E9E4F)

/**
 * Headphone switching: your Bluetooth headphones follow you between this phone and your other devices. The work is done
 * by [HopService], which only runs once a pair code is set; this tab only reads it while it's on screen.
 */
@Composable
fun HeadphonesScreen(actions: AppActions) {
    val ctx = LocalContext.current
    // Equal states redraw nothing (mutableStateOf compares them), so frequent updates cost next to nothing.
    var s by remember { mutableStateOf(HandoffState.read(ctx, SystemChecks.read(ctx))) }
    val update = remember { { s = HandoffState.read(ctx, s.system) } }
    // Only while this tab is on screen with the app in front: the service says when something changed (about once a
    // second while the screen is on), and what Android's settings decide is checked again on coming back from them.
    LifecycleResumeEffect(Unit) {
        s = HandoffState.read(ctx, SystemChecks.read(ctx))
        HopService.listener = update
        onPauseOrDispose { if (HopService.listener === update) HopService.listener = null }
    }
    var editCode by remember { mutableStateOf(false) }
    var confirmOff by remember { mutableStateOf(false) }
    val connect = { code: String ->
        HopService.setCode(ctx, code)
        update()
        actions.startHandoff(HopService.ACTION_CODE)
    }
    val getWindows = { actions.openUrl(RELEASES_URL) }

    Column(
        Modifier.verticalScroll(rememberScrollState()).padding(start = 16.dp, end = 16.dp, top = 20.dp, bottom = 24.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text("Headphones", style = MaterialTheme.typography.headlineMedium)
        if (s.system.oldAppInstalled) Notice(
            R.drawable.ic_hop, "Uninstall the old BlueHop app",
            "SoundBeam moves your headphones itself now. Remove BlueHop so the two don't both answer for this phone.",
            "Uninstall",
        ) { openAppDetails(ctx, HandoffState.OLD_APP) }
        if (!s.setUp) {
            Text(
                "Your Bluetooth headphones follow you between this phone and your PC: whichever starts playing gets " +
                    "them, and a call brings them to the phone. Like AirPods on an iPhone and a Mac. A Bluetooth speaker works too.",
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            SetupCard(connect, getWindows)
            return@Column
        }
        if (!s.system.permissionsOk) Notice(
            R.drawable.ic_bluetooth, "Allow ${HandoffState.permissionName}",
            if (Build.VERSION.SDK_INT >= 31) "Needed to see and move your Bluetooth headphones."
            else "Android 10 and 11 only find Bluetooth devices with it. SoundBeam doesn't use your location.",
            "Allow",
        ) { actions.startHandoff(null) }
        HeadphonesCard(
            s,
            onSelect = { HopService.selectHeadset(ctx, it); update() },
            onMove = { actions.startHandoff(HopService.ACTION_REQUEST) },
            onDisconnect = { HopService.start(ctx, HopService.ACTION_RELEASE) },
            onPair = { DualAudio.openBluetoothSettings(ctx) },
        )
        if (!s.system.backgroundAllowed) Notice(
            R.drawable.ic_battery, "Keep switching running",
            "Otherwise Android may stop SoundBeam in the background, and your headphones stop following you.",
            "Allow",
        ) { allowBackground(ctx) }
        DevicesCard(s, getWindows)
        SwitchingCard(
            s,
            onAuto = { HopService.setAuto(ctx, it); update() },
            onAddTile = if (Build.VERSION.SDK_INT >= 33) { { HopTile.requestAdd(ctx) } } else null,
        )
        PathsCard(s) { key, on -> HopService.setPath(ctx, key, on); update() }
        Section {
            SettingRow("Pair code", s.code) { TextButton(onClick = { editCode = true }) { Text("Change") } }
            HorizontalDivider(Modifier.padding(vertical = 12.dp))
            SettingRow("Bluetooth settings", "Pair new headphones or a speaker with this phone.") {
                TextButton(onClick = { DualAudio.openBluetoothSettings(ctx) }) { Text("Open") }
            }
            HorizontalDivider(Modifier.padding(vertical = 12.dp))
            SettingRow("Turn off switching", "SoundBeam forgets the pair code and stops running in the background for it.") {
                TextButton(onClick = { confirmOff = true }) { Text("Turn off") }
            }
        }
    }

    if (editCode) CodeDialog(s.code, onDismiss = { editCode = false }) { code ->
        editCode = false
        if (Proto.normalize(code) != Proto.normalize(s.code)) connect(code)
    }
    if (confirmOff) AlertDialog(
        onDismissRequest = { confirmOff = false },
        title = { Text("Turn off headphone switching?") },
        text = { Text("Your headphones stop following you to this phone. To turn it back on, enter the pair code again.") },
        confirmButton = {
            TextButton(onClick = { confirmOff = false; HopService.setCode(ctx, ""); update() }) { Text("Turn off") }
        },
        dismissButton = { TextButton(onClick = { confirmOff = false }) { Text("Cancel") } },
    )
}

@Composable
private fun SetupCard(onConnect: (String) -> Unit, onGetWindows: () -> Unit) {
    var code by rememberSaveable { mutableStateOf("") }
    Card(
        shape = RoundedCornerShape(24.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer),
    ) {
        Column(Modifier.padding(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            IconCircle(R.drawable.ic_laptop, MaterialTheme.colorScheme.primary, MaterialTheme.colorScheme.onPrimary, 56.dp)
            Text("Connect to your PC", style = MaterialTheme.typography.titleLarge)
            Text(
                "Open SoundBeam on your PC (the headphones icon in the taskbar corner, then the gear) and type the pair code from its Headphones page here.",
                style = MaterialTheme.typography.bodyMedium,
            )
            CodeField(code) { code = it }
            Button(
                onClick = { onConnect(code.trim()) },
                enabled = Proto.normalize(code).length >= 6,
                modifier = Modifier.fillMaxWidth().height(52.dp),
            ) { Text("Connect", style = MaterialTheme.typography.titleMedium) }
            TextButton(onClick = onGetWindows) { Text("Get SoundBeam for Windows") }
        }
    }
}

@Composable
private fun HeadphonesCard(
    s: HandoffState, onSelect: (String) -> Unit, onMove: () -> Unit, onDisconnect: () -> Unit, onPair: () -> Unit,
) {
    val here = s.connectedHere
    val scheme = MaterialTheme.colorScheme
    val container by animateColorAsState(if (here) scheme.primaryContainer else scheme.surfaceContainerLowest, label = "card")
    Card(shape = RoundedCornerShape(24.dp), colors = CardDefaults.cardColors(containerColor = container)) {
        Column(Modifier.padding(20.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                IconCircle(
                    R.drawable.ic_headphones,
                    if (here) scheme.primary else scheme.secondaryContainer,
                    if (here) scheme.onPrimary else scheme.onSecondaryContainer,
                    64.dp,
                )
                Spacer(Modifier.width(16.dp))
                Column(Modifier.weight(1f)) {
                    Text(
                        s.selected?.name ?: if (s.running) "No headphones or speaker" else "Headphones",
                        style = MaterialTheme.typography.titleLarge, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    )
                    Spacer(Modifier.height(4.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(Modifier.size(8.dp).clip(CircleShape).background(if (here) Green else scheme.outline))
                        Spacer(Modifier.width(6.dp))
                        Text(statusLine(s), style = MaterialTheme.typography.bodyMedium, color = scheme.onSurfaceVariant)
                    }
                }
            }
            if (s.headsets.size > 1) {
                Spacer(Modifier.height(16.dp))
                Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    s.headsets.forEach { h ->
                        val chosen = h.mac == s.selected?.mac
                        FilterChip(
                            selected = chosen, onClick = { onSelect(h.mac) }, label = { Text(h.name, maxLines = 1) },
                            leadingIcon = if (chosen) { { Icon(Icons.Default.Check, null, Modifier.size(18.dp)) } } else null,
                        )
                    }
                }
            }
            Spacer(Modifier.height(20.dp))
            AnimatedVisibility(s.busy) { LinearProgressIndicator(Modifier.fillMaxWidth().padding(bottom = 16.dp)) }
            val wide = Modifier.fillMaxWidth().height(52.dp)
            when {
                s.running && s.selected == null -> FilledTonalButton(onClick = onPair, modifier = wide) {
                    Icon(painterResource(R.drawable.ic_bluetooth), null)
                    Spacer(Modifier.width(8.dp))
                    Text("Pair headphones or a speaker")
                }
                here -> OutlinedButton(onClick = onDisconnect, modifier = wide) { Text("Disconnect from this phone") }
                else -> Button(onClick = onMove, enabled = !s.busy && s.system.permissionsOk, modifier = wide) {
                    Icon(painterResource(R.drawable.ic_headphones), null)
                    Spacer(Modifier.width(8.dp))
                    Text(if (s.busy) "Switching…" else "Use on this phone", style = MaterialTheme.typography.titleSmall)
                }
            }
        }
    }
}

private fun statusLine(s: HandoffState) = when {
    !s.running -> if (s.system.permissionsOk) "Starting…" else "Waiting for permission"
    s.selected == null -> "Pair headphones or a speaker with this phone first"
    s.busy -> s.status.substringAfter(": ")
    s.connectedHere -> if (s.playingHere) "Playing on this phone" else "Connected to this phone"
    s.ownerName != null -> "Connected to ${s.ownerName}"
    else -> "Not connected"
}

@Composable
private fun DevicesCard(s: HandoffState, onGetWindows: () -> Unit) {
    Section {
        Text("Your devices", style = MaterialTheme.typography.titleMedium)
        Spacer(Modifier.height(4.dp))
        DeviceRow(R.drawable.ic_phone, "${Engine.phoneName} (this phone)", if (s.playingHere) "Playing" else "Ready", s.connectedHere, what = s.selected?.name)
        s.peers.forEach { p ->
            RowDivider()
            val detail = when {
                !p.online -> "Can't reach it right now"
                !p.knowsHeadphones -> "${s.selected?.name ?: "Headphones"} not paired with it"
                p.call -> "On a call"
                p.playing -> "Playing"
                else -> "Ready"
            }
            DeviceRow(if (p.android) R.drawable.ic_phone else R.drawable.ic_laptop, p.name, detail, p.hasHeadphones, p.paths, s.selected?.name)
        }
        if (s.peers.isEmpty()) {
            RowDivider()
            DeviceRow(R.drawable.ic_laptop, "Looking for your devices…", "Open SoundBeam on your PC with the same pair code, ${s.code}.", false)
            TextButton(onClick = onGetWindows) { Text("Get SoundBeam for Windows") }
        }
    }
}

@Composable
private fun RowDivider() =
    HorizontalDivider(Modifier.padding(start = 54.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))

@OptIn(ExperimentalLayoutApi::class)
/** [what]: the headphones or speaker the device has, for its badge ("Has OnePlus Buds Pro 3"). */
@Composable
private fun DeviceRow(icon: Int, name: String, detail: String, has: Boolean, paths: List<Pair<String, Boolean?>> = emptyList(), what: String? = null) {
    val scheme = MaterialTheme.colorScheme
    Row(Modifier.padding(vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
        IconCircle(icon, if (has) scheme.primary else scheme.secondaryContainer, if (has) scheme.onPrimary else scheme.onSecondaryContainer, 40.dp)
        Spacer(Modifier.width(14.dp))
        Column(Modifier.weight(1f)) {
            Text(name, style = MaterialTheme.typography.bodyLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
            // Under the name, not beside it, so long names and large text still fit.
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(detail, Modifier.align(Alignment.CenterVertically), style = MaterialTheme.typography.bodyMedium, color = scheme.onSurfaceVariant)
                if (has) Surface(shape = CircleShape, color = scheme.primaryContainer) {
                    Row(Modifier.padding(horizontal = 10.dp, vertical = 3.dp), verticalAlignment = Alignment.CenterVertically) {
                        Icon(painterResource(R.drawable.ic_headphones), null, Modifier.size(14.dp), tint = scheme.onPrimaryContainer)
                        Spacer(Modifier.width(4.dp))
                        Text(
                            "Has ${what ?: "headphones"}", style = MaterialTheme.typography.labelMedium, color = scheme.onPrimaryContainer,
                            maxLines = 1, overflow = TextOverflow.Ellipsis,
                        )
                    }
                }
            }
            // How this phone reaches the device right now: a check or a cross for each way, a dash for one turned off.
            if (paths.isNotEmpty()) FlowRow(
                Modifier.padding(top = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                paths.forEach { (way, ok) ->
                    val c = if (ok == true) Green else scheme.outline
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        if (ok == null) Icon(painterResource(R.drawable.ic_remove), null, Modifier.size(14.dp), tint = c)
                        else Icon(if (ok) Icons.Default.Check else Icons.Default.Close, null, Modifier.size(14.dp), tint = c)
                        Spacer(Modifier.width(3.dp))
                        Text(
                            if (ok == null) "$way off" else way, style = MaterialTheme.typography.labelSmall, color = c,
                            maxLines = 1, softWrap = false,
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun SwitchingCard(s: HandoffState, onAuto: (Boolean) -> Unit, onAddTile: (() -> Unit)?) {
    Section {
        SettingRow("Switch automatically", "When this phone starts playing or a call comes in.") {
            Switch(checked = s.auto, onCheckedChange = onAuto)
        }
        if (onAddTile != null) {
            HorizontalDivider(Modifier.padding(vertical = 12.dp))
            SettingRow("Quick Settings tile", "Bring your headphones here with one tap, from anywhere.") {
                FilledTonalButton(onClick = onAddTile) { Text("Add") }
            }
        }
        if (!s.canToggle) {
            HorizontalDivider(Modifier.padding(vertical = 12.dp))
            Text(
                "Apps from Google Play may not restart Bluetooth, which is how a phone lets go of headphones that " +
                    "connect to one device at a time. For those, SoundBeam asks you to disconnect them in Bluetooth " +
                    "settings. Headphones with dual connection (multipoint) switch on their own.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun PathsCard(s: HandoffState, onSet: (key: String, on: Boolean) -> Unit) {
    // At least one way has to stay on, or the devices can't reach each other at all: the last one can't be turned off.
    val last = listOf(s.useBluetooth, s.useWifi, s.useInternet).count { it } == 1
    val bluetooth = when (s.bluetoothState) {
        "On" -> " Working."
        "Off" -> ""
        "Send only" -> " This phone can send but not receive this way."
        else -> " ${s.bluetoothState}."
    } + if (s.headsetAnnounces) " Your headphones announce themselves when they leave the case, so SoundBeam just listens for them." else ""
    val internet = when (s.internetState) {
        "Online" -> " Connected."
        "Off" -> ""
        "Connecting" -> " Connecting…"
        "Asleep" -> " Resting while the phone is idle on mobile data; Bluetooth carries the messages meanwhile."
        "Limit" -> " The free relay's daily limit is used up for now; Bluetooth and Wi-Fi keep working."
        else -> " No internet right now."
    }
    Section {
        Text("How your devices reach each other", style = MaterialTheme.typography.titleMedium)
        Spacer(Modifier.height(12.dp))
        SettingRow("Bluetooth", "Nearby devices talk directly, no network needed.$bluetooth") {
            Switch(checked = s.useBluetooth, onCheckedChange = { onSet("useBluetooth", it) }, enabled = !(last && s.useBluetooth))
        }
        HorizontalDivider(Modifier.padding(vertical = 12.dp))
        SettingRow("Same Wi-Fi", "The fastest way when your devices share a network.") {
            Switch(checked = s.useWifi, onCheckedChange = { onSet("useWifi", it) }, enabled = !(last && s.useWifi))
        }
        HorizontalDivider(Modifier.padding(vertical = 12.dp))
        SettingRow("Internet relay", "Any network or mobile data, end-to-end encrypted.$internet") {
            Switch(checked = s.useInternet, onCheckedChange = { onSet("useInternet", it) }, enabled = !(last && s.useInternet))
        }
    }
}

@Composable
private fun Notice(icon: Int, title: String, body: String, button: String, onClick: () -> Unit) {
    Card(
        shape = RoundedCornerShape(24.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.tertiaryContainer),
    ) {
        Row(Modifier.padding(20.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(painterResource(icon), null)
            Spacer(Modifier.width(16.dp))
            Column(Modifier.weight(1f)) {
                Text(title, style = MaterialTheme.typography.titleSmall)
                Text(body, style = MaterialTheme.typography.bodySmall)
            }
            Spacer(Modifier.width(8.dp))
            FilledTonalButton(onClick = onClick) { Text(button) }
        }
    }
}

@Composable
private fun IconCircle(icon: Int, bg: Color, fg: Color, size: Dp) {
    Box(Modifier.size(size).clip(CircleShape).background(bg), contentAlignment = Alignment.Center) {
        Icon(painterResource(icon), null, Modifier.size(size * 0.5f), tint = fg)
    }
}

@Composable
private fun CodeField(value: String, onChange: (String) -> Unit) {
    OutlinedTextField(
        value = value, onValueChange = { onChange(it.uppercase().take(12)) },
        label = { Text("Pair code") }, placeholder = { Text("XXXX-XXXX") }, singleLine = true,
        textStyle = MaterialTheme.typography.titleLarge.copy(fontFamily = FontFamily.Monospace, letterSpacing = 2.sp),
        keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters, autoCorrectEnabled = false),
        modifier = Modifier.fillMaxWidth(),
    )
}

@Composable
private fun CodeDialog(initial: String, onDismiss: () -> Unit, onSave: (String) -> Unit) {
    var v by remember { mutableStateOf(initial) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Pair code") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(16.dp)) {
                Text("Use the code shown in SoundBeam's settings on your PC.")
                CodeField(v) { v = it }
            }
        },
        confirmButton = { TextButton(onClick = { onSave(v.trim()) }, enabled = Proto.normalize(v).length >= 6) { Text("Save") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
    )
}

/** Android's page for an app, where it can be uninstalled or given a permission it was refused before. */
internal fun openAppDetails(c: Context, pkg: String = c.packageName) {
    runCatching { c.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", pkg, null))) }
}

/** Asks Android to let switching run in the background; the Google Play build may only open the list of apps (its
 *  manifest leaves out the permission for the direct question, which is checked here). */
@android.annotation.SuppressLint("BatteryLife")
private fun allowBackground(c: Context) {
    val direct = c.checkSelfPermission(Manifest.permission.REQUEST_IGNORE_BATTERY_OPTIMIZATIONS) == PackageManager.PERMISSION_GRANTED
    runCatching {
        c.startActivity(
            if (direct) Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:${c.packageName}"))
            else Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS),
        )
    }
}
