package com.musicremote.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.drawable.Icon;
import android.media.MediaMetadata;
import android.media.session.MediaSession;
import android.media.session.PlaybackState;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * 安卓系统媒体控制中心（下拉通知栏 / 锁屏 / 控制中心的媒体卡片 / 耳机按键）。
 *
 * 网页里的 app.js 每次拿到电脑的播放状态，都会通过 JS 桥 MusicRemoteNative.updateMedia(json)
 * 把它推到这里；这里用 MediaSession 把它变成系统认识的「正在播放」，
 * 并维护一条 MediaStyle 通知。用户在手机媒体卡片上按播放 / 暂停 / 上一首 / 下一首时，
 * 这里直接向电脑的 /api/action 发指令，然后让网页刷新一次状态。
 *
 * 注意：这里只是「遥控器」，真正的声音仍然在电脑上播放。
 */
public class MediaControls {

    private static final String TAG = "MusicRemote";
    private static final String CHANNEL_ID = "playback";
    private static final int NOTIF_ID = 0x4d52; /* "MR" */
    private static final String ACTION_NOTIF = "com.musicremote.app.MEDIA_ACTION";

    /** 宿主（MainActivity）提供的信息与回调。 */
    public interface Host {
        /** 形如 http://192.168.1.5:8081/ ，还没连上电脑时返回 null。 */
        String baseUrl();

        /** 让网页立刻刷新一次状态。 */
        void requestMediaRefresh();
    }

    private final Context context;
    private final Host host;
    private final NotificationManager notificationManager;
    private final MediaSession session;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService actions = Executors.newSingleThreadExecutor();
    private final ExecutorService artLoader = Executors.newSingleThreadExecutor();
    private final ExecutorService poller = Executors.newSingleThreadExecutor();

    private long nativePollMs = 2000;
    private boolean pollScheduled = false;
    private boolean pollInFlight = false;
    private boolean pollUnsupported = false;
    private int pollFailures = 0;
    private String pollLog = "";

    private boolean destroyed = false;
    private boolean active = false; /* 系统媒体卡片是否在显示 */
    private boolean registered = false;
    private boolean playing = false;

    private String title = "";
    private String artist = "";
    private String appName = "";
    private String sessionId = "";
    private long durationMs = 0;
    private long positionMs = 0;
    private float rate = 1f;
    private String artKey = "";
    private Bitmap art = null;
    private String lastError = ""; /* 最近一次 notify 失败的原因，供网页上的诊断提示使用 */

