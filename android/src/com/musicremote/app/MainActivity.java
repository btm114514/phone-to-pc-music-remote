package com.musicremote.app;

import android.Manifest;
import android.app.Activity;
import android.app.NotificationManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.text.TextUtils;
import android.util.Log;
import android.view.View;
import android.view.WindowManager;
import android.webkit.JavascriptInterface;
import android.webkit.WebChromeClient;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;

import org.json.JSONObject;

/** 遥控页面：把手机端网页装进 WebView。 */
public class MainActivity extends Activity {

    public static final String EXTRA_SERVER = "server";
    private static final String TAG = "MusicRemote";
    private static final int REQ_NOTIFY = 1001;

    private WebView webView;
    private LinearLayout errorPanel;
    private TextView errorDetail;
    private String server;
    private MediaControls mediaControls;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        server = getIntent().getStringExtra(EXTRA_SERVER);
        if (TextUtils.isEmpty(server)) server = Prefs.getServer(this);
        if (TextUtils.isEmpty(server)) {
            goConnect();
            return;
        }
        Prefs.setServer(this, server);

        // 遥控页面要一直亮着
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);

        setContentView(R.layout.activity_main);
        webView = (WebView) findViewById(R.id.webView);
        errorPanel = (LinearLayout) findViewById(R.id.errorPanel);
        errorDetail = (TextView) findViewById(R.id.errorDetail);

        WebSettings settings = webView.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setLoadsImagesAutomatically(true);
        settings.setUseWideViewPort(true);
        settings.setLoadWithOverviewMode(false);
        settings.setSupportZoom(false);
        settings.setBuiltInZoomControls(false);
        settings.setTextZoom(100);
        settings.setCacheMode(WebSettings.LOAD_DEFAULT);

        webView.setBackgroundColor(0xFF08090D);
        webView.setOverScrollMode(View.OVER_SCROLL_NEVER);
        webView.addJavascriptInterface(new Bridge(), "MusicRemoteNative");

        /* 手机系统媒体控制中心：通知栏 / 锁屏 / 控制中心的媒体卡片 */
        mediaControls = new MediaControls(this, new MediaControls.Host() {
            @Override
            public String baseUrl() {
                return server == null ? null : Prefs.baseUrl(server);
            }

            @Override
            public void requestMediaRefresh() {
                if (webView != null) {
                    webView.evaluateJavascript("window.__mediaRefresh && window.__mediaRefresh()", null);
                }
            }
        });
        askNotificationPermission();

        webView.setWebChromeClient(new WebChromeClient());
        webView.setWebViewClient(new WebViewClient() {
            @Override
            public void onPageFinished(WebView view, String url) {
                Log.i(TAG, "page loaded: " + url);
            }

            @Override
            public void onReceivedError(WebView view, int errorCode, String description, String failingUrl) {
                Log.w(TAG, "page error " + errorCode + " " + description);
                showError(description);
            }
        });

        Button retry = (Button) findViewById(R.id.retryBtn);
        retry.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                load();
            }
        });
        Button switchBtn = (Button) findViewById(R.id.switchBtn);
        switchBtn.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                goConnect();
            }
        });

        load();
    }

    /** Android 13 起，发通知（包括媒体卡片）需要用户授权。 */
    private void askNotificationPermission() {
        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_NOTIFY);
        }
    }

    private boolean notificationsGranted() {
        return Build.VERSION.SDK_INT < 33
                || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED;
    }

    private boolean notificationsEnabled() {
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        return nm != null && nm.areNotificationsEnabled();
    }

    /**
     * 给网页用的诊断信息（JSON 字符串）。
     * granted：POST_NOTIFICATIONS 运行时权限；enabled：系统「允许通知」总开关。
     * 有些系统（如 HyperOS）默认把总开关关掉、也不会弹权限对话框，
     * 这时网页会显示一条提示，点「去开启」直接跳到本 App 的通知设置页。
     */
    private String mediaDiagnosticsJson() {
        JSONObject o = new JSONObject();
        try {
            o.put("granted", notificationsGranted());
            o.put("enabled", notificationsEnabled());
            o.put("sdk", Build.VERSION.SDK_INT);
            o.put("error", mediaControls == null ? "" : mediaControls.lastError());
        } catch (Exception ignored) {
            /* ignore */
        }
        return o.toString();
    }

    private void openNotificationSettingsUi() {
        try {
            Intent i = new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS);
            i.putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName());
            startActivity(i);
        } catch (Exception e) {
            try {
                Intent i = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS);
                i.setData(Uri.parse("package:" + getPackageName()));
                startActivity(i);
            } catch (Exception ignored) {
                /* ignore */
            }
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        /* 用户可能刚从系统设置里打开通知：回来时让网页刷新一下提示条和媒体状态 */
        if (webView != null) {
            webView.evaluateJavascript("window.__mediaPermission && window.__mediaPermission()", null);
        }
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != REQ_NOTIFY || webView == null) return;
        webView.evaluateJavascript("window.__mediaPermission && window.__mediaPermission()", null);
        if (notificationsGranted()) {
            webView.evaluateJavascript("window.__mediaRefresh && window.__mediaRefresh()", null);
        }
    }

    private void load() {
        String url = Prefs.baseUrl(server);
        errorPanel.setVisibility(View.GONE);
        webView.setVisibility(View.VISIBLE);
        if (url != null) {
            webView.loadUrl(url);
        }
    }

    private void showError(String detail) {
        errorPanel.setVisibility(View.VISIBLE);
        webView.setVisibility(View.GONE);
        if (TextUtils.isEmpty(detail)) detail = "请检查电脑端服务是否还在运行";
        errorDetail.setText(detail + "\n当前地址：" + server);
    }

    private void goConnect() {
        Intent intent = new Intent(this, ConnectActivity.class);
        intent.addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_NEW_TASK);
        startActivity(intent);
        finish();
    }

    @Override
    public void onBackPressed() {
        if (webView != null && webView.canGoBack()) {
            webView.goBack();
        } else {
            super.onBackPressed();
        }
    }

    @Override
    protected void onDestroy() {
        if (mediaControls != null) {
            mediaControls.release();
            mediaControls = null;
        }
        if (webView != null) {
            try {
                webView.loadUrl("about:blank");
                webView.removeJavascriptInterface("MusicRemoteNative");
                webView.destroy();
            } catch (Exception ignored) {
                // ignore
            }
            webView = null;
        }
        super.onDestroy();
    }

    /** 提供给网页里的「切换电脑」按钮和媒体状态推送调用。 */
    private class Bridge {
        /** 网页每次刷新到电脑的播放状态都会调用，用来更新系统媒体控制中心。 */
        @JavascriptInterface
        public void updateMedia(String json) {
            MediaControls controls = mediaControls;
            if (controls != null) controls.updateMedia(json);
        }

        /** 网页每次刷新状态时顺便问一下：通知权限 / 通知总开关 / 最近一次发送失败的原因。 */
        @JavascriptInterface
        public String getMediaDiagnostics() {
            return mediaDiagnosticsJson();
        }

        /** 网页提示条上的「去开启」：跳到本 App 的系统通知设置页。 */
        @JavascriptInterface
        public void openNotificationSettings() {
            runOnUiThread(new Runnable() {
                @Override
                public void run() {
                    openNotificationSettingsUi();
                }
            });
        }

        /** 还没弹过权限对话框时，由用户点按触发重新申请。 */
        @JavascriptInterface
        public void requestNotificationPermission() {
            runOnUiThread(new Runnable() {
                @Override
                public void run() {
                    askNotificationPermission();
                }
            });
        }

        @JavascriptInterface
        public void switchServer() {
            runOnUiThread(new Runnable() {
                @Override
                public void run() {
                    goConnect();
                }
            });
        }
    }
}
