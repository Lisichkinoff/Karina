package ru.morror.monitor;

import android.app.Activity;
import android.content.ClipData;
import android.content.Context;
import android.content.Intent;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.net.Uri;
import android.os.Bundle;
import android.os.FileObserver;
import android.provider.DocumentsContract;
import android.view.View;
import android.view.WindowInsets;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.TextView;
import android.widget.Toast;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.LinkedHashSet;
import java.util.Set;

public final class KarinaActivity extends Activity {
    private static final int PICK_TO_SEND = 1;
    private static final int SAVE_RECEIVED = 2;
    private ListView inboxList;
    private TextView inboxStatus;
    private Button backToInbox;
    private File directory;
    private File pendingFile;
    private FileObserver watcher;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        if (state != null) {
            directory = restoredFile(state.getString("directory"));
            pendingFile = restoredFile(state.getString("pendingFile"));
        }

        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setBackground(new GradientDrawable(GradientDrawable.Orientation.TR_BL, new int[] {0xff423650, 0xff28253a, 0xff1d1e2b}));
        layout.setOnApplyWindowInsetsListener((view, insets) -> applyInsets(view, insets));

        LinearLayout brand = new LinearLayout(this);
        brand.setGravity(android.view.Gravity.CENTER_VERTICAL);
        ImageView mark = new ImageView(this);
        mark.setImageDrawable(getApplicationInfo().loadIcon(getPackageManager()));
        mark.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams markSize = new LinearLayout.LayoutParams(dp(46), dp(46));
        markSize.setMarginEnd(dp(12));
        brand.addView(mark, markSize);
        TextView title = label("Karina", 32, 0xfffaf3ff);
        title.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        brand.addView(title);
        layout.addView(brand);

