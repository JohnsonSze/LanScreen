package com.lanscreen.tv;

import android.media.MediaCodec;
import android.media.MediaFormat;
import android.os.Build;
import android.util.Log;
import android.view.Surface;

import java.nio.ByteBuffer;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;

final class VideoDecoder implements Runnable {
    private static final String TAG = "LanScreen";
    private static final String MIME = "video/avc";

    interface Listener {
        void onVideoSize(int width, int height);
        void onFirstFrame();
        void onDecoderProblem(String message);
    }

    private static final class Item {
        static final int CONFIG = 0, FRAME = 1, RESET = 2;
        final int kind;
        final byte[] a, b;
        final boolean key;
        final long ptsUs;
        Item(int kind, byte[] a, byte[] b, boolean key, long ptsUs) {
            this.kind = kind; this.a = a; this.b = b; this.key = key; this.ptsUs = ptsUs;
        }
    }

    private final Surface surface;
    private final Listener listener;
    private final LinkedBlockingQueue<Item> queue = new LinkedBlockingQueue<Item>();
    private volatile boolean running;
    private Thread thread;

    private MediaCodec codec;
    private boolean waitingForKeyframe = true;
    private boolean firstFrameShown;
    private long lastProblemAt;
    volatile int renderedFrames;

    VideoDecoder(Surface surface, Listener listener) {
        this.surface = surface;
        this.listener = listener;
    }

    void start() {
        running = true;
        thread = new Thread(this, "video-decoder");
        thread.setPriority(Thread.MAX_PRIORITY);
        thread.start();
    }

    void stop() {
        running = false;
        Thread t = thread;
        if (t != null) {
            t.interrupt();
            try { t.join(2000); } catch (InterruptedException ignored) { }
        }
    }

    void reset() {
        queue.clear();
        queue.offer(new Item(Item.RESET, null, null, false, 0));
    }

    void submitConfig(byte[] sps, byte[] pps) {
        queue.clear();
        queue.offer(new Item(Item.CONFIG, sps, pps, false, 0));
    }

    void submitFrame(byte[] buf, int off, int len, boolean key, long ptsMs) {
        if (queue.size() > 90) {
            queue.clear();
            problem("decoder backlog");
        }
        byte[] copy = new byte[len];
        System.arraycopy(buf, off, copy, 0, len);
        queue.offer(new Item(Item.FRAME, copy, null, key, ptsMs * 1000L));
    }

    @Override public void run() {
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        try {
            while (running) {
                Item it = queue.poll(3, TimeUnit.MILLISECONDS);
                try {
                    if (it != null) {
                        if (it.kind == Item.CONFIG) configure(it.a, it.b);
                        else if (it.kind == Item.FRAME) feed(it, info);
                        else { releaseCodec(); firstFrameShown = false; }
                    }
                    drain(info);
                } catch (InterruptedException e) {
                    throw e;
                } catch (Exception e) {
                    Log.w(TAG, "decoder error", e);
                    releaseCodec();
                    problem("decoder error: " + e);
                }
            }
        } catch (InterruptedException ignored) {
        } finally {
            releaseCodec();
        }
    }

    private void problem(String msg) {
        long now = System.currentTimeMillis();
        if (now - lastProblemAt < 2000) return;
        lastProblemAt = now;
        listener.onDecoderProblem(msg);
    }

