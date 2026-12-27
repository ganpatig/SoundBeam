package dev.soundbeam

import android.os.Bundle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import dev.soundbeam.ui.CaptureQuestion
import dev.soundbeam.ui.PinDialog
import dev.soundbeam.ui.SoundBeamApp
import dev.soundbeam.ui.SoundBeamTheme

class MainActivity : Screen() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            SoundBeamTheme {
                SoundBeamApp(this, bluetoothAllowed)
                if (explaining) CaptureQuestion(::explained)
                PinDialog()
            }
        }
    }
}
