package com.lanscreen.tv;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Enumeration;
import java.util.List;

import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;

final class LanClient {
    static final int DISCOVERY_PORT = 45679;
    static final int DEFAULT_TCP_PORT = 45678;
    static final int MAX_PACKET = 32 * 1024 * 1024;

    static final int T_VIDEO_CONFIG = 1;
    static final int T_VIDEO_FRAME = 2;
    static final int T_AUDIO_CONFIG = 3;
    static final int T_AUDIO_DATA = 4;
    static final int T_INFO = 5;
    static final int T_PING = 6;

    private static final byte[] HELLO = "LSC1".getBytes(Crypto.ASCII);

    static final List<InetAddress> extraTargets = new ArrayList<InetAddress>();

    interface Listener {
        void onVideoConfig(byte[] sps, byte[] pps);
        void onVideoFrame(byte[] buf, int off, int len, boolean keyFrame, long ptsMs);
        void onAudioConfig(int sampleRate, int channels);
        void onAudioData(byte[] buf, int off, int len);
        void onInfo(String text);
    }

    static final class AuthException extends IOException {
        final boolean rejectedByServer;
        AuthException(String msg, boolean rejectedByServer) { super(msg); this.rejectedByServer = rejectedByServer; }
    }

    static final class Found {
        final InetAddress address;
        final int port;
        final String name;
        Found(InetAddress a, int p, String n) { address = a; port = p; name = n; }
    }

    private final byte[] key;
    private volatile boolean shutdown;
    private volatile Socket socket;
    private volatile OutputStream out;

    volatile long bytesReceived;

    LanClient(byte[] key) { this.key = key; }

    void shutdown() {
        shutdown = true;
        closeSocket();
    }

    void closeSocket() {
        Socket s = socket;
        if (s != null) {
            try { s.close(); } catch (IOException ignored) { }
        }
    }

    void requestKeyframe() {
        OutputStream o = out;
        if (o == null) return;
        try {
            synchronized (o) { o.write(1); o.flush(); }
        } catch (IOException ignored) { }
    }

    Found discover(int timeoutMs) throws IOException {
        DatagramSocket ds = new DatagramSocket();
        try {
            ds.setBroadcast(true);
            byte[] nonce = Crypto.random(16);
            byte[] tag = Crypto.hmac(key, "disc-req", nonce);
            byte[] req = new byte[36];
            System.arraycopy("LSCQ".getBytes(Crypto.ASCII), 0, req, 0, 4);
            System.arraycopy(nonce, 0, req, 4, 16);
            System.arraycopy(tag, 0, req, 20, 16);

            List<InetAddress> targets = broadcastTargets();
            byte[] rbuf = new byte[512];
            long deadline = System.currentTimeMillis() + timeoutMs;
            long nextSend = 0;
            while (!shutdown) {
                long now = System.currentTimeMillis();
                if (now >= deadline) return null;
                if (now >= nextSend) {
                    for (InetAddress t : targets) {
                        try { ds.send(new DatagramPacket(req, req.length, t, DISCOVERY_PORT)); }
                        catch (IOException ignored) { }
                    }
                    nextSend = now + 400;
                }
                long wait = Math.min(deadline, nextSend) - now;
                ds.setSoTimeout((int) Math.max(1, wait));
                DatagramPacket p = new DatagramPacket(rbuf, rbuf.length);
                try {
                    ds.receive(p);
                } catch (SocketTimeoutException e) {
                    continue;
                }
                Found f = parseReply(p, nonce);
                if (f != null) return f;
            }
            return null;
        } finally {
            ds.close();
        }
    }

    private Found parseReply(DatagramPacket p, byte[] nonce) {
        byte[] d = p.getData();
        int len = p.getLength();
        if (len < 22 || d[0] != 'L' || d[1] != 'S' || d[2] != 'C' || d[3] != 'R') return null;
        byte[] portBytes = new byte[] { d[4], d[5] };
        byte[] expect = Crypto.hmac(key, "disc-resp", nonce, portBytes);
        if (!Crypto.constEq(d, 6, expect, 0, 16)) return null;
        int port = Crypto.u16(d, 4);
        String name = new String(d, 22, len - 22, Crypto.UTF8);
        return new Found(p.getAddress(), port, name);
    }

    private static List<InetAddress> broadcastTargets() {
        List<InetAddress> list = new ArrayList<InetAddress>();
        try {
            list.add(InetAddress.getByName("255.255.255.255"));
            Enumeration<NetworkInterface> it = NetworkInterface.getNetworkInterfaces();
            while (it != null && it.hasMoreElements()) {
                NetworkInterface ni = it.nextElement();
                try {
                    if (!ni.isUp() || ni.isLoopback()) continue;
                } catch (Exception e) {
                    continue;
                }
                for (InterfaceAddress ia : ni.getInterfaceAddresses()) {
                    InetAddress b = ia.getBroadcast();
                    if (b instanceof Inet4Address && !list.contains(b)) list.add(b);
                }
            }
        } catch (Exception ignored) { }
        list.addAll(extraTargets);
        return list;
    }

