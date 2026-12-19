package ru.morror.monitor;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Parcelable;
import android.util.Log;
import android.widget.Toast;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.Set;

public final class ShareActivity extends Activity {
    private static final int MAX_FILES = 100;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        Set<Uri> files;
        try {
            files = sharedFiles(getIntent());
        } catch (RuntimeException error) {
            files = new LinkedHashSet<>();
        }
        if (files.isEmpty() || files.size() > MAX_FILES) {
            showResult(files.isEmpty() ? getString(R.string.share_instructions)
                    : getString(R.string.share_limit));
            return;
        }
        final Set<Uri> selection = files;
        new AlertDialog.Builder(this).setTitle(getString(R.string.share_title))
                .setMessage(selection.size() == 1 ? getString(R.string.share_confirm_single)
                        : getString(R.string.share_confirm_multiple, selection.size()))
                .setNegativeButton(getString(R.string.cancel), (dialog, button) -> finish())
                .setNeutralButton(getString(R.string.send_by_qr), (dialog, button) -> sendByQr(selection))
                .setPositiveButton(getString(R.string.send), (dialog, button) -> queue(selection))
                .setOnCancelListener(dialog -> finish()).show();
    }

    private void sendByQr(Set<Uri> files) {
        ClipData clips = null;
        for (Uri file : files) {
            if (clips == null) clips = ClipData.newRawUri(getString(R.string.file), file);
            else clips.addItem(new ClipData.Item(file));
        }
        Intent send = new Intent(this, QrFileActivity.class).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        send.setClipData(clips);
        startActivity(send);
        finish();
    }

    private void queue(Set<Uri> files) {
        AlertDialog loading = new AlertDialog.Builder(this).setTitle(getString(R.string.preparing_files))
                .setMessage(getString(R.string.reading_files)).setCancelable(false).show();
        new Thread(() -> {
            String failure = null;
            try {
                ShareInbox.enqueue(getApplicationContext(), files);
            } catch (Exception error) {
                Log.w("Karina", "Could not queue Android share", error);
                failure = getString(R.string.prepare_failed);
            }
            final String result = failure;
            runOnUiThread(() -> {
                if (isFinishing() || isDestroyed()) return;
                loading.dismiss();
                if (result != null) showResult(result);
                else {
                    Toast.makeText(this, getString(R.string.queued), Toast.LENGTH_LONG).show();
                    finish();
                }
            });
        }, "Karina Share").start();
    }

    private void showResult(String message) {
        new AlertDialog.Builder(this).setTitle("Karina").setMessage(message)
                .setPositiveButton(getString(R.string.close), (dialog, button) -> finish())
                .setOnCancelListener(dialog -> finish()).show();
    }

    private static Set<Uri> sharedFiles(Intent intent) {
        Set<Uri> files = new LinkedHashSet<>();
        if (Intent.ACTION_SEND.equals(intent.getAction())) {
            addUri(files, intent.getParcelableExtra(Intent.EXTRA_STREAM));
        } else if (Intent.ACTION_SEND_MULTIPLE.equals(intent.getAction())) {
            ArrayList<Parcelable> items = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
            if (items != null) for (Parcelable item : items) addUri(files, item);
        } else return files;
        ClipData clips = intent.getClipData();
        if (clips != null) for (int i = 0; i < clips.getItemCount(); i++) addUri(files, clips.getItemAt(i).getUri());
        return files;
    }

    private static void addUri(Set<Uri> files, Parcelable item) {
        if (!(item instanceof Uri)) return;
        Uri uri = (Uri) item;
        if ("content".equals(uri.getScheme()) && !ShareInbox.AUTHORITY.equals(uri.getAuthority())) files.add(uri);
    }
}
