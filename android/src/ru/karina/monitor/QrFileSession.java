package ru.morror.monitor;

import android.content.Context;
import android.os.SystemClock;
import android.text.format.Formatter;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.List;
import java.util.UUID;
import javax.net.ssl.SSLSocket;

final class QrFileSession implements AutoCloseable {
    interface Listener { void changed(String status); }

    private static final class Batch {
        final String id = UUID.randomUUID().toString().replace("-", "");
        final List<QrFileDocuments.Item> items;
        Batch(List<QrFileDocuments.Item> items) { this.items = items; }
    }

    private final Context context;
    private final QrFileCode code;
    private final Listener listener;
    private final String secret;
    private final Object wake = new Object();
    private volatile Socket connection;
    private volatile Batch outgoing;
    private Socket uploading;
    private volatile boolean closed, paired;
    private QrReceivedBatch incoming;

    QrFileSession(Context context, QrFileCode code, Listener listener) {
        this.context = context.getApplicationContext();
        this.code = code;
        this.listener = listener;
        byte[] random = new byte[32];
        new SecureRandom().nextBytes(random);
        StringBuilder text = new StringBuilder(64);
        for (byte value : random) {
            text.append(Character.forDigit((value & 255) >>> 4, 16)).append(Character.forDigit(value & 15, 16));
        }
        secret = text.toString();
    }

    void start() { new Thread(this::run, "Karina QR transfer").start(); }
    boolean canQueue() { return paired && outgoing == null && !closed; }

    boolean hasBatch() { return outgoing != null; }

    void cancelBatch() {
        synchronized (wake) {
            if (outgoing == null) return;
            outgoing = null;
            if (uploading != null) try { uploading.close(); } catch (IOException ignored) { }
            listener.changed(context.getString(R.string.qr_cancelled));
            wake.notifyAll();
        }
    }

    boolean queue(List<QrFileDocuments.Item> items) {
        synchronized (wake) {
            if (!canQueue() || items.isEmpty()) return false;
            outgoing = new Batch(items);
            wake.notifyAll();
            return true;
        }
    }

    private void run() {
        boolean disconnected = false;
        try {
            while (!closed) {
                try {
                    if (!paired) {
                        request(QrFileWire.PAIR);
                        paired = true;
                        listener.changed(context.getString(R.string.qr_connected));
                    }
                    Batch batch = outgoing;
                    if (batch != null) {
                        try { request(QrFileWire.UPLOAD, batch); }
                        catch (Exception error) {
                            synchronized (wake) {
                                if (batch != outgoing) continue;
                                if (!(error instanceof QrFileWire.Rejected || error instanceof java.io.FileNotFoundException ||
                                        error instanceof SecurityException)) throw error;
                                outgoing = null;
                            }
                            listener.changed(context.getString(R.string.qr_rejected, error.getMessage()));
                            disconnected = false;
                            continue;
                        }
                    }
                    boolean received = request(QrFileWire.DOWNLOAD);
                    if (disconnected && !received) listener.changed(context.getString(R.string.qr_connected));
                    disconnected = false;
                    pause(2500, true);
                } catch (QrFileWire.Rejected error) {
                    if (incoming != null) { incoming.close(); incoming = null; }
                    disconnected = false;
                    listener.changed(context.getString(R.string.qr_rejected, error.getMessage()));
                    pause(2500, true);
                } catch (PairingRejected error) {
                    paired = false;
                    closed = true;
                    listener.changed(context.getString(R.string.qr_pair_rejected));
                    return;
                } catch (Exception error) {
                    if (closed) break;
                    if (!disconnected) {
                        android.util.Log.w("Karina", "QR transfer will retry", error);
                        listener.changed(context.getString(R.string.qr_reconnecting));
                    }
                    disconnected = true;
                    pause(3500, false);
                }
            }
        } finally {
            if (incoming != null) incoming.close();
        }
    }

    private void pause(long duration, boolean wakeForUpload) {
        synchronized (wake) {
            if (closed || wakeForUpload && outgoing != null) return;
            try { wake.wait(duration); }
            catch (InterruptedException error) { Thread.currentThread().interrupt(); close(); }
        }
    }

    private boolean request(int operation) throws Exception {
        return request(operation, null);
    }

