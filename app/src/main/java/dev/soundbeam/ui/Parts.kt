package dev.soundbeam.ui

import android.graphics.BitmapFactory
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.spring
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.Check
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.ProgressBarRangeInfo
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.progressBarRangeInfo
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.setProgress
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import dev.soundbeam.Engine
import dev.soundbeam.Place
import dev.soundbeam.PlaceKind
import dev.soundbeam.R
import dev.soundbeam.VolumeKeys
import dev.soundbeam.core.NowPlaying
import kotlin.math.roundToInt

/**
 * A thick bar that fills up, like the ones in a phone's own panels. Dragging moves it by as much as the finger moves, and a
 * tap by one step towards the finger: a touch, wanted or not, never makes it jump to loud.
 * @param dim it belongs to another of your devices: quieter colours
 */
@Composable
fun VolumeBar(value: Int, name: String, dim: Boolean = false, onChange: (Int) -> Unit) {
    var width by remember { mutableIntStateOf(1) }
    /** Under the finger: what others say about the volume waits. */
    var held by remember { mutableStateOf(false) }
    var mine by remember { mutableFloatStateOf(0f) }
    val now by rememberUpdatedState(value)
    val tell by rememberUpdatedState(onChange)
    val target = if (held) mine else value.toFloat()
    // A change from elsewhere (keys, the speaker's own buttons) slides there; the finger's own is there at once
    val shown by animateFloatAsState(target, if (held) snap() else spring(stiffness = Spring.StiffnessMediumLow), label = "volume")
    fun move(to: Float) {
        val before = mine.roundToInt()
        mine = to.coerceIn(0f, 100f)
        if (mine.roundToInt() != before) tell(mine.roundToInt())
    }
    val back = MaterialTheme.colorScheme.surfaceContainerHighest
    val fill = if (dim) MaterialTheme.colorScheme.outline else MaterialTheme.colorScheme.primary
    Box(
        Modifier.fillMaxWidth().height(36.dp).clip(CircleShape)
            .semantics {
                contentDescription = "Volume of $name"
                progressBarRangeInfo = ProgressBarRangeInfo(value.toFloat(), 0f..100f, 19)
                setProgress { tell(it.roundToInt().coerceIn(0, 100)); true }
            }
            .onSizeChanged { width = it.width.coerceAtLeast(1) }
            .pointerInput(Unit) {
                detectHorizontalDragGestures(
                    onDragStart = { mine = now.toFloat(); held = true },
                    onDragEnd = { held = false }, onDragCancel = { held = false },
                ) { c, by -> c.consume(); move(mine + by * 100f / width) }
            }
            .pointerInput(Unit) { detectTapGestures { mine = now.toFloat(); move(mine + if (it.x * 100f / width > mine) VolumeKeys.STEP else -VolumeKeys.STEP) } }
            .drawBehind {
                drawRect(back)
                drawRect(fill, size = Size(size.width * shown / 100f, size.height))
            },
        contentAlignment = Alignment.CenterStart,
    ) {
        Icon(
            painterResource(if (target < 0.5f) R.drawable.ic_volume_off else if (target < 34) R.drawable.ic_volume_low else R.drawable.ic_volume), null,
            Modifier.padding(start = 12.dp).size(18.dp),
            tint = if (target > 12) (if (dim) MaterialTheme.colorScheme.surface else MaterialTheme.colorScheme.onPrimary) else MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

fun iconOf(k: PlaceKind) = when (k) {
    PlaceKind.PHONE, PlaceKind.FRIEND -> R.drawable.ic_phone
    PlaceKind.HEADPHONES -> R.drawable.ic_headphones
    PlaceKind.TV -> R.drawable.ic_tv
    PlaceKind.SPEAKER -> R.drawable.ic_speaker
}

/** One place in the list: tap it to play there. Its volume shows while something plays there. */
@Composable
fun PlaceRow(p: Place, /** Other speakers play: this one can join them. */ others: Boolean, askFirst: Boolean, modifier: Modifier = Modifier, play: () -> Unit, toggle: () -> Unit, setVolume: (Int) -> Unit) {
    var asking by remember(p.on, p.from) { mutableStateOf(false) }
    val colors = MaterialTheme.colorScheme
    val note = if (asking) "Tap again to move it here" else p.note
    Column(
        modifier.fillMaxWidth().clip(RoundedCornerShape(20.dp))
            .clickable(role = Role.Button, onClickLabel = if (p.from != null) "Move it here" else "Play here") {
                when {
                    p.on && !p.problem -> {}
                    p.from != null && askFirst && !asking -> asking = true
                    else -> { asking = false; play() }
                }
            }
            .semantics { selected = p.on }
            .padding(horizontal = 14.dp, vertical = 10.dp).animateContentSize(),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.heightIn(min = 48.dp)) { // taller with a long message, or large text
            val circle by animateColorAsState(if (p.on) colors.primary else colors.surfaceContainerHigh, label = "circle")
            Box(Modifier.size(44.dp).background(circle, CircleShape), contentAlignment = Alignment.Center) {
                Icon(painterResource(iconOf(p.kind)), null, Modifier.size(22.dp), tint = if (p.on) colors.onPrimary else colors.onSurface)
            }
            Column(Modifier.weight(1f).padding(horizontal = 14.dp)) {
                Text(p.name, style = MaterialTheme.typography.bodyLarge, fontWeight = if (p.on) FontWeight.SemiBold else FontWeight.Normal, maxLines = 1, overflow = TextOverflow.Ellipsis)
                if (note != null) Text(
                    note, style = MaterialTheme.typography.bodySmall, maxLines = if (p.problem) 3 else 1, overflow = TextOverflow.Ellipsis,
                    color = if (p.problem) colors.error else if (p.on || asking) colors.primary else colors.onSurfaceVariant,
                )
            }
            when {
                p.busy -> CircularProgressIndicator(Modifier.padding(6.dp).size(22.dp), strokeWidth = 2.5.dp)
                p.on -> Mark(Icons.Default.Check, if (p.canJoin) "Stop playing on ${p.name}" else null, colors.primary, colors.onPrimary, if (p.canJoin) toggle else null)
                p.canJoin && others && p.from == null -> Mark(Icons.Default.Add, "Play on ${p.name} too", colors.surfaceContainerHighest, colors.onSurface, toggle)
            }
        }
        AnimatedVisibility(p.volume != null) {
            // Keeps its last value while it folds away
            var last by remember { mutableIntStateOf(0) }
            p.volume?.let { last = it }
            Column { Spacer(Modifier.height(8.dp)); VolumeBar(last, p.name, dim = !p.on, onChange = setVolume); Spacer(Modifier.height(2.dp)) }
        }
    }
}

@Composable
private fun Mark(icon: androidx.compose.ui.graphics.vector.ImageVector, does: String?, back: androidx.compose.ui.graphics.Color, front: androidx.compose.ui.graphics.Color, click: (() -> Unit)?) {
    Box(
        Modifier.size(40.dp).clip(CircleShape).then(if (click != null) Modifier.clickable(role = Role.Button, onClick = click) else Modifier).then(if (does != null) Modifier.semantics { contentDescription = does } else Modifier),
        contentAlignment = Alignment.Center,
    ) { Box(Modifier.size(28.dp).background(back, CircleShape), contentAlignment = Alignment.Center) { Icon(icon, null, Modifier.size(18.dp), tint = front) } }
}

/** What plays, with its cover, and the two buttons that matter. */
@Composable
fun SongCard(n: NowPlaying, modifier: Modifier = Modifier) {
    Row(modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        val art = remember(n.artworkJpeg) { n.artworkJpeg?.let { runCatching { BitmapFactory.decodeByteArray(it, 0, it.size)?.asImageBitmap() }.getOrNull() } }
        if (art != null) {
            Image(art, null, Modifier.size(56.dp).clip(RoundedCornerShape(12.dp)), contentScale = ContentScale.Crop)
            Spacer(Modifier.width(14.dp))
        }
        Column(Modifier.weight(1f)) {
            Text(n.title.orEmpty(), style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
            if (!n.artist.isNullOrBlank()) Text(n.artist, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
        IconButton(onClick = { Engine.mediaCommand("toggle") }) { Icon(painterResource(if (n.playing) R.drawable.ic_pause else R.drawable.ic_play), if (n.playing) "Pause" else "Play", Modifier.size(30.dp)) }
        IconButton(onClick = { Engine.mediaCommand("next") }) { Icon(painterResource(R.drawable.ic_next), "Next", Modifier.size(28.dp)) }
    }
}

@Composable
internal fun Section(content: @Composable () -> Unit) {
    Card(
        shape = RoundedCornerShape(24.dp), modifier = Modifier.fillMaxWidth(),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLowest),
    ) { Column(Modifier.padding(20.dp)) { content() } }
}

@Composable
internal fun SettingRow(title: String, body: String?, modifier: Modifier = Modifier, trailing: @Composable () -> Unit = {}) {
    Row(modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge)
            if (body != null) Text(body, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 2.dp))
        }
        Spacer(Modifier.width(12.dp))
        trailing()
    }
}
