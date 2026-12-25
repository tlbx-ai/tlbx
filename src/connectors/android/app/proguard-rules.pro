-optimizationpasses 5
-allowaccessmodification
-repackageclasses ''
-overloadaggressively
-mergeinterfacesaggressively

# Android instantiates the application, launcher activity, and Wear OS listener service.
-keep class ai.tlbx.app.TlbxApp { <init>(); }
-keep class ai.tlbx.app.MainActivity { <init>(); }
-keep class ai.tlbx.app.PhoneWearListenerService { <init>(); }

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
