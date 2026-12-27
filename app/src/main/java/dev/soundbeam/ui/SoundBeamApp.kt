package dev.soundbeam.ui

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBars
import androidx.compose.foundation.layout.union
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import dev.soundbeam.Screen

enum class Page { HOME, SETTINGS, SOUND, TOGETHER }

const val PROJECT_URL = "https://github.com/ganpatig/SoundBeam"
const val RELEASES_URL = "https://github.com/ganpatig/SoundBeam/releases/latest"

/** @param screen null in the made-up pictures */
@Composable
fun SoundBeamApp(screen: Screen?, bluetoothAllowed: Boolean = true, first: Page = Page.HOME) {
    var page by rememberSaveable { mutableStateOf(first) }
    fun back() { page = if (page == Page.SOUND) Page.SETTINGS else Page.HOME }
    BackHandler(page != Page.HOME) { back() }
    Surface(Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
        AnimatedContent(page, label = "page", transitionSpec = {
            val way = if (targetState.ordinal > initialState.ordinal) 1 else -1
            (fadeIn() + slideInHorizontally { it / 8 * way }) togetherWith (fadeOut() + slideOutHorizontally { -it / 8 * way })
        }) { p ->
            when (p) {
                Page.HOME -> HomeScreen(screen, bluetoothAllowed, settings = { page = Page.SETTINGS }, together = { page = Page.TOGETHER }, devices = { page = Page.SETTINGS })
                Page.SETTINGS -> SettingsScreen(screen, bluetoothAllowed, ::back, sound = { page = Page.SOUND })
                Page.SOUND -> SoundScreen(::back)
                Page.TOGETHER -> TogetherScreen(screen, ::back)
            }
        }
    }
}

/** A page with a title and a way back. */
@Composable
fun SubPage(title: String, back: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    Column(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.systemBars.union(WindowInsets.ime)), horizontalAlignment = Alignment.CenterHorizontally) {
        Row(Modifier.widthIn(max = 640.dp).fillMaxWidth().padding(start = 8.dp, end = 24.dp, top = 12.dp, bottom = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(back) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back") }
            Text(title, Modifier.padding(start = 4.dp), style = MaterialTheme.typography.headlineSmall)
        }
        Column(
            Modifier.widthIn(max = 640.dp).verticalScroll(rememberScrollState()).padding(start = 16.dp, end = 16.dp, top = 8.dp, bottom = 28.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp), content = content,
        )
    }
}
