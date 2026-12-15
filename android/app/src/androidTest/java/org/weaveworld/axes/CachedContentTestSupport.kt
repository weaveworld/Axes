package org.weaveworld.axes

fun CachedContent.readText(): String = inputStream().bufferedReader().use { it.readText() }
