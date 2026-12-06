package org.awctool.radio

import android.app.Dialog
import android.appwidget.AppWidgetManager
import android.content.Intent
import android.os.Bundle
import android.widget.Toast
import androidx.activity.ComponentActivity

/** Picker dialog for choosing which station a home-screen tile plays. */
class StationWidgetActivity : ComponentActivity() {
    private var sheet: Dialog? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AppLog.init(this)
        val id = intent.getIntExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, AppWidgetManager.INVALID_APPWIDGET_ID)
        val result = Intent().putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, id)
        setResult(RESULT_CANCELED, result)
        if (id == AppWidgetManager.INVALID_APPWIDGET_ID) {
            finish()
            return
        }
        PackStore.whenLoaded(this) {
            if (isFinishing || isDestroyed) return@whenLoaded
            val stations = PackStore.get(this).stations
            if (stations.isEmpty()) {
                Toast.makeText(this, R.string.widget_no_stations, Toast.LENGTH_LONG).show()
                finish()
                return@whenLoaded
            }
            sheet = Ui.stationSheet(this, getString(R.string.widget_choose), stations, Widgets.stationOf(this, id), null) { name ->
                val at = Catalog.indexOf(stations, name)
                if (at >= 0) {
                    Widgets.choose(this, id, stations[at])
                    setResult(RESULT_OK, result)
                }
            }.apply {
                setOnDismissListener { finish() }
            }
        }
    }

    override fun onDestroy() {
        sheet?.let { d ->
            if (d.isShowing) {
                d.setOnDismissListener(null)
                d.dismiss()
            }
        }
        super.onDestroy()
    }
}