    void run(InetAddress addr, int port, Listener l, Runnable onAuthenticated) throws Exception {
        Socket s = new Socket();
        socket = s;
        try {
            if (shutdown) throw new IOException("stopped");
            s.setTcpNoDelay(true);
            s.setReceiveBufferSize(1 << 20);
            s.connect(new InetSocketAddress(addr, port), 3000);
            s.setSoTimeout(6000);
            DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 1 << 16));
            OutputStream o = s.getOutputStream();

            byte[] nc = Crypto.random(16);
            byte[] ns;
            byte[] hello = new byte[20];
            System.arraycopy(HELLO, 0, hello, 0, 4);
            System.arraycopy(nc, 0, hello, 4, 16);
            try {
                o.write(hello);
                o.flush();
                byte[] sh = new byte[20];
                in.readFully(sh);
                if (!Crypto.constEq(sh, 0, HELLO, 0, 4)) throw new AuthException("not a LanScreen server", false);
                ns = Arrays.copyOfRange(sh, 4, 20);
                o.write(Crypto.hmac(key, "client-auth", nc, ns));
                o.flush();
                byte[] hs = new byte[32];
                in.readFully(hs);
                if (!Crypto.constEq(hs, 0, Crypto.hmac(key, "server-auth", nc, ns), 0, 32)) {
                    throw new AuthException("server failed authentication", false);
                }
            } catch (EOFException e) {
                throw new AuthException("server rejected our key", true);
            }
            byte[] encKey = Crypto.hmac(key, "enc-key", nc, ns);
            byte[] macKey = Crypto.hmac(key, "mac-key", nc, ns);

            out = o;
            startHeartbeat(o);
            if (onAuthenticated != null) onAuthenticated.run();
            readLoop(in, encKey, macKey, l);
        } finally {
            out = null;
            try { s.close(); } catch (IOException ignored) { }
            if (socket == s) socket = null;
        }
    }

    private void startHeartbeat(final OutputStream o) {
        Thread t = new Thread(new Runnable() {
            @Override public void run() {
                try {
                    while (!shutdown && out == o) {
                        synchronized (o) { o.write(0); o.flush(); }
                        Thread.sleep(1000);
                    }
                } catch (Exception ignored) { }
            }
        }, "lan-heartbeat");
        t.setDaemon(true);
        t.start();
    }

    private void readLoop(DataInputStream in, byte[] encKey, byte[] macKey, Listener l) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/CTR/NoPadding");
        SecretKeySpec aesKey = new SecretKeySpec(encKey, "AES");
        Mac mac = Mac.getInstance("HmacSHA256");
        mac.init(new SecretKeySpec(macKey, "HmacSHA256"));

        byte[] hdr = new byte[12];
        byte[] iv = new byte[16];
        byte[] tag = new byte[16];
        byte[] buf = new byte[512 * 1024];
        long seq = 0;

        while (!shutdown) {
            int len = in.readInt();
            if (len <= 0 || len > MAX_PACKET) throw new IOException("bad packet length " + len);
            if (buf.length < len) buf = new byte[Math.max(len, Math.min(MAX_PACKET, buf.length * 2))];
            in.readFully(buf, 0, len);
            in.readFully(tag);

            Crypto.putLong(hdr, 0, seq);
            Crypto.putInt(hdr, 8, len);
            mac.update(hdr);
            mac.update(buf, 0, len);
            byte[] full = mac.doFinal();
            if (!Crypto.constEq(full, 0, tag, 0, 16)) throw new IOException("integrity check failed");

            Crypto.putLong(iv, 0, seq);
            cipher.init(Cipher.DECRYPT_MODE, aesKey, new IvParameterSpec(iv));
            int n = cipher.doFinal(buf, 0, len, buf, 0);
            seq++;
            bytesReceived += len + 20;
            dispatch(buf, n, l);
        }
        throw new IOException("stopped");
    }

    private static void dispatch(byte[] b, int n, Listener l) throws IOException {
        switch (b[0] & 0xFF) {
            case T_VIDEO_CONFIG: {
                int p = 1;
                if (n < p + 2) throw new IOException("bad video config");
                int sl = Crypto.u16(b, p); p += 2;
                if (n < p + sl + 2) throw new IOException("bad video config");
                byte[] sps = Arrays.copyOfRange(b, p, p + sl); p += sl;
                int pl = Crypto.u16(b, p); p += 2;
                if (n < p + pl) throw new IOException("bad video config");
                byte[] pps = Arrays.copyOfRange(b, p, p + pl);
                l.onVideoConfig(sps, pps);
                break;
            }
            case T_VIDEO_FRAME:
                if (n < 6) throw new IOException("bad video frame");
                l.onVideoFrame(b, 6, n - 6, (b[1] & 1) != 0, Crypto.u32(b, 2));
                break;
            case T_AUDIO_CONFIG:
                if (n < 6) throw new IOException("bad audio config");
                l.onAudioConfig((int) Crypto.u32(b, 1), b[5] & 0xFF);
                break;
            case T_AUDIO_DATA:
                l.onAudioData(b, 1, n - 1);
                break;
            case T_INFO:
                l.onInfo(new String(b, 1, n - 1, Crypto.UTF8));
                break;
            default:
                break;
        }
    }
}
