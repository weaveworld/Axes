import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
    id("com.google.devtools.ksp")
}

val signing = Properties().apply {
    rootProject.file("signing.properties").takeIf { it.exists() }?.inputStream()?.use { load(it) }
}
val keystorePath = System.getenv("AXES_ANDROID_KEYSTORE") ?: signing.getProperty("storeFile")

android {
    namespace = "org.weaveworld.axes"
    compileSdk = 36
    defaultConfig {
        applicationId = "org.weaveworld.axes"
        minSdk = 26
        targetSdk = 36
        versionCode = 11
        versionName = "1.5.20270101"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }
    if (keystorePath != null) {
        signingConfigs.create("release") {
            storeFile = rootProject.file(keystorePath)
            storePassword = System.getenv("AXES_ANDROID_STORE_PASSWORD") ?: signing.getProperty("storePassword")
            keyAlias = System.getenv("AXES_ANDROID_KEY_ALIAS") ?: signing.getProperty("keyAlias")
            keyPassword = System.getenv("AXES_ANDROID_KEY_PASSWORD") ?: signing.getProperty("keyPassword")
        }
        buildTypes.getByName("release").signingConfig = signingConfigs.getByName("release")
    }
    buildFeatures { compose = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    testOptions { unitTests.isReturnDefaultValues = true }
}
tasks.matching { it.name == "validateSigningRelease" || it.name == "packageRelease" }.configureEach {
    doFirst { check(keystorePath != null) { "Configure release signing using signing.properties or AXES_ANDROID_* variables" } }
}
kotlin { compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) } }
ksp { arg("room.schemaLocation", "$projectDir/schemas") }

dependencies {
    implementation(platform("androidx.compose:compose-bom:2025.10.01"))
    implementation("androidx.activity:activity-compose:1.11.0")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.9.4")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.4")
    implementation("androidx.room:room-runtime:2.8.4")
    implementation("androidx.room:room-ktx:2.8.4")
    ksp("androidx.room:room-compiler:2.8.4")
    implementation("androidx.work:work-runtime-ktx:2.10.5")
    implementation("androidx.core:core-ktx:1.17.0")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    testImplementation("net.sf.kxml:kxml2:2.3.0")
    androidTestImplementation("androidx.test.ext:junit:1.3.0")
    androidTestImplementation("androidx.test:runner:1.7.0")
    androidTestImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
}
