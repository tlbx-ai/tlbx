plugins {
    id("com.android.application")
}

android {
    namespace = "ai.tlbx.app"
    compileSdk = 37
    buildToolsVersion = "37.0.0"

    defaultConfig {
        applicationId = "ai.tlbx.app"
        minSdk = 26
        targetSdk = 37
        versionCode = providers.gradleProperty("tlbxStoreBuild").orNull?.toInt() ?: 13
        versionName = providers.gradleProperty("tlbxStoreVersion").orNull ?: "3.1.0"

        androidResources.localeFilters += listOf("en", "de", "es", "fr", "pt", "ru", "ja", "zh", "hi", "bn")
    }

    buildFeatures {
        buildConfig = false
        resValues = false
        aidl = false
        shaders = false
    }

    dependenciesInfo {
        includeInApk = false
        includeInBundle = false
    }

    signingConfigs {
        create("release") {
            val ksPath = System.getenv("KEYSTORE_PATH")
            if (ksPath != null) {
                storeFile = file(ksPath)
                storePassword = System.getenv("KEYSTORE_PASSWORD")
                keyAlias = System.getenv("KEY_ALIAS")
                keyPassword = System.getenv("KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            isDebuggable = false
            vcsInfo.include = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = if (System.getenv("KEYSTORE_PATH") != null) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
            }
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    packaging {
        dex {
            // Uncompressed, page-aligned DEX lets ART mmap classes.dex directly at cold start.
            useLegacyPackaging = false
        }
        resources {
            excludes += setOf(
                "/META-INF/{AL2.0,LGPL2.1}",
                "/META-INF/*.version",
                "/META-INF/*.kotlin_module",
                "/META-INF/com/android/build/gradle/**",
                "DebugProbesKt.bin",
                "kotlin-tooling-metadata.json",
                "kotlin/**"
            )
        }
    }
}

dependencies {
    implementation("androidx.window:window:1.5.1")
    implementation("androidx.webkit:webkit:1.18.0")
    implementation("com.google.zxing:core:3.6.0")
    implementation("com.google.android.gms:play-services-wearable:20.0.1")
}

kotlin {
    compilerOptions {
        freeCompilerArgs.addAll(
            "-Xno-param-assertions",
            "-Xno-call-assertions",
            "-Xno-receiver-assertions",
            "-Xstring-concat=indy-with-constants"
        )
    }
}
