package com.lanscreen.tv;

import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Process;

import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

final class AudioPlayer implements Runnable {
    private static final int MAX_BACKLOG_MS = 60;

    private final LinkedBlockingQueue<byte[]> queue = new LinkedBlockingQueue<byte[]>();
    private final AtomicInteger queuedBytes = new AtomicInteger();
    private volatile boolean running;
    private volatile boolean reconfigure;
    private volatile int wantRate, wantChannels;
    private volatile AudioTrack track;
    private int bytesPerSecond = 48000 * 4;
    private Thread thread;

    void start() {
        running = true;
        thread = new Thread(this, "audio-player");
        thread.start();
    }

    void stop() {
        running = false;
        AudioTrack t = track;
        if (t != null) {
            try { t.pause(); t.flush(); } catch (Exception ignored) { }
        }
        Thread th = thread;
        if (th != null) {
            th.interrupt();
            try { th.join(1000); } catch (InterruptedException ignored) { }
        }
    }

    void reset() {
        queue.clear();
        queuedBytes.set(0);
    }

    void configure(int sampleRate, int channels) {
        wantRate = sampleRate;
        wantChannels = channels;
        reset();
        reconfigure = true;
    }

    void submit(byte[] buf, int off, int len) {
        if (len <= 0) return;
        byte[] c = new byte[len];
        System.arraycopy(buf, off, c, 0, len);
        queue.offer(c);
        queuedBytes.addAndGet(len);
    }

    @Override public void run() {
        try { Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO); } catch (Exception ignored) { }
        try {
            while (running) {
                if (reconfigure) {
                    reconfigure = false;
                    createTrack(wantRate, wantChannels);
                }
                byte[] c = queue.poll(100, TimeUnit.MILLISECONDS);
                if (c == null) continue;
                queuedBytes.addAndGet(-c.length);
                int maxBacklog = bytesPerSecond * MAX_BACKLOG_MS / 1000;
                while (queuedBytes.get() > maxBacklog) {
                    byte[] drop = queue.poll();
                    if (drop == null) break;
                    queuedBytes.addAndGet(-drop.length);
                    c = drop;
                }
                AudioTrack t = track;
                if (t != null) t.write(c, 0, c.length);
            }
        } catch (InterruptedException ignored) {
        } finally {
            releaseTrack();
        }
    }

    @SuppressWarnings("deprecation")
    private void createTrack(int rate, int channels) {
        releaseTrack();
        if (rate < 8000 || rate > 192000) return;
        int mask = channels == 1 ? AudioFormat.CHANNEL_OUT_MONO : AudioFormat.CHANNEL_OUT_STEREO;
        int ch = channels == 1 ? 1 : 2;
        bytesPerSecond = rate * ch * 2;
        int minBuf = AudioTrack.getMinBufferSize(rate, mask, AudioFormat.ENCODING_PCM_16BIT);
        if (minBuf <= 0) minBuf = bytesPerSecond / 10;
        int size = Math.max(minBuf * 2, bytesPerSecond / 25);
        AudioTrack t;
        try {
            if (Build.VERSION.SDK_INT >= 26) {
                t = new AudioTrack.Builder()
                        .setAudioAttributes(new AudioAttributes.Builder()
                                .setUsage(AudioAttributes.USAGE_MEDIA)
                                .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                                .build())
                        .setAudioFormat(new AudioFormat.Builder()
                                .setSampleRate(rate)
                                .setChannelMask(mask)
                                .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                                .build())
                        .setBufferSizeInBytes(size)
                        .setTransferMode(AudioTrack.MODE_STREAM)
                        .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                        .build();
            } else {
                t = new AudioTrack(AudioManager.STREAM_MUSIC, rate, mask,
                        AudioFormat.ENCODING_PCM_16BIT, size, AudioTrack.MODE_STREAM);
            }
            t.play();
            track = t;
        } catch (Exception e) {
            android.util.Log.w("LanScreen", "AudioTrack failed", e);
            track = null;
        }
    }

    private void releaseTrack() {
        AudioTrack t = track;
        track = null;
        if (t == null) return;
        try { t.pause(); t.flush(); } catch (Exception ignored) { }
        try { t.release(); } catch (Exception ignored) { }
    }
}
