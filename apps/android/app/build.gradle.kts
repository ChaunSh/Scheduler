import java.io.File

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

val releaseKeystoreFile = System.getenv("SCHEDULER_KEYSTORE_PATH")
    ?.takeIf { it.isNotBlank() }
    ?.let { File(it) }
    ?: rootProject.file("keystore/release.p12")
val releaseStorePassword = System.getenv("SCHEDULER_KEYSTORE_PASSWORD")
    ?.takeIf { it.isNotBlank() }
    ?: rootProject.file("keystore/release.password")
        .takeIf { it.isFile && releaseKeystoreFile == rootProject.file("keystore/release.p12") }
        ?.readText()
        ?.trimEnd('\r', '\n')
        ?.takeIf { it.isNotBlank() }
val releaseKeyAlias = System.getenv("SCHEDULER_KEY_ALIAS")
    ?.takeIf { it.isNotBlank() }
    ?: "scheduler-release"
val releaseKeyPassword = System.getenv("SCHEDULER_KEY_PASSWORD")
    ?.takeIf { it.isNotBlank() }
    ?: releaseStorePassword

// Native Compose rendering is opt-in so ordinary unit/FFI tests can run entirely offline.
val runUiTests = providers.gradleProperty("schedulerUiTests").orNull == "true"

android {
    namespace = "com.scheduler.app"
    compileSdk = 37
    bundle { language { enableSplit = false } }

    defaultConfig {
        applicationId = "com.scheduler.app"
        minSdk = 26
        targetSdk = 36
        versionCode = 9
        versionName = "0.4.3"
        ndk { abiFilters += listOf("arm64-v8a", "x86_64") }
    }

    signingConfigs {
        if (releaseKeystoreFile.isFile && releaseStorePassword != null) {
            create("release") {
                storeFile = releaseKeystoreFile
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
                storeType = "PKCS12"
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            isShrinkResources = false
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro",
            )
            signingConfigs.findByName("release")?.let {
                signingConfig = it
            }
        }
    }

    buildFeatures {
        compose = true
    }

    if (runUiTests) {
        sourceSets["test"].kotlin.directories.add("src/uiTest/java")
        testOptions.unitTests.isIncludeAndroidResources = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("com.google.zxing:core:3.4.1")
    testImplementation("junit:junit:4.13.2")
    if (runUiTests) {
        testImplementation("org.robolectric:robolectric:4.16.1")
        testImplementation("androidx.compose.ui:ui-test-junit4:1.12.0")
        debugImplementation("androidx.compose.ui:ui-test-manifest:1.12.0")
    }
    if (providers.environmentVariable("SCHEDULER_TEST_FFI").isPresent) {
        testRuntimeOnly("net.java.dev.jna:jna:5.18.1@jar")
    }
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.compose.ui:ui:1.12.0")
    implementation("androidx.compose.ui:ui-tooling-preview:1.12.0")
    // Material 3 Expressive stable (1.5.0+)
    implementation("androidx.compose.material3:material3:1.5.0")
    // WorkManager (already in local cache as transitive of Glance 1.2.0)
    implementation("androidx.work:work-runtime-ktx:2.7.1")
    // Jetpack Glance AppWidget (completed in M7)
    implementation("androidx.glance:glance-appwidget:1.2.0")
    implementation("androidx.glance:glance-material3:1.2.0")
    // UniFFI Kotlin runtime dependency
    implementation("net.java.dev.jna:jna:5.18.1@aar")
}

if (runUiTests) {
    val screenshots = providers.gradleProperty("schedulerShots").orNull?.takeIf { it.isNotBlank() }
        ?.let { rootProject.file(it).absolutePath }
    tasks.withType<Test>().configureEach {
        systemProperty("robolectric.dependency.repo.url", "https://repo.maven.apache.org/maven2")
        screenshots?.let { systemProperty("scheduler.shots", it) }
    }
}
