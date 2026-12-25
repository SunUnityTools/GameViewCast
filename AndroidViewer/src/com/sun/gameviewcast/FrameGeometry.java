package com.sun.gameviewcast;

/** Geometry shared by the image and the finger mapping, including center crop. */
final class FrameGeometry {
    float left, top, width, height;

    void set(int vw, int vh, int fw, int fh, boolean crop) {
        if (fw <= 0 || fh <= 0 || vw <= 0 || vh <= 0) { width = height = 0; return; }
        float sx = (float)vw / fw, sy = (float)vh / fh;
        float scale = crop ? Math.max(sx, sy) : Math.min(sx, sy);
        width = fw * scale;
        height = fh * scale;
        left = (vw - width) / 2f;
        top = (vh - height) / 2f;
    }

    boolean contains(float x, float y) {
        return width > 0 && height > 0 && x >= left && y >= top && x < left + width && y < top + height;
    }

    int x(float pixel) { return normalized((pixel - left) / width); }
    int y(float pixel) { return normalized((pixel - top) / height); }
    private static int normalized(float f) { return Math.min(10000, Math.max(0, Math.round(f * 10000f))); }
}