    private void configure(byte[] sps, byte[] pps) throws Exception {
        releaseCodec();
        int[] wh = SpsParser.parse(sps);
        int w = wh != null ? wh[0] : 1920;
        int h = wh != null ? wh[1] : 1080;
        listener.onVideoSize(w, h);

        Exception last = null;
        for (int attempt = 0; attempt < 3; attempt++) {
            MediaCodec c = MediaCodec.createDecoderByType(MIME);
            try {
                MediaFormat f = MediaFormat.createVideoFormat(MIME, w, h);
                f.setByteBuffer("csd-0", ByteBuffer.wrap(withStartCode(sps)));
                f.setByteBuffer("csd-1", ByteBuffer.wrap(withStartCode(pps)));
                f.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, Math.max(2 * 1024 * 1024, w * h));
                applyLowLatency(f, c.getName(), attempt);
                c.configure(f, surface, null, 0);
                c.start();
                codec = c;
                waitingForKeyframe = true;
                Log.i(TAG, "decoder " + c.getName() + " " + w + "x" + h + " (attempt " + attempt + ")");
                return;
            } catch (Exception e) {
                last = e;
                try { c.release(); } catch (Exception ignored) { }
            }
        }
        throw last;
    }

    private static void applyLowLatency(MediaFormat f, String name, int attempt) {
        if (attempt >= 2) return;
        if (Build.VERSION.SDK_INT >= 30) f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
        if (Build.VERSION.SDK_INT >= 23) f.setInteger(MediaFormat.KEY_PRIORITY, 0);
        if (attempt >= 1) return;
        String n = name == null ? "" : name.toLowerCase();
        boolean oldXiaomi = "xiaomi".equalsIgnoreCase(Build.MANUFACTURER) && Build.VERSION.SDK_INT <= 23;
        if (!oldXiaomi) f.setInteger("vdec-lowlatency", 1);
        if (Build.VERSION.SDK_INT >= 26) {
            if (n.startsWith("omx.qcom") || n.startsWith("c2.qti")) {
                f.setInteger("vendor.qti-ext-dec-picture-order.enable", 1);
                f.setInteger("vendor.qti-ext-dec-low-latency.enable", 1);
            } else if (n.startsWith("omx.amlogic") || n.startsWith("c2.amlogic")) {
                f.setInteger("vendor.low-latency.enable", 1);
            } else if (n.startsWith("omx.exynos") || n.startsWith("c2.exynos")) {
                f.setInteger("vendor.rtc-ext-dec-low-latency.enable", 1);
            } else if (n.startsWith("omx.hisi") || n.startsWith("c2.hisi")) {
                f.setInteger("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-req", 1);
                f.setInteger("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-rdy", -1);
            }
        }
    }

    private void feed(Item it, MediaCodec.BufferInfo info) throws Exception {
        if (codec == null) return;
        if (waitingForKeyframe && !it.key) return;
        long giveUp = System.nanoTime() + 500000000L;
        int idx;
        while (true) {
            idx = codec.dequeueInputBuffer(4000);
            if (idx >= 0) break;
            drain(info);
            if (!running) return;
            if (System.nanoTime() > giveUp) { problem("decoder stalled"); return; }
        }
        ByteBuffer ib = codec.getInputBuffer(idx);
        if (ib == null || it.a.length > ib.capacity()) {
            codec.queueInputBuffer(idx, 0, 0, it.ptsUs, 0);
            waitingForKeyframe = true;
            problem("frame too large");
            return;
        }
        ib.clear();
        ib.put(it.a);
        codec.queueInputBuffer(idx, 0, it.a.length, it.ptsUs, 0);
        if (it.key) waitingForKeyframe = false;
    }

    private void drain(MediaCodec.BufferInfo info) {
        if (codec == null) return;
        int newest = -1;
        while (true) {
            int o = codec.dequeueOutputBuffer(info, 0);
            if (o >= 0) {
                if (newest >= 0) codec.releaseOutputBuffer(newest, false);
                newest = o;
            } else if (o == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                reportFormat(codec.getOutputFormat());
            } else if (o == MediaCodec.INFO_TRY_AGAIN_LATER) {
                break;
            }
        }
        if (newest >= 0) {
            codec.releaseOutputBuffer(newest, true);
            renderedFrames++;
            if (!firstFrameShown) {
                firstFrameShown = true;
                listener.onFirstFrame();
            }
        }
    }

    private void reportFormat(MediaFormat f) {
        try {
            int w = f.getInteger(MediaFormat.KEY_WIDTH);
            int h = f.getInteger(MediaFormat.KEY_HEIGHT);
            if (f.containsKey("crop-left") && f.containsKey("crop-right")) {
                w = f.getInteger("crop-right") - f.getInteger("crop-left") + 1;
            }
            if (f.containsKey("crop-top") && f.containsKey("crop-bottom")) {
                h = f.getInteger("crop-bottom") - f.getInteger("crop-top") + 1;
            }
            if (w > 0 && h > 0) listener.onVideoSize(w, h);
        } catch (Exception ignored) { }
    }

    private void releaseCodec() {
        MediaCodec c = codec;
        codec = null;
        if (c == null) return;
        try { c.stop(); } catch (Exception ignored) { }
        try { c.release(); } catch (Exception ignored) { }
    }

    private static byte[] withStartCode(byte[] nal) {
        byte[] r = new byte[nal.length + 4];
        r[3] = 1;
        System.arraycopy(nal, 0, r, 4, nal.length);
        return r;
    }
}
