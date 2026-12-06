package com.lanscreen.tv;

final class SpsParser {
    private SpsParser() {}

    static int[] parse(byte[] nal) {
        try {
            Bits br = new Bits(unescape(nal, 1));
            int profile = br.u(8);
            br.u(8);
            br.u(8);
            br.ue();
            int chroma = 1;
            boolean separatePlanes = false;
            if (profile == 100 || profile == 110 || profile == 122 || profile == 244 || profile == 44
                    || profile == 83 || profile == 86 || profile == 118 || profile == 128
                    || profile == 138 || profile == 139 || profile == 134 || profile == 135) {
                chroma = br.ue();
                if (chroma == 3) separatePlanes = br.u(1) == 1;
                br.ue();
                br.ue();
                br.u(1);
                if (br.u(1) == 1) {
                    int lists = chroma != 3 ? 8 : 12;
                    for (int i = 0; i < lists; i++) {
                        if (br.u(1) == 1) skipScalingList(br, i < 6 ? 16 : 64);
                    }
                }
            }
            br.ue();
            int pocType = br.ue();
            if (pocType == 0) {
                br.ue();
            } else if (pocType == 1) {
                br.u(1);
                br.se();
                br.se();
                int n = br.ue();
                for (int i = 0; i < n; i++) br.se();
            }
            br.ue();
            br.u(1);
            int widthMbs = br.ue() + 1;
            int heightMapUnits = br.ue() + 1;
            int frameMbsOnly = br.u(1);
            if (frameMbsOnly == 0) br.u(1);
            br.u(1);
            int w = widthMbs * 16;
            int h = (2 - frameMbsOnly) * heightMapUnits * 16;
            if (br.u(1) == 1) {
                int l = br.ue(), r = br.ue(), t = br.ue(), b = br.ue();
                int arrayType = separatePlanes ? 0 : chroma;
                int cropX, cropY;
                if (arrayType == 0) {
                    cropX = 1;
                    cropY = 2 - frameMbsOnly;
                } else {
                    int subW = (arrayType == 1 || arrayType == 2) ? 2 : 1;
                    int subH = arrayType == 1 ? 2 : 1;
                    cropX = subW;
                    cropY = subH * (2 - frameMbsOnly);
                }
                w -= (l + r) * cropX;
                h -= (t + b) * cropY;
            }
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384) return null;
            return new int[] { w, h };
        } catch (RuntimeException e) {
            return null;
        }
    }

    private static void skipScalingList(Bits br, int size) {
        int last = 8, next = 8;
        for (int j = 0; j < size; j++) {
            if (next != 0) next = (last + br.se() + 256) % 256;
            last = next == 0 ? last : next;
        }
    }

    private static byte[] unescape(byte[] in, int start) {
        byte[] out = new byte[in.length];
        int o = 0, zeros = 0;
        for (int i = start; i < in.length; i++) {
            int b = in[i] & 0xFF;
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            out[o++] = (byte) b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        byte[] r = new byte[o];
        System.arraycopy(out, 0, r, 0, o);
        return r;
    }

    private static final class Bits {
        private final byte[] d;
        private int pos;
        Bits(byte[] d) { this.d = d; }

        int u(int n) {
            int v = 0;
            for (int i = 0; i < n; i++) {
                if (pos >= d.length * 8) throw new IllegalStateException("SPS too short");
                v = (v << 1) | ((d[pos >> 3] >> (7 - (pos & 7))) & 1);
                pos++;
            }
            return v;
        }

        int ue() {
            int zeros = 0;
            while (u(1) == 0) {
                if (++zeros > 31) throw new IllegalStateException("bad exp-golomb");
            }
            return zeros == 0 ? 0 : ((1 << zeros) - 1 + u(zeros));
        }

        int se() {
            int k = ue();
            return (k & 1) != 0 ? (k + 1) / 2 : -(k / 2);
        }
    }
}
