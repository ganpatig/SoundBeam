package dev.soundbeam

import android.Manifest
import android.app.AppOpsManager
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Process
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import dev.soundbeam.handoff.Devices
import dev.soundbeam.handoff.HopService

/**
 * A window with the list in it: the app itself ([MainActivity]), or the list over whatever is on screen ([PickerActivity]).
 * It asks Android's questions when they're needed, and while it's in front its volume keys go straight to the speakers.
 */
abstract class Screen : ComponentActivity() {
    /** Android is about to ask whether SoundBeam may record the screen: explain that the first time. */
    protected var explaining by mutableStateOf(false)
    /** What Android allows now: read when the window comes to the front. */
    protected var bluetoothAllowed by mutableStateOf(true)
        private set

    private val asker: () -> Unit = { if (Engine.captureExplained.value || allowedForGood) askForSound() else explaining = true }

    /** Allowed with the command in the settings: Android has nothing left to ask, so there's nothing to explain. */
    @Suppress("DEPRECATION") // what replaces it isn't on older Androids
    private val allowedForGood: Boolean
        get() = has(Manifest.permission.RECORD_AUDIO) && runCatching {
            getSystemService(AppOpsManager::class.java).unsafeCheckOpNoThrow("android:project_media", Process.myUid(), packageName) == AppOpsManager.MODE_ALLOWED
        }.getOrDefault(false)

    private val sound = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { r ->
        val data = r.data
        if (r.resultCode == RESULT_OK && data != null) CaptureService.begin(this, r.resultCode, data)
        else Engine.speakers.soundRefused("Android has to allow SoundBeam to hear this phone's sound. Choose the speaker again to be asked again.")
    }

    private val microphone = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        when {
            has(Manifest.permission.RECORD_AUDIO) -> askForSound()
            shouldShowRequestPermissionRationale(Manifest.permission.RECORD_AUDIO) -> Engine.speakers.soundRefused("SoundBeam needs the microphone permission: Android counts hearing other apps as recording.")
            else -> { // refused for good: Android won't ask again
                Engine.speakers.soundRefused("Allow \"Microphone\" under Permissions, then choose the speaker again.")
                openAppDetails()
            }
        }
    }

    private val bluetooth = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        bluetoothAllowed = Devices.allowed(this)
        if (bluetoothAllowed) { Devices.restart(this); HopService.start(this) }
        else if (Devices.permissions.none { shouldShowRequestPermissionRationale(it) } && askedBefore) openAppDetails()
        askedBefore = true
    }
    private var askedBefore: Boolean
        get() = Devices.prefs(this).getBoolean("askedPermission", false)
        set(v) = Devices.prefs(this).edit().putBoolean("askedPermission", v).apply()

    private fun has(p: String) = checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED

    private fun askForSound() {
        if (!has(Manifest.permission.RECORD_AUDIO)) {
            // The notification that tells what's playing needs an OK too, on Android 13 and later
            microphone.launch(if (Build.VERSION.SDK_INT >= 33) arrayOf(Manifest.permission.RECORD_AUDIO, Manifest.permission.POST_NOTIFICATIONS) else arrayOf(Manifest.permission.RECORD_AUDIO))
            return
        }
        val m = getSystemService(MediaProjectionManager::class.java)
        // Everything the phone plays, not one app: sharing a single app leaves out the sound of the others
        sound.launch(if (Build.VERSION.SDK_INT >= 34) m.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay()) else m.createScreenCaptureIntent())
    }

    protected fun explained(goOn: Boolean) {
        explaining = false
        if (!goOn) return Engine.speakers.soundRefused(null)
        Engine.markCaptureExplained()
        askForSound()
    }

    fun askForBluetooth() = bluetooth.launch(if (Build.VERSION.SDK_INT >= 33) Devices.permissions + Manifest.permission.POST_NOTIFICATIONS else Devices.permissions)

    fun openAppDetails() { open(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", packageName, null))) }
    fun open(i: Intent) { runCatching { startActivity(i) } }
    fun openUrl(url: String) = open(Intent(Intent.ACTION_VIEW, Uri.parse(url)))

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        Engine.init(applicationContext)
        HopService.start(this) // Android may have ended it
    }

    override fun onStart() {
        super.onStart()
        Engine.asker = asker
        Engine.keys.screen(this)
        bluetoothAllowed = Devices.allowed(this)
        Engine.notificationAccess.value = NowPlayingListener.hasAccess(this)
        Devices.use(this, this)
        Engine.home.open(this, true)
    }

    override fun onStop() {
        super.onStop()
        if (Engine.asker === asker) { Engine.asker = null; Engine.keys.screen(null) }
        Engine.home.open(this, false)
        Devices.release(this)
    }

    override fun onDestroy() {
        // Closed in the middle of a question
        if (isFinishing && Engine.asker == null && Engine.speakers.asking) Engine.speakers.soundRefused(null)
        super.onDestroy()
    }
}
