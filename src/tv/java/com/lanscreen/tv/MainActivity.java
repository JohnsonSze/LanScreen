package com.lanscreen.tv;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.DialogInterface;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.graphics.drawable.GradientDrawable;
import android.media.AudioManager;
import android.net.wifi.WifiManager;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.TextView;

import java.io.EOFException;
import java.net.ConnectException;
import java.net.InetAddress;
import java.net.NoRouteToHostException;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.util.Locale;

public class MainActivity extends Activity implements SurfaceHolder.Callback, VideoDecoder.Listener {
    private static final String PREFS = "lanscreen";

    private final Handler ui = new Handler(Looper.getMainLooper());
    private FrameLayout root;
    private SurfaceView surfaceView;
    private TextView statusView;
    private TextView statsView;
    private SharedPreferences prefs;
    private byte[] key;
    private WifiManager.MulticastLock multicastLock;

    private Surface surface;
    private volatile boolean running;
    private Thread netThread;
    private volatile LanClient client;
    private volatile VideoDecoder decoder;
    private AudioPlayer audio;

    private volatile int videoW = 16, videoH = 9;
    private volatile boolean showingVideo;
    private volatile String serverInfo = "";
    private volatile String peer = "";
    private boolean statsVisible;
    private long statBytes, statFrames;

    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
                | WindowManager.LayoutParams.FLAG_FULLSCREEN);
        setVolumeControlStream(AudioManager.STREAM_MUSIC);
        prefs = getSharedPreferences(PREFS, MODE_PRIVATE);
        key = Crypto.fromHex(Secret.KEY_HEX);

        root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);

        surfaceView = new SurfaceView(this);
        surfaceView.getHolder().addCallback(this);
        root.addView(surfaceView, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT, Gravity.CENTER));

        statusView = new TextView(this);
        statusView.setTextColor(Color.WHITE);
        statusView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 22);
        statusView.setGravity(Gravity.CENTER);
        statusView.setLineSpacing(0, 1.2f);
        statusView.setPadding(dp(28), dp(20), dp(28), dp(20));
        statusView.setBackground(rounded(0xD0202020));
        root.addView(statusView, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.CENTER));

        statsView = new TextView(this);
        statsView.setTextColor(Color.WHITE);
        statsView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        statsView.setPadding(dp(12), dp(8), dp(12), dp(8));
        statsView.setBackground(rounded(0xA0000000));
        statsView.setVisibility(View.GONE);
        FrameLayout.LayoutParams slp = new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.TOP | Gravity.LEFT);
        slp.setMargins(dp(24), dp(24), 0, 0);
        root.addView(statsView, slp);

        setContentView(root);
        root.addOnLayoutChangeListener(new View.OnLayoutChangeListener() {
            @Override
            public void onLayoutChange(View v, int l, int t, int r, int b, int ol, int ot, int or2, int ob) {
                fitVideo();
            }
        });

        WifiManager wm = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
        if (wm != null) {
            multicastLock = wm.createMulticastLock("lanscreen");
            multicastLock.setReferenceCounted(false);
        }
        statusView.setText("準備中…");
    }

    @Override protected void onStart() {
        super.onStart();
        if (surface != null && surface.isValid()) startStreaming();
    }

    @Override protected void onResume() {
        super.onResume();
        hideSystemUi();
    }

    @Override public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) hideSystemUi();
    }

    @Override protected void onStop() {
        stopStreaming();
        super.onStop();
    }

    @Override protected void onDestroy() {
        stopStreaming();
        super.onDestroy();
    }

    @Override public void surfaceCreated(SurfaceHolder holder) {
        surface = holder.getSurface();
        startStreaming();
    }

    @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) { }

    @Override public void surfaceDestroyed(SurfaceHolder holder) {
        stopStreaming();
        surface = null;
    }

    private void startStreaming() {
        if (running || surface == null) return;
        running = true;
        showingVideo = false;
        final VideoDecoder dec = new VideoDecoder(surface, this);
        final AudioPlayer aud = new AudioPlayer();
        decoder = dec;
        audio = aud;
        dec.start();
        aud.start();
        if (multicastLock != null) {
            try { multicastLock.acquire(); } catch (Exception ignored) { }
        }
        netThread = new Thread(new Runnable() {
            @Override public void run() { netLoop(dec, aud); }
        }, "lan-net");
        netThread.start();
        ui.removeCallbacks(statsTick);
        ui.postDelayed(statsTick, 1000);
    }

    private void stopStreaming() {
        if (!running) return;
        running = false;
        showingVideo = false;
        LanClient c = client;
        if (c != null) c.shutdown();
        Thread t = netThread;
        netThread = null;
        if (t != null) {
            t.interrupt();
            try { t.join(1500); } catch (InterruptedException ignored) { }
        }
        VideoDecoder d = decoder;
        decoder = null;
        if (d != null) d.stop();
        AudioPlayer a = audio;
        audio = null;
        if (a != null) a.stop();
        if (multicastLock != null) {
            try { multicastLock.release(); } catch (Exception ignored) { }
        }
        ui.removeCallbacks(statsTick);
    }

    private void netLoop(final VideoDecoder dec, final AudioPlayer aud) {
        final LanClient c = new LanClient(key);
        client = c;
        final LanClient.Listener listener = new LanClient.Listener() {
            @Override public void onVideoConfig(byte[] sps, byte[] pps) { dec.submitConfig(sps, pps); }
            @Override public void onVideoFrame(byte[] buf, int off, int len, boolean keyFrame, long ptsMs) {
                dec.submitFrame(buf, off, len, keyFrame, ptsMs);
            }
            @Override public void onAudioConfig(int sampleRate, int channels) { aud.configure(sampleRate, channels); }
            @Override public void onAudioData(byte[] buf, int off, int len) { aud.submit(buf, off, len); }
            @Override public void onInfo(String text) { serverInfo = text; }
        };
        int misses = 0;
        while (running) {
            InetAddress addr;
            int port;
            String label;
            try {
                String manual = prefs.getString("manual_host", "").trim();
                if (manual.length() > 0) {
                    String host = manual;
                    port = LanClient.DEFAULT_TCP_PORT;
                    int colon = manual.lastIndexOf(':');
                    if (colon > 0) {
                        host = manual.substring(0, colon).trim();
                        port = Integer.parseInt(manual.substring(colon + 1).trim());
                    }
                    setStatus("正在連線到 " + manual + " …");
                    addr = InetAddress.getByName(host);
                    label = manual;
                } else {
                    setStatus(misses < 4
                            ? "正在區域網絡尋找電腦…"
                            : "仍未找到電腦…\n\n請確認電腦已開啟 LanScreenServer，\n而且電腦和電視連接同一個網絡。\n\n按遙控器 OK 鍵可手動輸入電腦 IP");
                    LanClient.Found f = c.discover(1500);
                    if (f != null) {
                        misses = 0;
                        addr = f.address;
                        port = f.port;
                        label = f.name + "（" + f.address.getHostAddress() + "）";
                    } else {
                        misses++;
                        String last = prefs.getString("last_host", "");
                        if (last.length() == 0 || misses % 3 != 0) continue;
                        addr = InetAddress.getByName(last);
                        port = prefs.getInt("last_port", LanClient.DEFAULT_TCP_PORT);
                        label = last;
                    }
                }
            } catch (Exception e) {
                if (!running) break;
                setStatus(describe(e));
                pause(2500);
                continue;
            }

            final String fHost = addr.getHostAddress();
            final int fPort = port;
            final String fLabel = label;
            peer = label;
            serverInfo = "";
            dec.reset();
            aud.reset();
            try {
                c.run(addr, port, listener, new Runnable() {
                    @Override public void run() {
                        prefs.edit().putString("last_host", fHost).putInt("last_port", fPort).apply();
                        setStatus("已連線：" + fLabel + "\n等待畫面…");
                    }
                });
            } catch (Exception e) {
                if (!running) break;
                showingVideo = false;
                setStatus(describe(e));
                pause(e instanceof LanClient.AuthException ? 5000 : 1500);
            }
        }
    }

    private String describe(Exception e) {
        if (e instanceof LanClient.AuthException) {
            return ((LanClient.AuthException) e).rejectedByServer
                    ? "電腦拒絕了連線：金鑰不符。\n\n請安裝同一次 BUILD 產生的 APK，\n並使用同一個資料夾內的 LanScreenServer。"
                    : "對方不是你的電腦（驗證失敗），已拒絕連線。";
        }
        if (e instanceof EOFException) return "電腦已中斷連線，重新連線中…";
        if (e instanceof ConnectException || e instanceof NoRouteToHostException) {
            return "連不上電腦。\n請確認電腦端程式已開啟，以及防火牆已允許。";
        }
        if (e instanceof SocketTimeoutException) return "連線逾時，重新連線中…";
        if (e instanceof UnknownHostException || e instanceof NumberFormatException) {
            return "手動輸入的 IP 格式不正確。\n按 OK 鍵重新輸入。";
        }
        String m = e.getMessage();
        return "連線中斷：" + (m == null ? e.getClass().getSimpleName() : m) + "\n重新連線中…";
    }

    private void setStatus(final String text) {
        ui.post(new Runnable() {
            @Override public void run() {
                statusView.setText(text);
                if (!showingVideo) statusView.setVisibility(View.VISIBLE);
            }
        });
    }

    private static void pause(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException ignored) { }
    }

    @Override public void onVideoSize(int width, int height) {
        videoW = width;
        videoH = height;
        ui.post(new Runnable() { @Override public void run() { fitVideo(); } });
    }

    @Override public void onFirstFrame() {
        showingVideo = true;
        ui.post(new Runnable() { @Override public void run() { statusView.setVisibility(View.GONE); } });
    }

    @Override public void onDecoderProblem(String message) {
        LanClient c = client;
        if (c != null) c.requestKeyframe();
    }

    private void fitVideo() {
        int W = root.getWidth(), H = root.getHeight();
        int vw = videoW, vh = videoH;
        if (W <= 0 || H <= 0 || vw <= 0 || vh <= 0) return;
        int w, h;
        if ((long) W * vh > (long) H * vw) {
            h = H;
            w = (int) ((long) H * vw / vh);
        } else {
            w = W;
            h = (int) ((long) W * vh / vw);
        }
        FrameLayout.LayoutParams lp = (FrameLayout.LayoutParams) surfaceView.getLayoutParams();
        if (lp.width != w || lp.height != h) {
            lp.width = w;
            lp.height = h;
            lp.gravity = Gravity.CENTER;
            surfaceView.setLayoutParams(lp);
        }
    }

    private final Runnable statsTick = new Runnable() {
        @Override public void run() {
            if (!running) return;
            LanClient c = client;
            VideoDecoder d = decoder;
            long bytes = c != null ? c.bytesReceived : 0;
            long frames = d != null ? d.renderedFrames : 0;
            long db = Math.max(0, bytes - statBytes);
            long df = Math.max(0, frames - statFrames);
            statBytes = bytes;
            statFrames = frames;
            if (statsVisible) {
                statsView.setText(String.format(Locale.US, "%d×%d   %d fps   %.1f Mbps\n%s\n%s\n（按 OK 鍵隱藏）",
                        videoW, videoH, df, db * 8 / 1e6, serverInfo, peer));
            }
            ui.postDelayed(this, 1000);
        }
    };

    @Override public boolean onKeyDown(int keyCode, KeyEvent event) {
        switch (keyCode) {
            case KeyEvent.KEYCODE_DPAD_CENTER:
            case KeyEvent.KEYCODE_ENTER:
            case KeyEvent.KEYCODE_NUMPAD_ENTER:
                if (showingVideo) toggleStats(); else showHostDialog();
                return true;
            case KeyEvent.KEYCODE_MENU:
                showHostDialog();
                return true;
            default:
                return super.onKeyDown(keyCode, event);
        }
    }

    private void toggleStats() {
        statsVisible = !statsVisible;
        if (statsVisible) statsView.setText("統計資料更新中…");
        statsView.setVisibility(statsVisible ? View.VISIBLE : View.GONE);
    }

    private void showHostDialog() {
        final EditText input = new EditText(this);
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        input.setSingleLine(true);
        input.setHint("例如 192.168.1.20");
        input.setText(prefs.getString("manual_host", ""));
        input.setSelection(input.getText().length());
        FrameLayout box = new FrameLayout(this);
        box.setPadding(dp(24), dp(8), dp(24), 0);
        box.addView(input);
        new AlertDialog.Builder(this, android.R.style.Theme_DeviceDefault_Dialog_Alert)
                .setTitle("電腦 IP 位址")
                .setMessage("留空 = 自動搜尋（建議）。\n電腦端視窗會顯示它的內網 IP。")
                .setView(box)
                .setPositiveButton("確定", new DialogInterface.OnClickListener() {
                    @Override public void onClick(DialogInterface d, int which) { saveHost(input.getText().toString().trim()); }
                })
                .setNeutralButton("自動搜尋", new DialogInterface.OnClickListener() {
                    @Override public void onClick(DialogInterface d, int which) { saveHost(""); }
                })
                .setNegativeButton("取消", null)
                .show();
    }

    private void saveHost(String host) {
        prefs.edit().putString("manual_host", host).apply();
        LanClient c = client;
        if (c != null) c.closeSocket();
    }

    @SuppressWarnings("deprecation")
    private void hideSystemUi() {
        getWindow().getDecorView().setSystemUiVisibility(
                View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                        | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                        | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
    }

    private GradientDrawable rounded(int argb) {
        GradientDrawable g = new GradientDrawable();
        g.setColor(argb);
        g.setCornerRadius(dp(12));
        return g;
    }

    private int dp(int v) {
        return (int) TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics());
    }
}
