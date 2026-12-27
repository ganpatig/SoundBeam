package dev.soundbeam

import android.content.Intent
import android.os.Bundle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import dev.soundbeam.ui.CaptureQuestion
import dev.soundbeam.ui.PickerSheet
import dev.soundbeam.ui.PinDialog
import dev.soundbeam.ui.SoundBeamTheme

/** Just the list, over whatever is on screen: from the Quick Settings tile, the notification, or Android's volume panel. */
class PickerActivity : Screen() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            SoundBeamTheme {
                PickerSheet(this, close = { finish(); @Suppress("DEPRECATION") overridePendingTransition(0, 0) },
                    settings = { startActivity(Intent(this, MainActivity::class.java)); finish() })
                if (explaining) CaptureQuestion(::explained)
                PinDialog()
            }
        }
    }
}
