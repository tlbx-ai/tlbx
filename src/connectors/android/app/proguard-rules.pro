-optimizationpasses 5
-allowaccessmodification
-repackageclasses ''
-overloadaggressively
-mergeinterfacesaggressively

# Keep only Activity constructors and the JS provisioning bridge method
-keep class ai.tlbx.app.MainActivity { <init>(); }
-keep class ai.tlbx.app.SetupActivity { <init>(); }
-keepclassmembers class ai.tlbx.app.MainActivity$KeyProvisionBridge {
    @android.webkit.JavascriptInterface <methods>;
}

# Strip debug logging and Kotlin runtime assertions
-dontwarn kotlin.**
-assumenosideeffects class android.util.Log {
    public static int v(...);
    public static int d(...);
    public static int i(...);
    public static int w(...);
}
-assumenosideeffects class kotlin.jvm.internal.Intrinsics {
    static void checkNotNullParameter(...);
    static void checkNotNullExpressionValue(...);
    static void checkParameterIsNotNull(...);
    static void checkExpressionValueIsNotNull(...);
}
