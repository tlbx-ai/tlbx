plugins {
    id("com.android.application")
}

android {
    namespace = "ai.tlbx.app.watchface"
    compileSdk = 37
    buildToolsVersion = "37.0.0"

    defaultConfig {
        applicationId = "ai.tlbx.app.watchface"
        minSdk = 34
        targetSdk = 37
        val baseBuild = providers.gradleProperty("tlbxStoreBuild").orNull?.toInt() ?: 13
        versionCode = baseBuild * 10 + 2
        versionName = providers.gradleProperty("tlbxStoreVersion").orNull ?: "3.1.0"

        androidResources.localeFilters += listOf("en", "de")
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
            // R8 strips unused generated R.class so the WFF bundle contains zero DEX files.
            isMinifyEnabled = true
            isShrinkResources = false
            isDebuggable = false
            vcsInfo.include = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
            signingConfig = if (System.getenv("KEYSTORE_PATH") != null) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
            }
        }
    }

    packaging {
        resources {
            excludes += setOf(
                "/META-INF/{AL2.0,LGPL2.1}",
                "/META-INF/*.version",
                "/META-INF/*.kotlin_module",
                "/META-INF/com/android/build/gradle/**",
                "kotlin/**"
            )
        }
    }
}

// Watch Face Format (minSdk >= 33) must be resource-only with zero DEX files.
configurations.configureEach {
    if (name.endsWith("Classpath", ignoreCase = true) || name.endsWith("Implementation", ignoreCase = true)) {
        exclude(group = "org.jetbrains.kotlin")
    }
}
