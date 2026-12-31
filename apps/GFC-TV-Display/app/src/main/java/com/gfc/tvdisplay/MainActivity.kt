package com.gfc.tvdisplay

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.net.http.SslError
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.view.KeyEvent
import android.view.ViewGroup
import android.view.WindowManager
import android.webkit.SslErrorHandler
import android.webkit.WebChromeClient
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat

class MainActivity : AppCompatActivity() {

    private lateinit var webView: WebView
    private val handler = Handler(Looper.getMainLooper())
    private var settingsDialog: AlertDialog? = null
    private var backPressDownTime = 0L
    private var pendingRetry = false

    private val retryRunnable = Runnable {
        pendingRetry = false
        val url = getSavedUrl()
        if (!url.isNullOrBlank()) {
            webView.loadUrl(url)
        }
    }

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        // Native Android wake lock: guarantees the TV stays on 24/7 while this app is visible.
        window.addFlags(
            WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON or
                WindowManager.LayoutParams.FLAG_ALLOW_LOCK_WHILE_SCREEN_ON
        )
        applyFullscreen()

        val root = FrameLayout(this).apply {
            setBackgroundColor(Color.parseColor("#070B14"))
            layoutParams = ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT
            )
        }

        webView = WebView(this).apply {
            setBackgroundColor(Color.parseColor("#070B14"))
            layoutParams = FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT,
                FrameLayout.LayoutParams.MATCH_PARENT
            )
            isFocusable = true
            isFocusableInTouchMode = true

            settings.apply {
                javaScriptEnabled = true
                domStorageEnabled = true
                databaseEnabled = true
                mediaPlaybackRequiresUserGesture = false
                loadWithOverviewMode = true
                useWideViewPort = true
                cacheMode = WebSettings.LOAD_DEFAULT
                mixedContentMode = WebSettings.MIXED_CONTENT_ALWAYS_ALLOW
                setSupportZoom(false)
                builtInZoomControls = false
                displayZoomControls = false
            }

            webChromeClient = WebChromeClient()
            webViewClient = object : WebViewClient() {
                override fun onPageFinished(view: WebView?, url: String?) {
                    super.onPageFinished(view, url)
                    handler.removeCallbacks(retryRunnable)
                    pendingRetry = false
                    applyFullscreen()
                }

                override fun onReceivedError(
                    view: WebView?,
                    request: WebResourceRequest?,
                    error: WebResourceError?
                ) {
                    super.onReceivedError(view, request, error)
                    if (request?.isForMainFrame == true) {
                        scheduleRetry()
                    }
                }

                @SuppressLint("WebViewClientOnReceivedSslError")
                override fun onReceivedSslError(
                    view: WebView?,
                    handler: SslErrorHandler?,
                    error: SslError?
                ) {
                    // For trusted LAN self-signed certs, proceed only for private/local hosts.
                    val host = error?.url?.let {
                        runCatching { android.net.Uri.parse(it).host?.lowercase() }.getOrNull()
                    }
                    if (host != null && (host.startsWith("192.168.") || host.startsWith("10.") || host.startsWith("172.") || host == "localhost")) {
                        handler?.proceed()
                    } else {
                        handler?.cancel()
                    }
                }
            }
        }

        root.addView(webView)
        setContentView(root)

        val launchUrl = extractConfiguredUrlFromIntent(intent)
        if (!launchUrl.isNullOrBlank()) {
            saveUrl(launchUrl)
            webView.loadUrl(launchUrl)
        } else {
            val savedUrl = getSavedUrl()
            if (savedUrl.isNullOrBlank()) {
                showUrlDialog(firstRun = true)
            } else {
                webView.loadUrl(savedUrl)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        val newUrl = extractConfiguredUrlFromIntent(intent)
        if (!newUrl.isNullOrBlank()) {
            handler.removeCallbacks(retryRunnable)
            pendingRetry = false
            saveUrl(newUrl)
            settingsDialog?.dismiss()
            webView.loadUrl(newUrl)
        }
    }

    override fun onResume() {
        super.onResume()
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        applyFullscreen()
        webView.onResume()
    }

    override fun onPause() {
        webView.onPause()
        super.onPause()
    }

    override fun onDestroy() {
        handler.removeCallbacks(retryRunnable)
        settingsDialog?.dismiss()
        webView.destroy()
        super.onDestroy()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            applyFullscreen()
        }
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        // Press Menu key on remote anytime to open the URL/settings dialog.
        if (event.keyCode == KeyEvent.KEYCODE_MENU && event.action == KeyEvent.ACTION_UP) {
            showUrlDialog(firstRun = false)
            return true
        }

        // Hold Back key (~1.5s) to open settings; short Back is ignored so nobody accidentally exits.
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (settingsDialog?.isShowing == true) {
                return super.dispatchKeyEvent(event)
            }
            if (event.action == KeyEvent.ACTION_DOWN) {
                if (event.repeatCount == 0) {
                    backPressDownTime = event.eventTime
                } else if (event.eventTime - backPressDownTime >= 1500L) {
                    backPressDownTime = Long.MAX_VALUE
                    showUrlDialog(firstRun = false)
                }
            }
            return true
        }

        return super.dispatchKeyEvent(event)
    }

    private fun applyFullscreen() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        controller.systemBarsBehavior =
            WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        controller.hide(WindowInsetsCompat.Type.systemBars())
    }

    private fun scheduleRetry() {
        if (pendingRetry) return
        pendingRetry = true
        handler.postDelayed(retryRunnable, RETRY_DELAY_MS)
    }

    private fun extractConfiguredUrlFromIntent(intent: Intent?): String? {
        val raw = intent?.getStringExtra(EXTRA_URL)?.trim() ?: return null
        if (raw.startsWith("http://", ignoreCase = true) || raw.startsWith("https://", ignoreCase = true)) {
            return raw
        }
        return null
    }

    private fun getSavedUrl(): String? {
        return getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getString(KEY_DISPLAY_URL, null)
            ?.trim()
    }

    private fun saveUrl(url: String) {
        getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putString(KEY_DISPLAY_URL, url.trim())
            .apply()
    }

    private fun showUrlDialog(firstRun: Boolean) {
        if (settingsDialog?.isShowing == true) return

        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            val pad = (24 * resources.displayMetrics.density).toInt()
            setPadding(pad, pad / 2, pad, 0)
        }

        val help = TextView(this).apply {
            text = "Enter your TV Message Board URL (for example:\nhttp://192.168.1.50/display?token=YOUR_TOKEN)\n\nTip: Press Menu or hold Back on the remote to reopen this screen later."
            textSize = 14f
        }
        container.addView(help)

        val input = EditText(this).apply {
            hint = "http://192.168.1.50/display?token=..."
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            setSingleLine(true)
            setText(getSavedUrl() ?: "")
            setSelection(text.length)
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply {
                topMargin = (12 * resources.displayMetrics.density).toInt()
            }
            layoutParams = lp
        }
        container.addView(input)

        val builder = AlertDialog.Builder(this)
            .setTitle(if (firstRun) "Set Up GFC TV Display" else "GFC TV Display Settings")
            .setView(container)
            .setCancelable(!firstRun)
            .setPositiveButton("Save & Open") { _, _ ->
                var entered = input.text.toString().trim()
                if (entered.isNotEmpty() && !entered.startsWith("http://", true) && !entered.startsWith("https://", true)) {
                    entered = "http://$entered"
                }
                if (entered.isNotEmpty()) {
                    handler.removeCallbacks(retryRunnable)
                    pendingRetry = false
                    saveUrl(entered)
                    webView.loadUrl(entered)
                }
            }

        if (!firstRun) {
            builder.setNeutralButton("Reload") { _, _ ->
                val current = getSavedUrl()
                if (!current.isNullOrBlank()) webView.loadUrl(current) else webView.reload()
            }
            builder.setNegativeButton("Cancel", null)
        }

        settingsDialog = builder.create().also { dialog ->
            dialog.setOnDismissListener { applyFullscreen() }
            dialog.show()
            input.requestFocus()
        }
    }

    companion object {
        private const val PREFS_NAME = "gfc_tv_display"
        private const val KEY_DISPLAY_URL = "display_url"
        private const val EXTRA_URL = "url"
        private const val RETRY_DELAY_MS = 10_000L
    }
}
