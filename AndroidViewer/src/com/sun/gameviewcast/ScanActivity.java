package com.sun.gameviewcast;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Canvas;
import android.graphics.ImageFormat;
import android.graphics.Matrix;
import android.graphics.Paint;
import android.graphics.SurfaceTexture;
import android.graphics.drawable.GradientDrawable;
import android.hardware.Camera;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.view.Gravity;
import android.view.TextureView;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.Toast;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import java.io.IOException;
import java.util.Collections;
import java.util.List;

/** A local, one-shot scanner. Only the caller decides whether the text is a valid cast link. */
@SuppressWarnings("deprecation")
public final class ScanActivity extends Activity implements TextureView.SurfaceTextureListener {
    private static final int REQUEST_CAMERA = 31;
    private static final int MINT = 0xff67e4c1;
    private final HandlerThread thread = new HandlerThread("Cast QR");
    private Handler worker;
    private TextureView preview;
    private boolean resumed;
    private volatile Object session;
    private Camera camera; // Only accessed on the camera thread.

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_FULLSCREEN
                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY);
        thread.start();
        worker = new Handler(thread.getLooper());
        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(0xff101718);
        preview = new TextureView(this);
        preview.setSurfaceTextureListener(this);
        root.addView(preview);
        root.addView(new Finder());

        Button cancel = new Button(this);
        cancel.setText("取消");
        cancel.setTextSize(16);
        cancel.setTextColor(0xffffffff);
        GradientDrawable bg = new GradientDrawable();
        bg.setColor(0xc0253133);
        bg.setCornerRadius(dp(26));
        bg.setStroke(dp(1), 0x44ffffff);
        cancel.setBackground(bg);
        cancel.setOnClickListener(v -> finish());
        FrameLayout.LayoutParams lp = new FrameLayout.LayoutParams(dp(112), dp(48),
                Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        lp.bottomMargin = dp(42);
        root.addView(cancel, lp);
        setContentView(root);

        if (!permitted()) requestPermissions(new String[]{Manifest.permission.CAMERA}, REQUEST_CAMERA);
    }

    private boolean permitted() {
        return checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED;
    }

    @Override public void onRequestPermissionsResult(int code, String[] names, int[] grants) {
        super.onRequestPermissionsResult(code, names, grants);
        if (code != REQUEST_CAMERA) return;
        if (permitted()) start();
        else fail("扫码需要相机权限，也可以手动输入投屏地址");
    }

    @Override protected void onResume() {
        super.onResume();
        resumed = true;
        start();
    }

    @Override protected void onPause() {
        resumed = false;
        stop();
        super.onPause();
    }

    @Override protected void onDestroy() {
        thread.quitSafely();
        super.onDestroy();
    }

    @Override public void onSurfaceTextureAvailable(SurfaceTexture surface, int w, int h) { start(); }
    @Override public void onSurfaceTextureUpdated(SurfaceTexture surface) { }
    @Override public void onSurfaceTextureSizeChanged(SurfaceTexture surface, int w, int h) {
        stop();
        start();
    }
    @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture surface) {
        stop();
        // Release only after the preview stops using this texture.
        return !worker.post(surface::release);
    }

    private void start() {
        if (!resumed || session != null || isFinishing() || !permitted() || !preview.isAvailable()) return;
        int width = preview.getWidth(), height = preview.getHeight();
        if (width == 0 || height == 0) return;
        SurfaceTexture texture = preview.getSurfaceTexture();
        int degrees = getWindowManager().getDefaultDisplay().getRotation() * 90;
        Object key = new Object();
        session = key;
        worker.post(() -> {
            if (session != key) return;
            try {
                Camera.CameraInfo info = new Camera.CameraInfo();
                int id = 0, total = Camera.getNumberOfCameras();
                for (int i = 0; i < total; i++) {
                    Camera.getCameraInfo(i, info);
                    if (info.facing == Camera.CameraInfo.CAMERA_FACING_BACK) { id = i; break; }
                }
                Camera.getCameraInfo(id, info);
                camera = Camera.open(id);
                camera.setErrorCallback((err, cam) -> cameraError(key));
                int rotation = info.facing == Camera.CameraInfo.CAMERA_FACING_FRONT
                        ? (360 - (info.orientation + degrees) % 360) % 360
                        : (info.orientation + 360 - degrees) % 360;
                camera.setDisplayOrientation(rotation);
                Camera.Parameters p = camera.getParameters();
                Camera.Size size = nearestSize(p.getSupportedPreviewSizes());
                p.setPreviewSize(size.width, size.height);
                p.setPreviewFormat(ImageFormat.NV21);
                List<String> focus = p.getSupportedFocusModes();
                if (focus.contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE))
                    p.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE);
                else if (focus.contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO))
                    p.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO);
                camera.setParameters(p);
                camera.setPreviewTexture(texture);

                // Center crop the rotated sensor image without stretching the square code.
                int pw = rotation % 180 == 0 ? size.width : size.height;
                int ph = rotation % 180 == 0 ? size.height : size.width;
                float scale = Math.max((float) width / pw, (float) height / ph);
                Matrix transform = new Matrix();
                transform.setScale(scale * pw / width, scale * ph / height, width / 2f, height / 2f);
                runOnUiThread(() -> { if (session == key) preview.setTransform(transform); });
                camera.startPreview();
                if (Camera.Parameters.FOCUS_MODE_AUTO.equals(p.getFocusMode())) focusOnce(key);
                int region = (int) (Math.min(width, height) * 0.94f / scale);
                scan(key, size.width, size.height, region);
            } catch (IOException | RuntimeException e) {
                cameraError(key);
            }
        });
    }

    private static Camera.Size nearestSize(List<Camera.Size> sizes) {
        Camera.Size best = sizes.get(0);
        for (Camera.Size size : sizes) {
            if (Math.abs(size.width - 1280) < Math.abs(best.width - 1280)) best = size;
        }
        return best;
    }

    private void focusOnce(Object key) {
        if (session != key || camera == null) return;
        try {
            camera.autoFocus((ok, cam) -> worker.postDelayed(() -> focusOnce(key), 1800));
        } catch (RuntimeException ignored) { /* Fixed focus cameras may reject this. */ }
    }

    private void scan(Object key, int width, int height, int region) {
        if (session != key || camera == null) return;
        try {
            camera.setOneShotPreviewCallback((data, cam) -> {
                if (session != key) return;
                String value = decode(data, width, height, region);
                if (value == null) {
                    worker.postDelayed(() -> scan(key, width, height, region), 75);
                    return;
                }
                runOnUiThread(() -> {
                    if (session != key || isFinishing()) return;
                    setResult(RESULT_OK, new Intent().putExtra("url", value));
                    finish();
                });
            });
        } catch (RuntimeException e) {
            cameraError(key);
        }
    }

    // ZXing handles quarter-turns, so read the central Y plane directly from NV21.
    static String decode(byte[] data, int width, int height, int side) {
        if (data == null || data.length < width * height || side < 32) return null;
        try {
            PlanarYUVLuminanceSource source = new PlanarYUVLuminanceSource(data, width, height,
                    (width - side) / 2, (height - side) / 2, side, side, false);
            BinaryBitmap image = new BinaryBitmap(new HybridBinarizer(source));
            QRCodeReader reader = new QRCodeReader();
            try {
                return reader.decode(image).getText();
            } catch (ReaderException miss) {
                // A straight-on scan of a bright display may have a clean, isolated symbol.
                return reader.decode(image, Collections.singletonMap(DecodeHintType.PURE_BARCODE, true)).getText();
            }
        } catch (ReaderException | RuntimeException ignored) {
            return null;
        }
    }

    private void cameraError(Object key) {
        runOnUiThread(() -> {
            if (session == key) fail("相机暂时不可用，请检查权限或关闭其他相机应用");
        });
    }

    private void fail(String message) {
        Toast.makeText(this, message, Toast.LENGTH_LONG).show();
        finish();
    }

    private void stop() {
        session = null;
        worker.post(() -> {
            if (camera == null) return;
            try { camera.stopPreview(); } catch (RuntimeException ignored) { }
            try { camera.release(); } catch (RuntimeException ignored) { }
            camera = null;
        });
    }

    private int dp(int size) {
        return Math.round(size * getResources().getDisplayMetrics().density);
    }

    private final class Finder extends View {
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        Finder() { super(ScanActivity.this); }

        @Override protected void onDraw(Canvas c) {
            float w = getWidth(), h = getHeight();
            float side = Math.min(w * 0.73f, Math.max(dp(96), h - dp(240)));
            float x = (w - side) / 2, y = (h - side - dp(40)) / 2;
            paint.setColor(0x99040a0b);
            c.drawRect(0, 0, w, y, paint);
            c.drawRect(0, y + side, w, h, paint);
            c.drawRect(0, y, x, y + side, paint);
            c.drawRect(x + side, y, w, y + side, paint);
            paint.setColor(MINT);
            paint.setStrokeWidth(dp(4));
            paint.setStrokeCap(Paint.Cap.ROUND);
            c.save();
            for (int i = 0; i < 4; i++) {
                c.drawLine(x, y, x + dp(25), y, paint);
                c.drawLine(x, y, x, y + dp(25), paint);
                c.rotate(90, w / 2, y + side / 2);
            }
            c.restore();
            paint.setColor(0xffffffff);
            paint.setTextAlign(Paint.Align.CENTER);
            paint.setTextSize(dp(16));
            paint.setShadowLayer(dp(3), 0, dp(1), 0x99000000);
            c.drawText("扫描 Unity 绑定码或临时投屏码", w / 2, y - dp(32), paint);
            paint.clearShadowLayer();
        }
    }
}
