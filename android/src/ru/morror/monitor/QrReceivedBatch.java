package ru.morror.monitor;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

final class QrReceivedBatch implements AutoCloseable {
    final String id;
    final int count;
    private final File root;
    private final Map<String, File> folders = new HashMap<>();
    private final List<Entry> entries = new ArrayList<>();
    private final byte[] buffer = new byte[QrFileWire.CHUNK_SIZE];
    int completed;

    private static final class Entry {
        final String path;
        final long size;
        File partial;
        boolean finished;
        Entry(String path, long size) { this.path = path; this.size = size; }
    }

    QrReceivedBatch(String id, int count, File root) throws IOException {
        if (root == null) throw new IOException("Android inbox is unavailable");
        this.id = id;
        this.count = count;
        this.root = root.getCanonicalFile();
    }

    void readEntry(DataInputStream input, DataOutputStream output, int index) throws IOException {
        String path = QrFileWire.readPath(input);
        long size = input.readLong();
        if (size < QrFileWire.DIRECTORY) throw new IOException("Invalid QR file length");
        String[] parts = QrFileWire.parts(path);
        Entry entry = index < entries.size() ? entries.get(index) : null;
        if (entry != null && (!entry.path.equals(path) || entry.size != size)) throw new IOException("QR transfer has changed");
        if (entry == null) { entry = new Entry(path, size); entries.add(entry); }
        if (!entry.finished) {
            File folder = directory(parts, size == QrFileWire.DIRECTORY ? parts.length : parts.length - 1);
            if (size != QrFileWire.DIRECTORY) {
                if (entry.partial == null) entry.partial = File.createTempFile(".karina-qr-", ".part", folder);
                copy(input, output, entry);
                File target = unique(folder, parts[parts.length - 1]);
                Files.move(entry.partial.toPath(), target.toPath());
                entry.partial = null;
            }
            entry.finished = true;
            completed++;
        }
        output.writeByte(1);
        output.flush();
    }

    private void copy(DataInputStream input, DataOutputStream output, Entry entry) throws IOException {
        try (RandomAccessFile file = new RandomAccessFile(entry.partial, "rw")) {
            long offset = file.length();
            output.writeByte(0);
            output.writeLong(offset);
            if (offset > 0) {
                try (FileInputStream prefix = new FileInputStream(entry.partial)) {
                    output.write(QrFileWire.prefix(prefix, offset, buffer));
                }
            }
            output.flush();
            int resume = input.readUnsignedByte();
            if (resume == 0) file.setLength(0);
            else if (resume != 1) throw new IOException("Invalid QR resume response");
            file.seek(file.length());
            int length;
            while ((length = input.readInt()) != 0) {
                long offsetNow = file.getFilePointer();
                if (length < 0 || length > buffer.length || offsetNow > Long.MAX_VALUE - length ||
                        entry.size >= 0 && offsetNow + length > entry.size) throw new IOException("Invalid QR data length");
                input.readFully(buffer, 0, length);
                file.write(buffer, 0, length);
            }
            if (entry.size >= 0 && file.length() != entry.size) throw new IOException("QR file is incomplete");
        }
    }

    private File directory(String[] parts, int depth) throws IOException {
        File folder = root;
        String key = "";
        for (int i = 0; i < depth; i++) {
            key += "/" + parts[i];
            File child = folders.get(key);
            if (child == null) {
                child = unique(folder, parts[i]);
                if (!child.mkdir()) throw new IOException("Could not create QR destination folder");
                folders.put(key, child);
            }
            if (Files.isSymbolicLink(child.toPath())) throw new IOException("Invalid QR destination folder");
            folder = child;
        }
        return folder;
    }

    private static File unique(File folder, String requested) throws IOException {
        String name = QrFileWire.safeName(requested);
        int dot = name.lastIndexOf('.');
        String stem = dot > 0 ? name.substring(0, dot) : name;
        String extension = dot > 0 ? name.substring(dot) : "";
        for (int i = 0; i < 10000; i++) {
            File candidate = new File(folder, i == 0 ? name : stem + " (" + i + ")" + extension);
            if (!Files.exists(candidate.toPath(), LinkOption.NOFOLLOW_LINKS)) return candidate;
        }
        throw new IOException("No available QR destination name");
    }

    @Override public void close() {
        for (Entry entry : entries) if (entry.partial != null) entry.partial.delete();
    }
}
