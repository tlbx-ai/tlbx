-optimizationpasses 5
-allowaccessmodification
-repackageclasses ''
-overloadaggressively
-mergeinterfacesaggressively

-keep class ai.tlbx.app.wear.WearMainActivity { <init>(); }
-keep class ai.tlbx.app.wear.WearApprovalsActivity { <init>(); }
-keep class ai.tlbx.app.wear.WearDataListenerService { <init>(); }
-keep class ai.tlbx.app.wear.TlbxTileService { <init>(); }
-keep class ai.tlbx.app.wear.TlbxSessionsComplicationService { <init>(); }
-keep class ai.tlbx.app.wear.TlbxLastInactiveComplicationService { <init>(); }
-keep class ai.tlbx.app.wear.TlbxOutputTickerComplicationService { <init>(); }
-keep class ai.tlbx.app.wear.TlbxActionPillComplicationService { <init>(); }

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
