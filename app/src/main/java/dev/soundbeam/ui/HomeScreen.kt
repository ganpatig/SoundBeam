package dev.soundbeam.ui

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBars
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListScope
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import dev.soundbeam.Board
import dev.soundbeam.Engine
import dev.soundbeam.R
import dev.soundbeam.Screen
import dev.soundbeam.handoff.Devices
import dev.soundbeam.live.DualAudio

/** The app's main page: what plays, and where. Nothing else is needed most of the time. */
@Composable
fun HomeScreen(screen: Screen?, bluetoothAllowed: Boolean, settings: () -> Unit, together: () -> Unit, devices: () -> Unit) {
    val board by Engine.home.board.collectAsState()
    val song by Engine.nowPlaying.collectAsState()
    LazyColumn(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.systemBars), horizontalAlignment = Alignment.CenterHorizontally) {
        item("top") {
            Row(Modifier.widthIn(max = 640.dp).fillMaxWidth().padding(start = 24.dp, end = 12.dp, top = 16.dp, bottom = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                Text("SoundBeam", Modifier.weight(1f), style = MaterialTheme.typography.headlineMedium)
                IconButton(together) { Icon(painterResource(R.drawable.ic_group), "Watch together") }
                IconButton(settings) { Icon(Icons.Default.Settings, "Settings") }
            }
        }
        song?.takeIf { !it.title.isNullOrBlank() }?.let { item("song") { SongCard(it, Modifier.widthIn(max = 640.dp).padding(start = 24.dp, end = 12.dp, top = 8.dp, bottom = 8.dp)) } }
        playOn(board, screen)
        item("hint") { Hint(screen, bluetoothAllowed, devices) }
        item("end") { Spacer(Modifier.height(24.dp)) }
    }
}

