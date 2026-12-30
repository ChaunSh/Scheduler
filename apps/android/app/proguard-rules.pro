# Preserve JNA and UniFFI generated bindings for Android native calls
-keep class com.sun.jna.** { *; }
-keep interface com.sun.jna.** { *; }
-keep class * implements com.sun.jna.Structure { *; }
-keep class com.scheduler.app.ffi.** { *; }
