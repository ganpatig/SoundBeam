package dev.soundbeam

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import dev.soundbeam.handoff.HandoffState
import dev.soundbeam.handoff.HopService
import dev.soundbeam.live.LiveReceiverService
import dev.soundbeam.ui.AppActions
import dev.soundbeam.ui.SoundBeamApp
import dev.soundbeam.ui.SoundBeamTheme
import dev.soundbeam.ui.openAppDetails

class MainActivity : ComponentActivity() {
    /** Counts the requests for the Headphones tab (from the switching notification or the Quick Settings tile). */
    private var showHeadphones by mutableIntStateOf(0)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        Engine.init(applicationContext)
        if (savedInstanceState == null && intent?.action == SHOW_HEADPHONES) showHeadphones++
        // Headphone switching runs once it's set up: start it again if Android stopped it.
        if (HopService.instance == null && HopService.isSetUp(this) && HandoffState.hasPermissions(this)) HopService.start(this)
        setContent {
            SoundBeamTheme {
                val ctx = LocalContext.current
                val projectionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { r ->
                    val data = r.data
                    if (r.resultCode == Activity.RESULT_OK && data != null) {
                        ctx.startForegroundService(
                            Intent(ctx, CaptureService::class.java)
                                .setAction(CaptureService.ACTION_START)
                                .putExtra(CaptureService.EXTRA_CODE, r.resultCode)
                                .putExtra(CaptureService.EXTRA_DATA, data),
                        )
                    } else {
                        Engine.status.value = "Audio capture was not allowed"
                    }
                }
                val permissionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { grants ->
                    if (grants[Manifest.permission.RECORD_AUDIO] == true) {
                        val mpm = ctx.getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                        // Android 14+: offer only "entire screen" (single-app sharing can't capture other apps' audio well)
                        val intent = if (android.os.Build.VERSION.SDK_INT >= 34) {
                            mpm.createScreenCaptureIntent(android.media.projection.MediaProjectionConfig.createConfigForDefaultDisplay())
                        } else {
                            mpm.createScreenCaptureIntent()
                        }
                        projectionLauncher.launch(intent)
                    } else {
                        Engine.status.value = "SoundBeam needs the audio permission to pick up sound from other apps"
                    }
                }
                // Headphone switching: the action to run once Bluetooth access is allowed (kept across rotation).
                var afterGrant by rememberSaveable { mutableStateOf<String?>(null) }
                val bluetoothLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
                    if (HandoffState.hasPermissions(ctx)) {
                        // Already running without Bluetooth: start using it now.
                        if (HopService.instance != null) HopService.start(ctx, HopService.ACTION_PATHS)
                        HopService.start(ctx, afterGrant)
                    } else {
                        Engine.status.value = "Switching headphones needs the ${HandoffState.permissionName} permission"
                    }
                    afterGrant = null
                }
                val actions = remember {
                    AppActions(
                        startStreaming = {
                            // The streaming notification needs the notification permission on Android 13+.
                            permissionLauncher.launch(if (Build.VERSION.SDK_INT >= 33) arrayOf(Manifest.permission.RECORD_AUDIO, Manifest.permission.POST_NOTIFICATIONS)
                                else arrayOf(Manifest.permission.RECORD_AUDIO))
                        },
                        stopStreaming = {
                            ctx.startService(Intent(ctx, CaptureService::class.java).setAction(CaptureService.ACTION_STOP))
                        },
                        openNotificationAccess = {
                            ctx.startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS))
                        },
                        openUrl = { url ->
                            runCatching { ctx.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url))) }
                        },
                        startListening = {
                            ctx.startForegroundService(Intent(ctx, LiveReceiverService::class.java))
                        },
                        stopListening = {
                            ctx.startService(Intent(ctx, LiveReceiverService::class.java).setAction(LiveReceiverService.ACTION_STOP))
                        },
                        startHandoff = { action ->
                            val perms = HandoffState.permissions()
                            val prefs = HopService.prefs(ctx)
                            when {
                                HandoffState.hasPermissions(ctx) -> HopService.start(ctx, action)
                                // Refused for good earlier: Android won't ask again, so open SoundBeam's page in Settings.
                                prefs.getBoolean("askedPermission", false) && perms.none { shouldShowRequestPermissionRationale(it) } -> {
                                    Engine.status.value = "Allow ${HandoffState.permissionName} under Permissions"
                                    openAppDetails(ctx)
                                }
                                else -> {
                                    prefs.edit().putBoolean("askedPermission", true).apply()
                                    afterGrant = action
                                    // The switch results are notifications too (Android 13+ asks for those).
                                    bluetoothLauncher.launch(if (Build.VERSION.SDK_INT >= 33) perms + Manifest.permission.POST_NOTIFICATIONS else perms)
                                }
                            }
                        },
                    )
                }
                SoundBeamApp(actions, showHeadphones = showHeadphones)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (intent.action == SHOW_HEADPHONES) showHeadphones++
    }

    override fun onResume() {
        super.onResume()
        Engine.notificationAccess.value = NowPlayingListener.hasAccess(this)
    }

    companion object {
        /** Opens the app on the Headphones tab. */
        const val SHOW_HEADPHONES = "dev.soundbeam.SHOW_HEADPHONES"
    }
}
