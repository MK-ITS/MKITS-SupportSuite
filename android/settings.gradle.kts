// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

pluginManagement {
    repositories {
        // Only what is published there: otherwise every library is asked for here first, and one error fails the build.
        google {
            content {
                includeGroupAndSubgroups("androidx")
                includeGroupAndSubgroups("com.android")
                includeGroupAndSubgroups("com.google.android")
                includeGroupAndSubgroups("com.google.testing.platform")
            }
        }
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        // Only what is published there: otherwise every library is asked for here first, and one error fails the build.
        google {
            content {
                includeGroupAndSubgroups("androidx")
                includeGroupAndSubgroups("com.android")
                includeGroupAndSubgroups("com.google.android")
                includeGroupAndSubgroups("com.google.testing.platform")
            }
        }
        mavenCentral()
    }
}

rootProject.name = "mkits-android"

// core: protocol, end-to-end crypto and the agent session – plain Kotlin/JVM, tested without a device.
// app: the Android app (UI, foreground service, later screen capture and input).
include(":core", ":app")