    /** 通知栏上的三个按钮（上一首 / 播放暂停 / 下一首）通过广播回到这里。 */
    private final BroadcastReceiver receiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context c, Intent intent) {
            String cmd = intent.getStringExtra("cmd");
            if (cmd != null) handleCommand(cmd);
        }
    };

    public MediaControls(Context context, Host host) {
        this.context = context;
        this.host = host;
        this.notificationManager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
        ensureChannel();

        session = new MediaSession(context, "MusicRemote");
        session.setCallback(new MediaSession.Callback() {
            @Override
            public void onPlay() {
                sendAction("play", -1);
            }

            @Override
            public void onPause() {
                sendAction("pause", -1);
            }

            @Override
            public void onSkipToNext() {
                sendAction("next", -1);
            }

            @Override
            public void onSkipToPrevious() {
                sendAction("prev", -1);
            }

            @Override
            public void onStop() {
                sendAction("pause", -1);
            }

            @Override
            public void onSeekTo(long pos) {
                sendAction("seek", Math.max(0, pos));
            }
        });
        session.setFlags(MediaSession.FLAG_HANDLES_MEDIA_BUTTONS | MediaSession.FLAG_HANDLES_TRANSPORT_CONTROLS);
        session.setActive(false);

        IntentFilter filter = new IntentFilter(ACTION_NOTIF);
        try {
            if (Build.VERSION.SDK_INT >= 33) {
                context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED);
            } else {
                context.registerReceiver(receiver, filter);
            }
            registered = true;
        } catch (Exception e) {
            Log.w(TAG, "register media receiver failed: " + e.getMessage());
        }

        /* 原生层自己的后台轮询：不依赖网页的定时器 */
        schedulePoll(1500);
    }

    /* ------------------------- 接收网页的状态 ------------------------- */

    /** 网页端（app.js 的 pushMediaState）通过 JS 桥调用，可能在任意线程。 */
    public void updateMedia(final String json) {
        main.post(new Runnable() {
            @Override
            public void run() {
                if (destroyed) return;
                try {
                    handleState(new JSONObject(json));
                } catch (Exception e) {
                    Log.w(TAG, "updateMedia parse failed: " + e.getMessage());
                }
            }
        });
    }

    private void handleState(JSONObject o) {
        if (!o.optBoolean("active", false)) {
            hide();
            return;
        }

        title = o.optString("title", "");
        artist = o.optString("artist", "");
        appName = o.optString("appName", "");
        playing = o.optBoolean("playing", false);
        durationMs = o.optLong("durationMs", 0);
        positionMs = o.optLong("positionMs", 0);
        rate = (float) o.optDouble("rate", 1);
        if (rate <= 0) rate = 1f;
        sessionId = o.optString("sessionId", "");

        String newKey = o.optString("artKey", "");
        if (!newKey.equals(artKey)) {
            artKey = newKey;
            art = null;
            if (!newKey.isEmpty()) loadArt(newKey, o.optString("artUrl", ""));
        }

        active = true;
        if (!session.isActive()) session.setActive(true);
        session.setMetadata(buildMetadata());
        session.setPlaybackState(buildPlaybackState());
        postNotification();
    }

    /** 电脑上没在放歌，或者连接断了：把媒体卡片收起来。 */
    private void hide() {
        if (!active) return;
        active = false;
        playing = false;
        artKey = "";
        art = null;
        try {
            session.setActive(false);
        } catch (Exception ignored) {
            /* ignore */
        }
        try {
            notificationManager.cancel(NOTIF_ID);
        } catch (Exception ignored) {
            /* ignore */
        }
    }

    /* ------------------------- 原生后台轮询 ------------------------- */

    /* 网页退到后台后，WebView 的 setTimeout 会被 Chromium 限流（隐藏 5 分钟后
       大约每分钟才醒一次），只靠 app.js 推送的话，通知栏 / 灵动岛里的歌名、
       歌手和进度会停在旧歌上。所以原生层自己定时向电脑拉一份「媒体卡片数据」
       （/api/media，字段和 app.js 的 pushMediaState 相同），不依赖网页是否在跑。 */

    private final Runnable pollTick = new Runnable() {
        @Override
        public void run() {
            pollScheduled = false;
            if (destroyed || pollUnsupported) return;
            startPoll();
            schedulePoll(nativePollMs);
        }
    };

    private void schedulePoll(long delayMs) {
        if (destroyed || pollScheduled || pollUnsupported) return;
        pollScheduled = true;
        main.postDelayed(pollTick, delayMs);
    }

    private void startPoll() {
        if (destroyed || pollInFlight || pollUnsupported) return;
        final String base = host.baseUrl();
        if (base == null || base.isEmpty()) return;
        pollInFlight = true;
        final String sid = sessionId;
        poller.execute(new Runnable() {
            @Override
            public void run() {
                HttpURLConnection conn = null;
                JSONObject payload = null;
                int httpCode = 0;
                try {
                    String q = base + "api/media?force=1";
                    if (sid != null && !sid.isEmpty()) q += "&session=" + URLEncoder.encode(sid, "UTF-8");
                    conn = (HttpURLConnection) new URL(q).openConnection();
                    conn.setConnectTimeout(4000);
                    conn.setReadTimeout(6000);
                    conn.setRequestMethod("GET");
                    httpCode = conn.getResponseCode();
                    if (httpCode == 200) {
                        InputStream in = conn.getInputStream();
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = in.read(buf)) > 0) bos.write(buf, 0, n);
                        in.close();
                        JSONObject body = new JSONObject(new String(bos.toByteArray(), "UTF-8"));
                        if (body.optBoolean("ok", false)) payload = body.optJSONObject("data");
                    }
                } catch (Exception e) {
                    Log.w(TAG, "media poll failed: " + e.getMessage());
                } finally {
                    if (conn != null) conn.disconnect();
                }
                final JSONObject result = payload;
                final int code = httpCode;
                main.post(new Runnable() {
                    @Override
                    public void run() {
                        pollInFlight = false;
                        if (destroyed) return;
                        if (result != null) {
                            pollFailures = 0;
                            String sig = result.optString("title") + "|" + result.optString("artist")
                                    + "|" + result.optBoolean("playing") + "|" + result.optBoolean("active");
                            if (!sig.equals(pollLog)) {
                                pollLog = sig;
                                Log.i(TAG, "media poll -> " + sig);
                            }
                            handleState(result);
                            return;
                        }
                        /* 电脑端还是旧版本（没有 /api/media）：停掉原生轮询，继续用网页推送 */
                        if (code == 404) {
                            pollUnsupported = true;
                            return;
                        }
                        pollFailures += 1;
                        if (pollFailures >= 2) hide();
                    }
                });
            }
        });
    }

    /* ------------------------- 系统控件 -> 电脑 ------------------------- */

    private void handleCommand(String cmd) {
        if ("play".equals(cmd) || "pause".equals(cmd) || "next".equals(cmd) || "prev".equals(cmd)) {
            sendAction(cmd, -1);
        }
    }

    private void sendAction(final String action, final long seekMs) {
        if (destroyed) return;
        final String base = host.baseUrl();
        if (base == null || base.isEmpty()) return;
        final String sid = sessionId;

        /* 先在本地把按钮状态切过去，手机锁屏时也能立刻看到反馈；随后的刷新会校正 */
        if ("play".equals(action)) setPlaying(true);
        else if ("pause".equals(action)) setPlaying(false);

        actions.execute(new Runnable() {
            @Override
            public void run() {
                HttpURLConnection conn = null;
                try {
                    JSONObject body = new JSONObject();
                    body.put("action", action);
                    if (sid != null && !sid.isEmpty()) body.put("sessionId", sid);
                    if (seekMs >= 0) body.put("value", seekMs);
                    byte[] bytes = body.toString().getBytes("UTF-8");

                    URL url = new URL(base + "api/action");
                    conn = (HttpURLConnection) url.openConnection();
                    conn.setConnectTimeout(4000);
                    conn.setReadTimeout(8000);
                    conn.setRequestMethod("POST");
                    conn.setDoOutput(true);
                    conn.setFixedLengthStreamingMode(bytes.length);
                    conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
                    OutputStream out = conn.getOutputStream();
                    out.write(bytes);
                    out.flush();
                    out.close();
                    int code = conn.getResponseCode();
                    Log.i(TAG, "media action " + action + " -> HTTP " + code);
                } catch (Exception e) {
                    Log.w(TAG, "media action " + action + " failed: " + e.getMessage());
                } finally {
                    if (conn != null) conn.disconnect();
                    main.post(new Runnable() {
                        @Override
                        public void run() {
                            if (!destroyed) {
                                host.requestMediaRefresh();
                                startPoll();
                            }
                        }
                    });
                }
            }
        });
    }

    private void setPlaying(boolean value) {
        if (playing == value) return;
        playing = value;
        if (!active) return;
        session.setPlaybackState(buildPlaybackState());
        postNotification();
    }

    /* ------------------------- MediaSession 内容 ------------------------- */

    private MediaMetadata buildMetadata() {
        MediaMetadata.Builder b = new MediaMetadata.Builder()
                .putString(MediaMetadata.METADATA_KEY_TITLE, title.isEmpty() ? "未知曲目" : title)
                .putString(MediaMetadata.METADATA_KEY_ARTIST, artist)
                .putString(MediaMetadata.METADATA_KEY_ALBUM, appName)
                .putLong(MediaMetadata.METADATA_KEY_DURATION, durationMs);
        if (art != null) b.putBitmap(MediaMetadata.METADATA_KEY_ALBUM_ART, art);
        return b.build();
    }

    private PlaybackState buildPlaybackState() {
        long actions = PlaybackState.ACTION_PLAY | PlaybackState.ACTION_PAUSE
                | PlaybackState.ACTION_PLAY_PAUSE | PlaybackState.ACTION_SKIP_TO_NEXT
                | PlaybackState.ACTION_SKIP_TO_PREVIOUS | PlaybackState.ACTION_STOP
                | PlaybackState.ACTION_SEEK_TO;
        return new PlaybackState.Builder()
                .setActions(actions)
                .setState(playing ? PlaybackState.STATE_PLAYING : PlaybackState.STATE_PAUSED,
                        Math.max(0, positionMs), playing ? rate : 0f, SystemClock.elapsedRealtime())
                .build();
    }

    /* ------------------------- 通知 ------------------------- */

    private void ensureChannel() {
        if (Build.VERSION.SDK_INT < 26) return;
        try {
            NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "播放控制",
                    NotificationManager.IMPORTANCE_LOW);
            ch.setDescription("在通知栏、锁屏和控制中心显示电脑上正在播放的歌曲");
            ch.setShowBadge(false);
            ch.setLockscreenVisibility(Notification.VISIBILITY_PUBLIC);
            notificationManager.createNotificationChannel(ch);
        } catch (Exception e) {
            Log.w(TAG, "create channel failed: " + e.getMessage());
        }
    }

    private PendingIntent actionIntent(String cmd) {
        Intent i = new Intent(ACTION_NOTIF);
        i.setPackage(context.getPackageName());
        i.putExtra("cmd", cmd);
        return PendingIntent.getBroadcast(context, cmd.hashCode(), i,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private PendingIntent openAppIntent() {
        Intent i = new Intent(context, MainActivity.class);
        i.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(context, 0, i,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private void postNotification() {
        Notification.Builder b;
        if (Build.VERSION.SDK_INT >= 26) {
            b = new Notification.Builder(context, CHANNEL_ID);
        } else {
            b = new Notification.Builder(context);
        }

        int playIcon = playing ? R.drawable.ic_media_pause : R.drawable.ic_media_play;
        b.setSmallIcon(R.drawable.ic_stat_note)
                .setContentTitle(title.isEmpty() ? "电脑音乐" : title)
                .setContentText(artist)
                .setContentIntent(openAppIntent())
                .setVisibility(Notification.VISIBILITY_PUBLIC)
                .setCategory(Notification.CATEGORY_TRANSPORT)
                .setShowWhen(false)
                .setOnlyAlertOnce(true)
                .setOngoing(playing)
                .addAction(new Notification.Action.Builder(
                        Icon.createWithResource(context, R.drawable.ic_media_prev), "上一首",
                        actionIntent("prev")).build())
                .addAction(new Notification.Action.Builder(
                        Icon.createWithResource(context, playIcon), playing ? "暂停" : "播放",
                        actionIntent(playing ? "pause" : "play")).build())
                .addAction(new Notification.Action.Builder(
                        Icon.createWithResource(context, R.drawable.ic_media_next), "下一首",
                        actionIntent("next")).build());
        if (!appName.isEmpty()) b.setSubText(appName);

        Notification.MediaStyle style = new Notification.MediaStyle();
        style.setMediaSession(session.getSessionToken());
        style.setShowActionsInCompactView(0, 1, 2);
        b.setStyle(style);
        b.setColor(0xFF8B7BFF);

        try {
            notificationManager.notify(NOTIF_ID, b.build());
            lastError = "";
        } catch (Exception e) {
            lastError = e.getClass().getSimpleName() + ": " + e.getMessage();
            Log.w(TAG, "notify failed: " + e.getMessage());
        }
    }

    /** 最近一次 postNotification 的失败原因；成功后清空。 */
    public String lastError() {
        return lastError == null ? "" : lastError;
    }

    /* ------------------------- 封面 ------------------------- */

    private void loadArt(final String key, final String artUrl) {
        final String base = host.baseUrl();
        if (base == null || artUrl == null || artUrl.isEmpty()) return;
        final String full = artUrl.startsWith("http")
                ? artUrl
                : base + (artUrl.startsWith("/") ? artUrl.substring(1) : artUrl);

        artLoader.execute(new Runnable() {
            @Override
            public void run() {
                Bitmap bmp = null;
                HttpURLConnection conn = null;
                try {
                    URL url = new URL(full);
                    conn = (HttpURLConnection) url.openConnection();
                    conn.setConnectTimeout(4000);
                    conn.setReadTimeout(6000);
                    if (conn.getResponseCode() == 200) {
                        InputStream in = conn.getInputStream();
                        ByteArrayOutputStream bos = new ByteArrayOutputStream();
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = in.read(buf)) > 0) bos.write(buf, 0, n);
                        in.close();
                        byte[] data = bos.toByteArray();
                        bmp = BitmapFactory.decodeByteArray(data, 0, data.length);
                    }
                } catch (Exception e) {
                    Log.w(TAG, "art load failed: " + e.getMessage());
                } finally {
                    if (conn != null) conn.disconnect();
                }
                final Bitmap bitmap = bmp;
                if (bitmap == null) return;
                main.post(new Runnable() {
                    @Override
                    public void run() {
                        if (destroyed || !active || !key.equals(artKey)) return;
                        art = bitmap;
                        session.setMetadata(buildMetadata());
                        postNotification();
                    }
                });
            }
        });
    }

    /* ------------------------- 释放 ------------------------- */

    public void release() {
        destroyed = true;
        main.removeCallbacksAndMessages(null);
        try {
            if (registered) context.unregisterReceiver(receiver);
        } catch (Exception ignored) {
            /* ignore */
        }
        registered = false;
        try {
            notificationManager.cancel(NOTIF_ID);
        } catch (Exception ignored) {
            /* ignore */
        }
        try {
            session.setActive(false);
            session.release();
        } catch (Exception ignored) {
            /* ignore */
        }
        actions.shutdownNow();
        artLoader.shutdownNow();
        poller.shutdownNow();
    }
}
