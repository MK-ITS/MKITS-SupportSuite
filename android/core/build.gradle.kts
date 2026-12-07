// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import com.google.protobuf.gradle.proto
import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    alias(libs.plugins.kotlin.jvm)
    alias(libs.plugins.protobuf)
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
        allWarningsAsErrors.set(true) // zero warnings, as in the .NET build
    }
}

// The wire protocol is generated from the shared schema in /proto (Java lite runtime, also used on Android).
sourceSets {
    main {
        proto {
            srcDir("../../proto")
        }
    }
}

protobuf {
    protoc {
        artifact = libs.protobuf.protoc.get().toString()
    }
    generateProtoTasks {
        all().configureEach {
            builtins {
                named("java") {
                    option("lite")
                }
            }
        }
    }
}

dependencies {
    api(libs.protobuf.javalite)
    api(libs.coroutines.core)
    implementation(libs.okhttp)

    // kotlin.test on TestNG (Apache-2.0): every dependency stays AGPL-compatible, tests included.
    testImplementation(kotlin("test"))
    testImplementation(libs.testng)
}

tasks.test {
    useTestNG()
    // The shared end-to-end test vector (also checked by C# and TypeScript).
    systemProperty("mkits.testVectors", rootProject.file("../proto/testvectors").absolutePath)
    testLogging {
        events("failed")
        exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL
    }

    // Print the totals and fail if no test ran at all (a misconfigured test framework would otherwise pass silently).
    addTestListener(
        object : TestListener {
            override fun beforeSuite(suite: TestDescriptor) {}

            override fun afterSuite(suite: TestDescriptor, result: TestResult) {
                if (suite.parent == null) {
                    println("Tests: ${result.testCount} run, ${result.failedTestCount} failed, ${result.skippedTestCount} skipped")
                    if (result.testCount == 0L) {
                        throw GradleException("No tests ran.")
                    }
                }
            }

            override fun beforeTest(testDescriptor: TestDescriptor) {}

            override fun afterTest(testDescriptor: TestDescriptor, result: TestResult) {}
        },
    )
}
