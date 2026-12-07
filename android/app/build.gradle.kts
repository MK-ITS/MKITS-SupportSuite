// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    // Kotlin is built into AGP 9 (no separate Kotlin Android plugin).
    alias(libs.plugins.android.application)
}

android {
    namespace = "tech.mkitsolutions.supportsuite.agent"
    compileSdk = 37 // OkHttp 5 requires it; targetSdk (runtime behaviour) stays 36

    defaultConfig {
        applicationId = "tech.mkitsolutions.supportsuite.agent"
        minSdk = 29 // Android 10 (ADR-0012)
        targetSdk = 36
        versionCode = 1
        versionName = "0.1.0"
    }

    buildFeatures {
        buildConfig = true
    }

    buildTypes {
        release {
            isMinifyEnabled = false
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    lint {
        abortOnError = true
        checkReleaseBuilds = false
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
        allWarningsAsErrors.set(true)
    }
}

dependencies {
    implementation(project(":core"))
    implementation(libs.okhttp)
    implementation(libs.coroutines.android)
}
