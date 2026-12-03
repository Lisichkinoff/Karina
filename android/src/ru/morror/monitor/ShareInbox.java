package ru.morror.monitor;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.net.Uri;
import android.os.Binder;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;
import android.util.Base64;
import android.util.Log;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Arrays;
import java.util.Locale;
import java.util.Set;
import java.util.UUID;

public final class ShareInbox extends ContentProvider {
    static final String AUTHORITY = "ru.morror.monitor.share";
    private static final String BATCH = "[0-9]{13}-[0-9a-f]{32}";
    private static final String ITEM = "[0-9]{3}";
    private static final int SHELL_UID = 2000;

    private static File inbox(Context context) {
        return new File(context.getFilesDir(), "outgoing-shares");
    }

    static synchronized void enqueue(Context context, Set<Uri> uris) throws IOException, NoSuchAlgorithmException {
        File inbox = inbox(context);
        File[] abandoned = inbox.listFiles(file -> file.getName().matches("\\." + BATCH));
        if (abandoned != null) for (File folder : abandoned) removeTemporary(folder);
        String batch = System.currentTimeMillis() + "-" + UUID.randomUUID().toString().replace("-", "");
        File staging = new File(inbox, "." + batch);
        if (!staging.mkdirs()) throw new IOException("Could not create outgoing share");
        try {
            int position = 0;
            for (Uri uri : uris) store(context, uri, staging, String.format(Locale.ROOT, "%03d", position++));
            if (!staging.renameTo(new File(inbox, batch))) throw new IOException("Could not commit outgoing share");
        } finally {
            removeTemporary(staging);
        }
    }

    private static void store(Context context, Uri uri, File staging, String item) throws IOException, NoSuchAlgorithmException {
        String name = "file";
        try (Cursor metadata = context.getContentResolver().query(uri, new String[]{OpenableColumns.DISPLAY_NAME}, null, null, null)) {
            if (metadata != null && metadata.moveToFirst() && !metadata.isNull(0)) name = metadata.getString(0);
        } catch (IllegalArgumentException error) {
            Log.d("Morror", "Share source has no file name", error);
        }
        if (name.length() > 512) name = name.substring(0, 512);
        if (name.isEmpty()) name = "file";
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        try (InputStream source = context.getContentResolver().openInputStream(uri);
             FileOutputStream target = new FileOutputStream(new File(staging, item + ".data"))) {
            if (source == null) throw new IOException("Share stream unavailable");
            byte[] buffer = new byte[65536];
            int bytes;
            while ((bytes = source.read(buffer)) != -1) {
                target.write(buffer, 0, bytes);
                digest.update(buffer, 0, bytes);
            }
            target.getFD().sync();
        }
        try (DataOutputStream metadata = new DataOutputStream(new FileOutputStream(new File(staging, item + ".info")))) {
            metadata.writeUTF(encode(name.getBytes(StandardCharsets.UTF_8)) + ":" + encode(digest.digest()));
        }
    }

    private static String encode(byte[] bytes) {
        return Base64.encodeToString(bytes, Base64.NO_WRAP);
    }

    private static void removeTemporary(File folder) {
        File[] children = folder.listFiles();
        if (children != null) for (File child : children) child.delete();
        folder.delete();
    }

    private static void requireAdb() {
        if (Binder.getCallingUid() != SHELL_UID) throw new SecurityException("Morror shares are available to ADB shell only");
    }

    @Override public boolean onCreate() { return true; }

    @Override public synchronized Bundle call(String method, String arg, Bundle extras) {
        requireAdb();
        Bundle result = new Bundle();
        if ("next".equals(method)) {
            result.putString("item", next());
        } else if ("prepare-inbox".equals(method)) {
            File incoming = KarinaActivity.incomingRoot(getContext());
            result.putString("path", incoming == null ? "" : incoming.getAbsolutePath());
        } else if ("ack".equals(method) && arg != null && arg.matches(BATCH + "/" + ITEM)) {
            File payload = new File(inbox(getContext()), arg + ".data");
            boolean acknowledged = !payload.exists() || payload.delete();
            if (acknowledged) {
                new File(inbox(getContext()), arg + ".info").delete();
                payload.getParentFile().delete();
            }
            result.putBoolean("ack", acknowledged);
        } else throw new IllegalArgumentException("Unknown share inbox operation");
        return result;
    }

    private String next() {
        File[] batches = inbox(getContext()).listFiles(file -> file.isDirectory() && file.getName().matches(BATCH));
        if (batches == null) return "empty";
        Arrays.sort(batches);
        for (File batch : batches) {
            String[] files = batch.list((dir, name) -> name.matches(ITEM + "\\.data"));
            if (files == null) continue;
            Arrays.sort(files);
            for (String file : files) {
                String item = file.substring(0, 3);
                try (DataInputStream metadata = new DataInputStream(new FileInputStream(new File(batch, item + ".info")))) {
                    return batch.getName() + "/" + item + ":" + new File(batch, file).length() + ":" + metadata.readUTF();
                } catch (IOException error) {
                    Log.w("Morror", "Could not read queued share metadata", error);
                }
            }
        }
        return "empty";
    }

    @Override public synchronized ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        requireAdb();
        if (!"r".equals(mode) || uri.getPath() == null || !uri.getPath().matches("/" + BATCH + "/" + ITEM))
            throw new FileNotFoundException("Invalid share identifier");
        File payload = new File(inbox(getContext()), uri.getPath().substring(1) + ".data");
        return ParcelFileDescriptor.open(payload, ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override public Cursor query(Uri uri, String[] projection, String selection, String[] args, String order) { throw new UnsupportedOperationException(); }
    @Override public Uri insert(Uri uri, ContentValues values) { throw new UnsupportedOperationException(); }
    @Override public int update(Uri uri, ContentValues values, String selection, String[] args) { throw new UnsupportedOperationException(); }
    @Override public int delete(Uri uri, String selection, String[] args) { throw new UnsupportedOperationException(); }
    @Override public String getType(Uri uri) { return null; }
}
