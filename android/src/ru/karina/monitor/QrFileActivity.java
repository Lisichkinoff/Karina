package ru.morror.monitor;

import android.Manifest;
import android.app.Activity;
import android.content.ClipData;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.ImageFormat;
import android.hardware.Camera;
import android.net.Uri;
import android.os.Bundle;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;
import com.google.zxing.PlanarYUVLuminanceSource;
import java.io.IOException;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

@SuppressWarnings("deprecation")
public final class QrFileActivity extends Activity implements SurfaceHolder.Callback {
    private static final int CAMERA_PERMISSION = 1, PICK_FILES = 2, PICK_FOLDER = 3;
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final Set<Uri> shared = new LinkedHashSet<>();
    private Camera camera;
    private SurfaceView preview;
    private TextView status;
    private LinearLayout actions;
    private Button filesButton, folderButton, cancelButton;
    private QrFileSession session;
    private boolean resumed, destroyed, preparing;
    private int generation;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        collectFiles(getIntent(), shared);
        int margin = (int) (18 * getResources().getDisplayMetrics().density);
        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setBackgroundColor(0xff28253a);
        layout.setOnApplyWindowInsetsListener((view, insets) -> {
            view.setPadding(margin + insets.getSystemWindowInsetLeft(), margin + insets.getSystemWindowInsetTop(),
                    margin + insets.getSystemWindowInsetRight(), margin + insets.getSystemWindowInsetBottom());
            return insets;
        });
        TextView title = new TextView(this);
        title.setText(R.string.qr_exchange);
        title.setTextSize(25);
        title.setTextColor(0xfffaf3ff);
        layout.addView(title);
        status = new TextView(this);
        status.setTextColor(0xffe2d4ed);
        status.setTextSize(16);
        status.setPadding(0, margin / 2, 0, margin);
        layout.addView(status);
        preview = new SurfaceView(this);
        preview.getHolder().addCallback(this);
        layout.addView(preview, new LinearLayout.LayoutParams(-1, 0, 1));
        actions = new LinearLayout(this);
        actions.setOrientation(LinearLayout.VERTICAL);
        filesButton = addButton(actions, R.string.qr_choose_files, () -> {
            if (shared.isEmpty()) chooseFiles();
            else prepare(new LinkedHashSet<>(shared), null);
        });
        folderButton = addButton(actions, R.string.qr_choose_folder,
                () -> startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), PICK_FOLDER));
        cancelButton = addButton(actions, R.string.qr_cancel_batch, () -> {
            if (session != null) session.cancelBatch();
            updateButtons();
        });
        addButton(actions, R.string.pc_inbox, () -> startActivity(new Intent(this, KarinaActivity.class)));
        addButton(actions, R.string.qr_scan_again, this::showScanner);
        layout.addView(actions);
        addButton(layout, R.string.close, this::finish);
        setContentView(layout);
        showScanner();
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(new String[] { Manifest.permission.CAMERA }, CAMERA_PERMISSION);
    }

    private Button addButton(LinearLayout layout, int label, Runnable action) {
        Button button = new Button(this);
        button.setText(label);
        button.setAllCaps(false);
        button.setOnClickListener(v -> action.run());
        layout.addView(button);
        return button;
    }

    private static void collectFiles(Intent intent, Set<Uri> files) {
        ClipData clips = intent.getClipData();
        if (clips != null) for (int i = 0; i < clips.getItemCount(); i++) add(files, clips.getItemAt(i).getUri());
        add(files, intent.getData());
    }

    private static void add(Set<Uri> files, Uri uri) {
        if (uri != null && "content".equals(uri.getScheme())) files.add(uri);
    }

    private void showScanner() {
        generation++;
        if (session != null) session.close();
        session = null;
        preparing = false;
        status.setText(R.string.qr_scan_instructions);
        actions.setVisibility(View.GONE);
        preview.setVisibility(View.VISIBLE);
        startCamera();
    }

    @Override protected void onResume() { super.onResume(); resumed = true; startCamera(); }
    @Override protected void onPause() { resumed = false; stopCamera(); super.onPause(); }
    @Override protected void onDestroy() {
        destroyed = true;
        worker.shutdownNow();
        if (session != null) session.close();
        super.onDestroy();
    }

    @Override public void onRequestPermissionsResult(int code, String[] permissions, int[] result) {
        super.onRequestPermissionsResult(code, permissions, result);
        if (code != CAMERA_PERMISSION) return;
        if (result.length != 0 && result[0] == PackageManager.PERMISSION_GRANTED) startCamera();
        else status.setText(R.string.qr_camera_permission);
    }

    @Override public void surfaceCreated(SurfaceHolder holder) { startCamera(); }
    @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) { startCamera(); }
    @Override public void surfaceDestroyed(SurfaceHolder holder) { stopCamera(); }

    private void startCamera() {
        if (!resumed || camera != null || session != null || preview.getVisibility() != View.VISIBLE ||
                !preview.getHolder().getSurface().isValid() || checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) return;
        try {
            int index = 0;
            Camera.CameraInfo info = new Camera.CameraInfo();
            for (; index < Camera.getNumberOfCameras(); index++) {
                Camera.getCameraInfo(index, info);
                if (info.facing == Camera.CameraInfo.CAMERA_FACING_BACK) break;
            }
            if (index == Camera.getNumberOfCameras()) throw new IOException("No rear camera");
            camera = Camera.open(index);
            Camera.Parameters parameters = camera.getParameters();
            parameters.setPreviewFormat(ImageFormat.NV21);
            Camera.Size size = parameters.getPreviewSize();
            for (Camera.Size choice : parameters.getSupportedPreviewSizes()) {
                if (Math.abs(choice.width - 1280) < Math.abs(size.width - 1280)) size = choice;
            }
            parameters.setPreviewSize(size.width, size.height);
            if (parameters.getSupportedFocusModes().contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE))
                parameters.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE);
            camera.setParameters(parameters);
            int rotation = getWindowManager().getDefaultDisplay().getRotation();
            int degrees = rotation == Surface.ROTATION_90 ? 90 : rotation == Surface.ROTATION_180 ? 180 : rotation == Surface.ROTATION_270 ? 270 : 0;
            camera.setDisplayOrientation((info.orientation - degrees + 360) % 360);
            camera.setPreviewDisplay(preview.getHolder());
            final int width = size.width, height = size.height;
            camera.setPreviewCallbackWithBuffer((data, source) -> {
                if (data == null || camera != source || destroyed) return;
                worker.execute(() -> decode(data, source, width, height));
            });
            camera.addCallbackBuffer(new byte[width * height * 3 / 2]);
            camera.startPreview();
        } catch (IOException | RuntimeException error) {
            stopCamera();
            status.setText(R.string.qr_camera_unavailable);
        }
    }

    private void decode(byte[] data, Camera source, int width, int height) {
        QrFileCode result = null;
        try {
            PlanarYUVLuminanceSource image = new PlanarYUVLuminanceSource(data, width, height, 0, 0, width, height, false);
            result = QrFileCode.decode(image);
        } catch (Exception ignored) { }
        QrFileCode scanned = result;
        runOnUiThread(() -> {
            if (camera != source || destroyed) return;
            if (scanned == null) { source.addCallbackBuffer(data); return; }
            stopCamera();
            preview.setVisibility(View.GONE);
            actions.setVisibility(View.VISIBLE);
            status.setText(R.string.qr_connecting);
            int current = ++generation;
            session = new QrFileSession(this, scanned, message -> runOnUiThread(() -> {
                if (destroyed || generation != current) return;
                status.setText(message);
                updateButtons();
            }));
            updateButtons();
            session.start();
        });
    }

    private void stopCamera() {
        Camera previous = camera;
        camera = null;
        if (previous != null) {
            previous.setPreviewCallbackWithBuffer(null);
            previous.release();
        }
    }

    private void updateButtons() {
        boolean enabled = session != null && session.canQueue() && !preparing;
        filesButton.setText(shared.isEmpty() ? getString(R.string.qr_choose_files) : getString(R.string.qr_send_selection, shared.size()));
        filesButton.setEnabled(enabled);
        folderButton.setEnabled(enabled);
        cancelButton.setVisibility(session != null && session.hasBatch() ? View.VISIBLE : View.GONE);
    }

    private void chooseFiles() {
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*");
        pick.addCategory(Intent.CATEGORY_OPENABLE);
        pick.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
        startActivityForResult(pick, PICK_FILES);
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (result != RESULT_OK || data == null || session == null) return;
        if (request == PICK_FOLDER && data.getData() != null) prepare(null, data.getData());
        if (request == PICK_FILES) {
            Set<Uri> files = new LinkedHashSet<>();
            collectFiles(data, files);
            if (!files.isEmpty()) prepare(files, null);
        }
    }

    private void prepare(Set<Uri> uris, Uri tree) {
        if (session == null || !session.canQueue() || preparing) return;
        preparing = true;
        QrFileSession current = session;
        updateButtons();
        status.setText(R.string.preparing_files);
        worker.execute(() -> {
            List<QrFileDocuments.Item> items;
            try {
                items = tree == null ? QrFileDocuments.files(getContentResolver(), uris) : QrFileDocuments.tree(getContentResolver(), tree);
            } catch (QrFileWire.Rejected error) {
                runOnUiThread(() -> {
                    if (destroyed || session != current) return;
                    preparing = false;
                    status.setText(getString(R.string.qr_path_invalid, error.getMessage()));
                    updateButtons();
                });
                return;
            } catch (Exception error) {
                android.util.Log.w("Karina", "Could not prepare QR transfer", error);
                items = new ArrayList<>();
            }
            List<QrFileDocuments.Item> ready = items;
            runOnUiThread(() -> {
                if (destroyed || session != current) return;
                preparing = false;
                if (current.queue(ready)) {
                    shared.clear();
                    status.setText(R.string.qr_queued);
                } else status.setText(R.string.qr_prepare_failed);
                updateButtons();
            });
        });
    }
}