    private boolean request(int operation, Batch batch) throws Exception {
        try (Socket tcp = new Socket()) {
            if (batch != null) synchronized (wake) {
                if (batch != outgoing) return false;
                uploading = tcp;
            }
            connection = tcp;
            if (closed) return false;
            try (SSLSocket secure = code.connect(tcp);
                 DataInputStream input = new DataInputStream(new BufferedInputStream(secure.getInputStream(), QrFileWire.CHUNK_SIZE));
                 DataOutputStream output = new DataOutputStream(new BufferedOutputStream(secure.getOutputStream(), QrFileWire.CHUNK_SIZE))) {
                output.write((QrFileCode.VERSION + (operation == QrFileWire.PAIR ? code.token : secret)).getBytes(StandardCharsets.US_ASCII));
                output.writeByte(operation);
                if (operation == QrFileWire.PAIR) output.write(secret.getBytes(StandardCharsets.US_ASCII));
                output.flush();
                if (input.readUnsignedByte() != 1) throw new PairingRejected();
                if (operation == QrFileWire.UPLOAD) upload(input, output, batch);
                if (operation != QrFileWire.DOWNLOAD) return false;
                try { return receive(input, output); }
                catch (QrFileWire.Rejected error) {
                    try { output.writeByte(QrFileWire.REJECTED); output.flush(); } catch (IOException ignored) { }
                    throw error;
                }
            }
        } finally {
            synchronized (wake) { uploading = null; }
            connection = null;
        }
    }

    private void upload(DataInputStream input, DataOutputStream output, Batch batch) throws IOException {
        output.write(batch.id.getBytes(StandardCharsets.US_ASCII));
        output.writeInt(batch.items.size());
        byte[] buffer = new byte[QrFileWire.CHUNK_SIZE];
        for (int index = 0; index < batch.items.size(); index++) {
            QrFileDocuments.Item item = batch.items.get(index);
            QrFileWire.writePath(output, item.path);
            output.writeLong(item.size);
            output.flush();
            int response = QrFileWire.response(input, item.path);
            if (response == 0 && item.size != QrFileWire.DIRECTORY) sendFile(input, output, item, buffer, index + 1, batch.items.size());
            else if (response != 1) throw new IOException("Invalid QR file response");
        }
        synchronized (wake) {
            if (batch != outgoing) return;
            outgoing = null;
            listener.changed(context.getString(R.string.qr_sent, batch.items.size()));
        }
    }

    private void sendFile(DataInputStream input, DataOutputStream output, QrFileDocuments.Item item, byte[] buffer, int index, int count) throws IOException {
        long offset = input.readLong();
        if (offset < 0) throw new IOException("Invalid QR resume position");
        byte[] expected = new byte[32];
        if (offset > 0) input.readFully(expected);
        InputStream source = open(item);
        try {
            boolean resume = false;
            if (offset > 0 && (item.size < 0 || offset <= item.size)) {
                try { resume = MessageDigest.isEqual(expected, QrFileWire.prefix(source, offset, buffer)); }
                catch (EOFException ignored) { }
                if (!resume) { source.close(); source = open(item); }
            }
            output.writeByte(resume ? 1 : 0);
            long total = resume ? offset : 0, lastReport = -1000;
            int length;
            while ((length = source.read(buffer)) != -1) {
                if (closed) throw new IOException("QR session closed");
                if (length == 0) continue;
                output.writeInt(length);
                output.write(buffer, 0, length);
                total += length;
                long now = SystemClock.elapsedRealtime();
                if (now - lastReport >= 500) {
                    listener.changed(context.getString(R.string.qr_sending, index, count, Formatter.formatShortFileSize(context, total)));
                    lastReport = now;
                }
            }
            if (item.size >= 0 && total != item.size) throw new QrFileWire.Rejected(item.path);
            output.writeInt(0);
            output.flush();
            QrFileWire.acknowledge(input);
        } finally { source.close(); }
    }

    private InputStream open(QrFileDocuments.Item item) throws IOException {
        InputStream source = context.getContentResolver().openInputStream(item.uri);
        if (source == null) throw new QrFileWire.Rejected(item.path);
        return source;
    }

    private boolean receive(DataInputStream input, DataOutputStream output) throws IOException {
        int offered = input.readUnsignedByte();
        if (offered == 0) return false;
        if (offered != 1) throw new IOException("Invalid QR download response");
        String id = QrFileWire.readAscii(input, 32);
        int count = input.readInt();
        if (!id.matches("[a-f0-9]{32}") || count < 1 || count > QrFileWire.MAX_ENTRIES) throw new IOException("Invalid QR batch");
        if (incoming == null || !incoming.id.equals(id)) {
            if (incoming != null) incoming.close();
            incoming = new QrReceivedBatch(id, count, KarinaActivity.incomingRoot(context));
        }
        if (incoming.count != count) throw new IOException("QR transfer has changed");
        for (int index = 0; index < count; index++) {
            incoming.readEntry(input, output, index);
            listener.changed(context.getString(R.string.qr_received, incoming.completed, count));
        }
        return true;
    }

    private static final class PairingRejected extends IOException { }

    @Override public void close() {
        closed = true;
        Socket socket = connection;
        if (socket != null) try { socket.close(); } catch (IOException ignored) { }
        synchronized (wake) { wake.notifyAll(); }
    }
}
