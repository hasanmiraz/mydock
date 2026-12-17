// MyDock: scans the pairing QR code shown in Customise → Wi-Fi on the computer.
// The back camera's frames are read with ZXing (QR only); the first mydock://join link found is handed back.

package com.mydock.panel;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.ImageFormat;
import android.graphics.Matrix;
import android.graphics.RectF;
import android.graphics.SurfaceTexture;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.camera2.params.StreamConfigurationMap;
import android.media.Image;
import android.media.ImageReader;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;
import android.util.Size;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.TextView;

import com.google.zxing.BarcodeFormat;
import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.Result;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import java.nio.ByteBuffer;
import java.util.Arrays;
import java.util.Collections;
import java.util.EnumMap;
import java.util.Map;

public class ScanActivity extends Activity {
    TextureView view;
    TextView hint;
    CameraDevice cam;
    CameraCaptureSession session;
    ImageReader reader;
    HandlerThread bgThread;
    Handler bg;
    Size size;
    volatile boolean done = false;
    long lastTry = 0;
    byte[] luma;
    final QRCodeReader qr = new QRCodeReader();
    final Map<DecodeHintType, Object> hints = new EnumMap<>(DecodeHintType.class);

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        hints.put(DecodeHintType.POSSIBLE_FORMATS, Collections.singletonList(BarcodeFormat.QR_CODE));
        hints.put(DecodeHintType.TRY_HARDER, Boolean.TRUE);
        getWindow().setDecorFitsSystemWindows(false);

        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        view = new TextureView(this);
        root.addView(view, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));

        hint = new TextView(this);
        hint.setText("Point the camera at the QR code in Customise → Wi‑Fi on the computer");
        hint.setTextColor(Color.WHITE);
        hint.setTextSize(15);
        hint.setShadowLayer(6, 0, 0, Color.BLACK);
        hint.setGravity(Gravity.CENTER);
        FrameLayout.LayoutParams hp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.TOP);
        hp.topMargin = 40;
        root.addView(hint, hp);

        Button cancel = new Button(this);
        cancel.setText("Cancel");
        cancel.setAllCaps(false);
        cancel.setOnClickListener(v -> { setResult(RESULT_CANCELED); finish(); });
        FrameLayout.LayoutParams cp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        cp.bottomMargin = 40;
        root.addView(cancel, cp);
        setContentView(root);

        view.setSurfaceTextureListener(new TextureView.SurfaceTextureListener() {
            public void onSurfaceTextureAvailable(SurfaceTexture s, int w, int h) { open(); }
            public void onSurfaceTextureSizeChanged(SurfaceTexture s, int w, int h) { fit(); }
            public boolean onSurfaceTextureDestroyed(SurfaceTexture s) { return true; }
            public void onSurfaceTextureUpdated(SurfaceTexture s) { }
        });
    }

    @Override
    protected void onResume() {
        super.onResume();
        WindowInsetsController c = getWindow().getInsetsController();
        if (c != null) { c.hide(WindowInsets.Type.systemBars()); c.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE); }
        bgThread = new HandlerThread("scan");
        bgThread.start();
        bg = new Handler(bgThread.getLooper());
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] { Manifest.permission.CAMERA }, 1);
        } else if (view.isAvailable()) open();
    }

    @Override
    public void onRequestPermissionsResult(int code, String[] p, int[] r) {
        if (r.length > 0 && r[0] == PackageManager.PERMISSION_GRANTED) { if (view.isAvailable()) open(); }
        else { hint.setText("MyDock needs the camera to scan the code. You can type the password instead."); }
    }

    @Override
    protected void onPause() {
        close();
        if (bgThread != null) { bgThread.quitSafely(); bgThread = null; bg = null; }
        super.onPause();
    }

    void open() {
        if (cam != null || bg == null || checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) return;
        try {
            CameraManager m = (CameraManager) getSystemService(CAMERA_SERVICE);
            String id = null;
            for (String c : m.getCameraIdList()) {
                Integer f = m.getCameraCharacteristics(c).get(CameraCharacteristics.LENS_FACING);
                if (f != null && f == CameraCharacteristics.LENS_FACING_BACK) { id = c; break; }
            }
            if (id == null && m.getCameraIdList().length > 0) id = m.getCameraIdList()[0];
            if (id == null) { hint.setText("No camera found"); return; }
            StreamConfigurationMap map = m.getCameraCharacteristics(id).get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
            size = pick(map.getOutputSizes(ImageFormat.YUV_420_888));
            reader = ImageReader.newInstance(size.getWidth(), size.getHeight(), ImageFormat.YUV_420_888, 2);
            reader.setOnImageAvailableListener(r -> {
                Image im = r.acquireLatestImage();
                if (im == null) return;
                try { if (!done) decode(im); } finally { im.close(); }
            }, bg);
            m.openCamera(id, new CameraDevice.StateCallback() {
                public void onOpened(CameraDevice d) { cam = d; start(); }
                public void onDisconnected(CameraDevice d) { d.close(); cam = null; }
                public void onError(CameraDevice d, int e) { d.close(); cam = null; runOnUiThread(() -> hint.setText("The camera could not be opened")); }
            }, bg);
        } catch (Exception e) {
            hint.setText("The camera could not be opened");
        }
    }

    // about 1280×720: plenty for a QR code on a laptop screen, light on the phone
    static Size pick(Size[] all) {
        Size best = all[0];
        long want = 1280L * 720;
        for (Size s : all) if (Math.abs((long) s.getWidth() * s.getHeight() - want) < Math.abs((long) best.getWidth() * best.getHeight() - want)) best = s;
        return best;
    }

    void start() {
        try {
            SurfaceTexture t = view.getSurfaceTexture();
            if (t == null || cam == null) return;
            t.setDefaultBufferSize(size.getWidth(), size.getHeight());
            Surface preview = new Surface(t);
            runOnUiThread(this::fit);
            CaptureRequest.Builder req = cam.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
            req.addTarget(preview);
            req.addTarget(reader.getSurface());
            req.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE);
            cam.createCaptureSession(Arrays.asList(preview, reader.getSurface()), new CameraCaptureSession.StateCallback() {
                public void onConfigured(CameraCaptureSession s) {
                    if (cam == null) return;
                    session = s;
                    try { s.setRepeatingRequest(req.build(), null, bg); } catch (Exception e) { }
                }
                public void onConfigureFailed(CameraCaptureSession s) { runOnUiThread(() -> hint.setText("The camera could not start")); }
            }, bg);
        } catch (Exception e) { }
    }

    /** Turns the camera picture upright and fills the screen with it (as Android's own camera samples do). */
    void fit() {
        if (size == null || view.getWidth() == 0) return;
        int rot = getDisplay() == null ? Surface.ROTATION_0 : getDisplay().getRotation();
        int vw = view.getWidth(), vh = view.getHeight();
        Matrix mx = new Matrix();
        RectF vr = new RectF(0, 0, vw, vh);
        RectF br = new RectF(0, 0, size.getHeight(), size.getWidth());
        float cx = vr.centerX(), cy = vr.centerY();
        if (rot == Surface.ROTATION_90 || rot == Surface.ROTATION_270) {
            br.offset(cx - br.centerX(), cy - br.centerY());
            mx.setRectToRect(vr, br, Matrix.ScaleToFit.FILL);
            float s = Math.max((float) vh / size.getHeight(), (float) vw / size.getWidth());
            mx.postScale(s, s, cx, cy);
            mx.postRotate(90 * (rot - 2), cx, cy);
        } else if (rot == Surface.ROTATION_180) {
            mx.postRotate(180, cx, cy);
        }
        view.setTransform(mx);
    }

    void decode(Image im) {
        long now = SystemClock.uptimeMillis();
        if (now - lastTry < 120) return; // a few tries a second is plenty
        lastTry = now;
        int w = im.getWidth(), h = im.getHeight();
        Image.Plane y = im.getPlanes()[0];
        ByteBuffer buf = y.getBuffer();
        int stride = y.getRowStride();
        if (luma == null || luma.length != w * h) luma = new byte[w * h];
        for (int r = 0; r < h; r++) {
            buf.position(r * stride);
            buf.get(luma, r * w, w);
        }
        try {
            Result res = qr.decode(new BinaryBitmap(new HybridBinarizer(new PlanarYUVLuminanceSource(luma, w, h, 0, 0, w, h, false))), hints);
            String text = res.getText();
            if (text != null && text.startsWith("mydock://join?")) {
                done = true;
                runOnUiThread(() -> { setResult(RESULT_OK, new Intent().setData(Uri.parse(text))); finish(); });
            } else if (text != null) {
                runOnUiThread(() -> hint.setText("That QR code is not from MyDock"));
            }
        } catch (Exception e) {
            // no code in this picture
        } finally {
            qr.reset();
        }
    }

    void close() {
        try { if (session != null) session.close(); } catch (Exception e) { }
        session = null;
        if (cam != null) { cam.close(); cam = null; }
        if (reader != null) { reader.close(); reader = null; }
    }
}
