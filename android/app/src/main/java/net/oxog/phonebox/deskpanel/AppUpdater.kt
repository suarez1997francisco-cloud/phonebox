package net.oxog.phonebox.deskpanel

import android.annotation.SuppressLint
import android.app.DownloadManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.Uri
import android.os.Build
import android.os.Environment
import java.io.File

/**
 * The panel's Update button: downloads the new app from the GitHub release the computer names and opens Android's
 * installer on it, over Wi-Fi too (no USB needed). Android installs it over this app only when it is signed with the
 * same key, so a wrong file can't replace the app. The first time, Android asks to allow installs from PhoneBox.
 */
object AppUpdater {
    private const val MIME = "application/vnd.android.package-archive"
    private const val FILE = "PhoneBox-update.apk"

    /** A release asset of a GitHub repository, nothing else: the computer's answer is the only source of this link. */
    private val releaseApk = Regex(
        "https://github\\.com/[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}/releases/" +
            "(?:latest/download|download/[A-Za-z0-9._+-]{1,60})/[A-Za-z0-9._+-]{1,100}\\.apk"
    )

    @Volatile private var running = 0L

    fun validUrl(url: String): Boolean = releaseApk.matches(url) && !url.contains("/../") && !url.contains("/./")

    /**
     * Starts the download; [state] gets "downloading", then "install" (the installer opens through [open]) or "failed".
     * False when the link is not a release's app or a download is already running.
     */
    // before Android 13 a receiver takes no export flag; from 13 on it gets RECEIVER_EXPORTED (the download service is another app)
    @SuppressLint("UnspecifiedRegisterReceiverFlag")
    fun start(context: Context, url: String, state: (String) -> Unit, open: (Intent) -> Unit): Boolean {
        if (!validUrl(url) || running != 0L) return false
        val app = context.applicationContext
        val dm = app.getSystemService(Context.DOWNLOAD_SERVICE) as? DownloadManager ?: return false
        val dir = app.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: return false
        File(dir, FILE).delete()
        val request = DownloadManager.Request(Uri.parse(url))
            .setTitle("PhoneBox")
            .setMimeType(MIME)
            .setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE)
            .setDestinationInExternalFilesDir(app, Environment.DIRECTORY_DOWNLOADS, FILE)
        val id = try { dm.enqueue(request) } catch (_: Exception) { return false }
        running = id
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(c: Context, intent: Intent) {
                if (intent.getLongExtra(DownloadManager.EXTRA_DOWNLOAD_ID, -1L) != id) return
                try { app.unregisterReceiver(this) } catch (_: Exception) {}
                running = 0L
                val ok = dm.query(DownloadManager.Query().setFilterById(id))?.use { cur ->
                    cur.moveToFirst() && cur.getInt(cur.getColumnIndexOrThrow(DownloadManager.COLUMN_STATUS)) == DownloadManager.STATUS_SUCCESSFUL
                } == true
                val uri = if (ok) dm.getUriForDownloadedFile(id) else null
                if (uri == null) { state("failed"); return }
                state("install")
                open(
                    Intent(Intent.ACTION_VIEW).setDataAndType(uri, MIME)
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
                )
            }
        }
        val filter = IntentFilter(DownloadManager.ACTION_DOWNLOAD_COMPLETE)
        // the download service is another app: on Android 13+ its broadcast needs an exported receiver
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) app.registerReceiver(receiver, filter, Context.RECEIVER_EXPORTED)
        else app.registerReceiver(receiver, filter)
        state("downloading")
        return true
    }
}
