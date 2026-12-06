// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
    }
}

rootProject.name = "mkits-android"

// core: protocol, end-to-end crypto and the agent session – plain Kotlin/JVM, tested without a device.
// app: the Android app (UI, foreground service, later screen capture and input).
include(":core", ":app")
