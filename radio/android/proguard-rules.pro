# Keep Android framework / Media3 / widget / receiver entry points
-keep public class * extends android.app.Activity
-keep public class * extends android.app.Service
-keep public class * extends android.content.BroadcastReceiver
-keep public class * extends android.appwidget.AppWidgetProvider
-keep public class * extends android.app.Application
-dontwarn org.jspecify.annotations.**
