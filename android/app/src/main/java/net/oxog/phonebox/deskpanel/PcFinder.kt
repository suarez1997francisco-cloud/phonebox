package net.oxog.phonebox.deskpanel

import android.content.Context
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Handler
import android.os.Looper
import android.util.Log
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.SocketException

/**
 * "Modo conectar": finds a computer on the same Wi-Fi without a QR code or a cable. When the PC's agent is in connect
 * mode it broadcasts a small JSON announcement on UDP [PORT] every second (agent: ConnectMode.cs) with the same data a
 * pairing link carries. This listens for it while the panel is on screen and hands the first valid announcement of each
 * code to [onFound], on the main thread, as a [AgentLink.PairLink] (checked by the same parser as a QR link).
 */
class PcFinder(context: Context, private val onFound: (AgentLink.PairLink) -> Unit) {
    companion object {
        const val PORT = 8769
        private const val TAG = "PcFinder"

        /**
         * An announcement as a pairing link, or null for anything else. The address the packet came from is tried first,
         * then the addresses the computer lists.
         */
        fun parse(text: String, from: String?, nowMs: Long = System.currentTimeMillis()): AgentLink.PairLink? {
            val o = runCatching { JSONObject(text) }.getOrNull() ?: return null
            if (o.optInt("phonebox") != 1) return null
            val exp = o.optLong("exp", 0)
            if (exp in 1 until nowMs) return null // an old announcement (the code no longer works)
            val hosts = (listOfNotNull(from) + o.optString("h").split(',')).map { it.trim() }.filter { it.isNotEmpty() }.distinct()
            val uri = Uri.Builder().scheme("phonebox").authority("pair")
                .appendQueryParameter("v", "1")
                .appendQueryParameter("pc", o.optString("pc"))
                .appendQueryParameter("fp", o.optString("fp"))
                .appendQueryParameter("port", o.optInt("port").toString())
                .appendQueryParameter("h", hosts.joinToString(","))
                .appendQueryParameter("c", o.optString("c"))
                .build()
            return AgentLink.PairLink.parse(uri)
        }
    }

    private val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val main = Handler(Looper.getMainLooper())
    @Volatile private var socket: DatagramSocket? = null
    private var lock: WifiManager.MulticastLock? = null
    private val offered = HashSet<String>() // codes already shown: one "Conectar" per connect mode

    fun start() {
        if (socket != null) return
        // many phones drop broadcast packets while the screen saves power unless an app holds this lock
        lock = runCatching { wifi.createMulticastLock("phonebox-connect").apply { setReferenceCounted(false); acquire() } }.getOrNull()
        val s = runCatching {
            DatagramSocket(null).apply { reuseAddress = true; broadcast = true; bind(InetSocketAddress(PORT)) }
        }.getOrElse { Log.w(TAG, "cannot listen on $PORT: ${it.message}"); stop(); return }
        socket = s
        Thread({
            val buf = ByteArray(2048)
            while (socket === s) {
                try {
                    val packet = DatagramPacket(buf, buf.size)
                    s.receive(packet)
                    val text = String(packet.data, packet.offset, packet.length, Charsets.UTF_8)
                    val link = parse(text, packet.address?.hostAddress) ?: continue
                    main.post {
                        if (socket !== s || !offered.add(link.code)) return@post
                        onFound(link)
                    }
                } catch (e: SocketException) {
                    break // closed by stop()
                } catch (e: Exception) {
                    Log.w(TAG, "announcement skipped: ${e.message}")
                }
            }
        }, "pc-finder").apply { isDaemon = true }.start()
    }

    fun stop() {
        socket?.let { socket = null; runCatching { it.close() } }
        lock?.let { lock = null; runCatching { if (it.isHeld) it.release() } }
    }
}