/** The list itself: the same in the app and in the sheet. */
private fun LazyListScope.playOn(board: Board, screen: Screen?) {
    item("title") {
        Row(Modifier.widthIn(max = 640.dp).fillMaxWidth().padding(start = 24.dp, end = 12.dp, top = 8.dp), verticalAlignment = Alignment.CenterVertically) {
            Text("Play on", Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
            if (board.searching) CircularProgressIndicator(Modifier.padding(14.dp).size(20.dp), strokeWidth = 2.dp)
            else IconButton({ Engine.home.search() }) { Icon(Icons.Default.Refresh, "Look for speakers again", tint = MaterialTheme.colorScheme.onSurfaceVariant) }
        }
    }
    items(board.places, key = { it.id }) { p ->
        val ask by Engine.askBeforeMoving.collectAsState()
        val ctx = LocalContext.current
        PlaceRow(
            p, others = board.places.any { it.on && it.canJoin }, askFirst = ask, Modifier.widthIn(max = 640.dp).padding(horizontal = 10.dp).animateItem(),
            play = { Engine.home.play(p.id) { (screen ?: ctx as? Screen)?.runOnUiThread { DualAudio.openOutputPicker(ctx) } } },
            toggle = { Engine.home.toggle(p.id) }, setVolume = { Engine.home.setVolume(p.id, it) },
        )
    }
    val say = board.notice ?: if (board.places.none { it.canJoin }) (if (board.searching) "Looking for speakers…" else "No speakers found. They have to be on, and on the same Wi-Fi as this phone.") else null
    if (say != null) item("notice") {
        Text(say, Modifier.widthIn(max = 640.dp).fillMaxWidth().padding(horizontal = 24.dp, vertical = 12.dp).animateItem(), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

/** One thing that's worth setting up, if there is one. It can be put away for good. */
@Composable
private fun Hint(screen: Screen?, bluetoothAllowed: Boolean, devices: () -> Unit) {
    val ctx = LocalContext.current
    val prefs = remember { Devices.prefs(ctx) }
    var hidden by remember { mutableStateOf(prefs.getStringSet("hintsHidden", emptySet())!!) }
    val (id, title, text) = when {
        !bluetoothAllowed && "bluetooth" !in hidden -> Triple("bluetooth", "Headphones here too", "Allow \"Nearby devices\", and your Bluetooth headphones and speakers show up in this list.")
        !Devices.paired(ctx) && "pair" !in hidden -> Triple("pair", "Together with your PC", "With SoundBeam on both, speakers and headphones move between them, and each changes the other's volume.")
        else -> return
    }
    Surface(Modifier.widthIn(max = 640.dp).padding(horizontal = 16.dp, vertical = 12.dp), shape = RoundedCornerShape(24.dp), color = MaterialTheme.colorScheme.surfaceContainer) {
        Column(Modifier.padding(start = 20.dp, end = 8.dp, top = 8.dp, bottom = 16.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(title, Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
                IconButton({ hidden = hidden + id; prefs.edit().putStringSet("hintsHidden", hidden).apply() }) { Icon(Icons.Default.Close, "Don't show this again", Modifier.size(20.dp)) }
            }
            Text(text, Modifier.padding(end = 12.dp), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Spacer(Modifier.height(12.dp))
            FilledTonalButton({ if (id == "bluetooth") screen?.askForBluetooth() else devices() }) { Text(if (id == "bluetooth") "Allow" else "Add your PC") }
        }
    }
}

/** The list from below, over whatever is on screen. */
@Composable
fun PickerSheet(screen: Screen?, close: () -> Unit, settings: () -> Unit) {
    val board by Engine.home.board.collectAsState()
    val song by Engine.nowPlaying.collectAsState()
    val up = remember { Animatable(0f) }
    LaunchedEffect(Unit) { up.animateTo(1f, tween(220)) }
    Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = 0.45f * up.value)).clickable(remember { MutableInteractionSource() }, null, onClickLabel = "Close", onClick = close), contentAlignment = Alignment.BottomCenter) {
        Surface(
            Modifier.widthIn(max = 640.dp).fillMaxWidth().offset(y = 120.dp * (1f - up.value)).clickable(remember { MutableInteractionSource() }, null) {},
            shape = RoundedCornerShape(topStart = 28.dp, topEnd = 28.dp), color = MaterialTheme.colorScheme.surface,
        ) {
            Column(Modifier.windowInsetsPadding(WindowInsets.navigationBars)) {
                Box(Modifier.align(Alignment.CenterHorizontally).padding(top = 12.dp).size(36.dp, 4.dp).background(MaterialTheme.colorScheme.outlineVariant, RoundedCornerShape(2.dp)))
                LazyColumn(Modifier.heightIn(max = 560.dp).weight(1f, fill = false)) {
                    song?.takeIf { !it.title.isNullOrBlank() }?.let { item("song") { SongCard(it, Modifier.padding(start = 24.dp, end = 12.dp, top = 12.dp)) } }
                    playOn(board, screen)
                }
                TextButton(settings, Modifier.padding(start = 12.dp, bottom = 8.dp)) { Text("Open SoundBeam") }
            }
        }
    }
}

/** Shown once, before Android's own question, which sounds worse than it is. */
@Composable
fun CaptureQuestion(done: (Boolean) -> Unit) = AlertDialog(
    onDismissRequest = { done(false) },
    title = { Text("Android will ask about recording") },
    text = {
        Text(
            "To play this phone's sound on a speaker, SoundBeam has to hear it, and Android has only one question for that: whether an app may record or cast the screen.\n\n" +
                "SoundBeam takes the sound, never the picture. It goes straight to your speaker, and nothing is saved.",
        )
    },
    confirmButton = { TextButton({ done(true) }) { Text("Continue") } },
    dismissButton = { TextButton({ done(false) }) { Text("Not now") } },
)

@Composable
fun PinDialog() {
    val device by Engine.pinRequest.collectAsState()
    val d = device ?: return
    var pin by remember(d.id) { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = { Engine.submitPin(null) },
        title = { Text("Pair with ${d.name}") },
        text = {
            Column {
                Text("Type the code it shows. You only need to do this once.")
                Spacer(Modifier.height(12.dp))
                OutlinedTextField(pin, { pin = it.filter(Char::isDigit).take(8) }, singleLine = true, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword), label = { Text("Code") })
            }
        },
        confirmButton = { TextButton({ Engine.submitPin(pin) }, enabled = pin.length >= 4) { Text("Pair") } },
        dismissButton = { TextButton({ Engine.submitPin(null) }) { Text("Cancel") } },
    )
}
