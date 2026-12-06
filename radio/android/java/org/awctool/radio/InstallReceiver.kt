package org.awctool.radio

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Receives PackageInstaller status callbacks for in-app updates. */
class InstallReceiver : BroadcastReceiver() {
    companion object {
        const val EXTRA_PAGE = "page"
    }

    override fun onReceive(c: Context, answer: Intent) {
        AppLog.init(c)
        Installer.answered(c, answer, answer.getStringExtra(EXTRA_PAGE))
    }
}
