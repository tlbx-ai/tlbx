-allowaccessmodification
-repackageclasses
-overloadaggressively
-mergeinterfacesaggressively

# Keep entry points and WebView JS bridge
-keep class ai.tlbx.app.MainActivity { *; }
-keep class ai.tlbx.app.WorkspaceActivity { *; }
-keepclassmembers class ai.tlbx.app.WorkspaceActivity$KeyProvisionBridge {
    @android.webkit.JavascriptInterface <methods>;
}

# Strip Kotlin metadata
-dontwarn kotlin.**
-assumenosideeffects class kotlin.jvm.internal.Intrinsics {
    static void checkNotNullParameter(...);
    static void checkNotNullExpressionValue(...);
    static void checkParameterIsNotNull(...);
    static void checkExpressionValueIsNotNull(...);
}
