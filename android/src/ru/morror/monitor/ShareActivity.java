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
            showResult(files.isEmpty() ? "Выберите фото или файл в другом приложении и нажмите «Поделиться → Karina»."
                    : "За один раз можно отправить до 100 файлов.");
            return;
        }
        final Set<Uri> selection = files;
        new AlertDialog.Builder(this).setTitle("Отправить на ПК")
                .setMessage(selection.size() == 1 ? "Файл будет отправлен в Karina при подключении по USB или Wi-Fi."
                        : "Выбрано файлов: " + selection.size() + ". Они будут отправлены при подключении к Karina по USB или Wi-Fi.")
                .setNegativeButton("Отмена", (dialog, button) -> finish())
                .setPositiveButton("Отправить", (dialog, button) -> queue(selection))
                .setOnCancelListener(dialog -> finish()).show();
    }

    private void queue(Set<Uri> files) {
        AlertDialog loading = new AlertDialog.Builder(this).setTitle("Подготовка файлов")
                .setMessage("Читаем файлы для отправки…").setCancelable(false).show();
        new Thread(() -> {
            String failure = null;
            try {
                ShareInbox.enqueue(getApplicationContext(), files);
            } catch (Exception error) {
                Log.w("Karina", "Could not queue Android share", error);
                failure = "Не удалось подготовить файлы. Проверьте, что они открываются и на устройстве есть свободное место.";
            }
            final String result = failure;
            runOnUiThread(() -> {
                if (isFinishing() || isDestroyed()) return;
                loading.dismiss();
                if (result != null) showResult(result);
                else {
                    Toast.makeText(this, "В очереди на отправку в Karina", Toast.LENGTH_LONG).show();
                    finish();
                }
            });
        }, "Karina Share").start();
    }

    private void showResult(String message) {
        new AlertDialog.Builder(this).setTitle("Karina").setMessage(message)
                .setPositiveButton("Закрыть", (dialog, button) -> finish())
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
