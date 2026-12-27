plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

// -PplayAppId=... builds for Google Play, under the ID its listing was created with
val playAppId = project.findProperty("playAppId") as String?

android {
    namespace = "dev.soundbeam"
    compileSdk = 36

    defaultConfig {
        applicationId = playAppId ?: "dev.soundbeam"
        minSdk = 29 // AudioPlaybackCapture requires Android 10
        // GitHub build: 32, the last target allowed to turn Bluetooth off and on, which is how a phone makes headphones
        // that connect to one device at a time let go (handoff/BtControl). Google Play requires a current target, so its
        // build leaves those headphones to the user and only moves multipoint ones by itself.
        targetSdk = if (playAppId != null) 36 else 32
        versionCode = 16
        versionName = "1.0.1"
        testInstrumentationRunner = "dev.soundbeam.OnAPhone"
    }
    lint {
        // The GitHub build targets 32 on purpose (see targetSdk); the Play build targets 36.
        disable += "ExpiredTargetSdkVersion"
    }

    // Release signing: set SOUNDBEAM_KEYSTORE (path) and SOUNDBEAM_KEYSTORE_PASSWORD.
    val keystore = System.getenv("SOUNDBEAM_KEYSTORE")
    signingConfigs {
        create("release") {
            if (keystore != null) {
                storeFile = file(keystore)
                storePassword = System.getenv("SOUNDBEAM_KEYSTORE_PASSWORD")
                keyAlias = "soundbeam"
                keyPassword = System.getenv("SOUNDBEAM_KEYSTORE_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            if (keystore != null) signingConfig = signingConfigs.getByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions {
        jvmTarget = "17"
    }
    buildFeatures {
        compose = true
    }
    // The pretend speaker is used by the tests on a computer and by those on a phone
    sourceSets {
        getByName("test").java.srcDir("src/sharedTest/java")
        getByName("androidTest").java.srcDir("src/sharedTest/java")
    }
    testOptions {
        unitTests {
            isIncludeAndroidResources = true
            all {
                // Render real screenshots (docs/screenshots) when run with -Pscreenshots
                it.systemProperty("roborazzi.test.record", "true")
                it.systemProperty("robolectric.graphicsMode", "NATIVE")
                // -Pplay renders Google Play-sized (9:16, 1215x2160) screenshots into docs/play/screenshots
                val play = project.findProperty("play") != null
                it.systemProperty(
                    "screenshots.dir",
                    rootProject.file(if (play) "docs/play/screenshots" else "docs/screenshots").absolutePath,
                )
                if (play) it.systemProperty("screenshots.qualifiers", "w405dp-h720dp-xxhdpi")
                it.maxHeapSize = "1g"
                it.maxParallelForks = 3 // the test classes don't share ports or files
                it.jvmArgs("-XX:+UseSerialGC", "-XX:TieredStopAtLevel=1") // starts faster, and needs half the memory
            }
        }
    }
    packaging {
        resources.excludes += setOf("META-INF/versions/9/OSGI-INF/MANIFEST.MF", "META-INF/DEPENDENCIES")
    }
}

dependencies {
    implementation(platform("androidx.compose:compose-bom:2024.10.01"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.activity:activity-compose:1.9.3")
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")
    // Ed25519 / X25519 / ChaCha20-Poly1305 / HKDF for AirPlay 2 pairing
    implementation("org.bouncycastle:bcprov-jdk18on:1.78.1")
    // WebSocket client for AriaCast
    implementation("org.java-websocket:Java-WebSocket:1.5.7")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.robolectric:robolectric:4.14.1")
    testImplementation("io.github.takahirom.roborazzi:roborazzi:1.36.0")
    testImplementation("io.github.takahirom.roborazzi:roborazzi-compose:1.36.0")
    testImplementation("androidx.test.ext:junit:1.2.1")
    testImplementation("androidx.compose.ui:ui-test-junit4")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
    // On a phone (src/androidTest): nothing of its own, only the same versions the app uses
    androidTestImplementation(platform("androidx.compose:compose-bom:2024.10.01"))
    androidTestImplementation("androidx.compose.ui:ui")
}
