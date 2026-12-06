package org.awctool.radio

import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.Context
import android.os.Bundle

/** Home-screen one-tap station tile widget provider. */
class StationWidget : AppWidgetProvider() {
    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) {
        AppLog.init(context)
        Widgets.update(context)
    }

    override fun onAppWidgetOptionsChanged(context: Context, manager: AppWidgetManager, id: Int, options: Bundle) {
        Widgets.update(context)
    }

    override fun onDeleted(context: Context, ids: IntArray) {
        Widgets.forget(context, ids)
    }
}