        TextView hint = label(getString(R.string.connect_hint), 15, 0xffd5c1e1);
        hint.setPadding(0, dp(6), 0, dp(16));
        layout.addView(hint);
        Button send = new Button(this);
        send.setText(getString(R.string.send_files_to_pc));
        send.setAllCaps(false);
        send.setTextColor(0xff241a39);
        send.setMinHeight(dp(48));
        GradientDrawable sendSurface = new GradientDrawable(GradientDrawable.Orientation.TR_BL, new int[] {0xffe2d1ff, 0xffb99bfa});
        sendSurface.setCornerRadius(dp(14));
        send.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33241a39), sendSurface, null));
        send.setBackgroundTintList(null);
        send.setOnClickListener(v -> chooseFiles());
        layout.addView(send);
        Button qr = new Button(this);
        qr.setText(R.string.qr_exchange);
        qr.setAllCaps(false);
        qr.setBackgroundTintList(ColorStateList.valueOf(0xff473950));
        qr.setOnClickListener(v -> startActivity(new Intent(this, QrFileActivity.class)));
        layout.addView(qr);

        LinearLayout header = new LinearLayout(this);
        header.setGravity(android.view.Gravity.CENTER_VERTICAL);
        header.setPadding(0, dp(16), 0, 0);
        TextView inboxTitle = label(getString(R.string.pc_inbox), 21, 0xfffaf3ff);
        inboxTitle.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        header.addView(inboxTitle, new LinearLayout.LayoutParams(0, -2, 1));
        ColorStateList secondary = ColorStateList.valueOf(0xff473950);
        Button refresh = new Button(this);
        refresh.setText(getString(R.string.refresh));
        refresh.setAllCaps(false);
        refresh.setBackgroundTintList(secondary);
        refresh.setOnClickListener(v -> showInbox());
        header.addView(refresh);
        layout.addView(header);

        backToInbox = new Button(this);
        backToInbox.setText(getString(R.string.parent_folder));
        backToInbox.setAllCaps(false);
        backToInbox.setBackgroundTintList(secondary);
        backToInbox.setOnClickListener(v -> { directory = directory.getParentFile(); showInbox(); });
        layout.addView(backToInbox);
        inboxStatus = label("", 14, 0xffd5c1e1);
        inboxStatus.setPadding(0, dp(6), 0, dp(9));
        layout.addView(inboxStatus);
        inboxList = new ListView(this);
        inboxList.setDivider(new ColorDrawable(0xff50425d));
        inboxList.setDividerHeight(dp(1));
        layout.addView(inboxList, new LinearLayout.LayoutParams(-1, 0, 1));
        setContentView(layout);
    }

    private WindowInsets applyInsets(View view, WindowInsets insets) {
        int margin = dp(20);
        view.setPadding(margin + insets.getSystemWindowInsetLeft(), margin + insets.getSystemWindowInsetTop(),
                margin + insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
        return insets;
    }

    @Override protected void onResume() { super.onResume(); showInbox(); }
    @Override protected void onPause() { stopWatching(); super.onPause(); }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        if (directory != null) state.putString("directory", directory.getPath());
        if (pendingFile != null) state.putString("pendingFile", pendingFile.getPath());
    }

    private void chooseFiles() {
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*");
        pick.addCategory(Intent.CATEGORY_OPENABLE);
        pick.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
        startActivityForResult(pick, PICK_TO_SEND);
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (result != RESULT_OK || data == null) {
            if (request == SAVE_RECEIVED) pendingFile = null;
            return;
        }
        if (request == PICK_TO_SEND) sharePickedFiles(data);
        if (request == SAVE_RECEIVED && pendingFile != null && data.getData() != null) {
            saveFile(pendingFile, data.getData());
            pendingFile = null;
        }
    }

    private void sharePickedFiles(Intent result) {
        Set<Uri> uris = new LinkedHashSet<>();
        ClipData clips = result.getClipData();
        if (clips != null) for (int i = 0; i < clips.getItemCount(); i++) {
            Uri uri = clips.getItemAt(i).getUri();
            if (uri != null) uris.add(uri);
        }
        if (result.getData() != null) uris.add(result.getData());
        if (uris.isEmpty()) return;
        Intent share = new Intent(this, ShareActivity.class).setAction(Intent.ACTION_SEND_MULTIPLE).setType("*/*")
                .putParcelableArrayListExtra(Intent.EXTRA_STREAM, new ArrayList<>(uris))
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        share.setClipData(clips == null ? ClipData.newRawUri(getString(R.string.file), result.getData()) : clips);
        startActivity(share);
    }

    static File incomingRoot(Context context) {
        File[] media = context.getExternalMediaDirs();
        if (media == null || media.length == 0 || media[0] == null) return null;
        File root = new File(media[0], "KarinaInbox");
        return root.isDirectory() || root.mkdirs() || root.isDirectory() ? root : null;
    }

    private File inboxRoot() { return incomingRoot(this); }

    private File restoredFile(String path) {
        if (path == null) return null;
        File root = inboxRoot();
        if (root == null) return null;
        File file = new File(path);
        try {
            String canonical = file.getCanonicalPath();
            String base = root.getCanonicalPath();
            return canonical.equals(base) || canonical.startsWith(base + File.separator) ? file : null;
        } catch (IOException error) { return null; }
    }

    private void showInbox() {
        stopWatching();
        File root = inboxRoot();
        if (directory == null || !directory.isDirectory()) directory = root;
        File[] entries = directory == null ? null : directory.listFiles(file -> file.isDirectory() || !QrFileWire.isPartial(file.getName()));
        backToInbox.setVisibility(directory == null || directory.equals(root) ? View.GONE : View.VISIBLE);
        if (entries == null) {
            inboxList.setAdapter(null);
            inboxStatus.setText(getString(R.string.storage_unavailable));
            return;
        }
        Arrays.sort(entries, Comparator.comparing((File file) -> !file.isDirectory())
                .thenComparing(File::getName, String.CASE_INSENSITIVE_ORDER));
        String[] names = new String[entries.length];
        for (int i = 0; i < entries.length; i++) names[i] = entries[i].getName() + (entries[i].isDirectory() ? "/" : "");
        inboxList.setAdapter(new ArrayAdapter<>(this, android.R.layout.simple_list_item_1, names));
        inboxList.setOnItemClickListener((parent, view, position, id) -> {
            File chosen = entries[position];
            if (chosen.isDirectory()) { directory = chosen; showInbox(); }
            else chooseSaveLocation(chosen);
        });
        inboxStatus.setText(entries.length == 0 ? getString(R.string.inbox_empty) : getString(R.string.inbox_instructions));
        watcher = new FileObserver(directory.getPath(), FileObserver.MOVED_TO | FileObserver.MOVED_FROM | FileObserver.CREATE | FileObserver.DELETE) {
            @Override public void onEvent(int event, String path) {
                if (path != null && !QrFileWire.isPartial(path)) runOnUiThread(() -> { if (watcher == this) showInbox(); });
            }
        };
        watcher.startWatching();
    }


    private void stopWatching() {
        if (watcher == null) return;
        watcher.stopWatching();
        watcher = null;
    }

    private void chooseSaveLocation(File source) {
        pendingFile = source;
        String type = java.net.URLConnection.guessContentTypeFromName(source.getName());
        Intent destination = new Intent(Intent.ACTION_CREATE_DOCUMENT).setType(type == null ? "application/octet-stream" : type);
        destination.addCategory(Intent.CATEGORY_OPENABLE).putExtra(Intent.EXTRA_TITLE, source.getName());
        startActivityForResult(destination, SAVE_RECEIVED);
    }

    private void saveFile(File source, Uri destination) {
        new Thread(() -> {
            boolean saved = false;
            try (FileInputStream input = new FileInputStream(source);
                 OutputStream output = getContentResolver().openOutputStream(destination, "w")) {
                if (output == null) throw new IOException("Destination unavailable");
                byte[] buffer = new byte[65536];
                int bytes;
                while ((bytes = input.read(buffer)) != -1) output.write(buffer, 0, bytes);
                output.flush();
                saved = true;
            } catch (IOException | SecurityException error) {
                saved = false;
                android.util.Log.w("Karina", "Could not export incoming file", error);
                try { DocumentsContract.deleteDocument(getContentResolver(), destination); }
                catch (RuntimeException | IOException ignored) { }
            }
            final String message = saved ? getString(R.string.file_saved) : getString(R.string.file_save_failed);
            runOnUiThread(() -> Toast.makeText(this, message, Toast.LENGTH_LONG).show());
        }, "Karina Save").start();
    }

    private TextView label(String value, int size, int color) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setTextColor(color);
        return view;
    }

    private int dp(int value) { return Math.round(value * getResources().getDisplayMetrics().density); }
}
