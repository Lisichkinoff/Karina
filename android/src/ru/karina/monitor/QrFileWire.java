package ru.morror.monitor;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;

final class QrFileWire {
    static final class Rejected extends IOException {
        Rejected(String path) { super(path); }
    }

    static final int REJECTED = 2;
    static final int PAIR = 0, UPLOAD = 1, DOWNLOAD = 2;
    static final int CHUNK_SIZE = 256 * 1024, MAX_ENTRIES = 1000;
    static final long DIRECTORY = -2;

    static String readAscii(DataInputStream input, int length) throws IOException {
        byte[] bytes = new byte[length];
        input.readFully(bytes);
        return new String(bytes, StandardCharsets.US_ASCII);
    }

    static String readPath(DataInputStream input) throws IOException {
        int length = input.readInt();
        if (length < 1 || length > 4096) throw new Rejected("Invalid QR file path length");
        byte[] bytes = new byte[length];
        input.readFully(bytes);
        return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString();
    }

    static void writePath(DataOutputStream output, String path) throws IOException {
        byte[] bytes = path.getBytes(StandardCharsets.UTF_8);
        if (bytes.length < 1 || bytes.length > 4096) throw new IOException("Invalid QR file path length");
        output.writeInt(bytes.length);
        output.write(bytes);
    }

    static String[] parts(String path) throws IOException {
        String[] parts = path.split("/", -1);
        if (parts.length > 32 || path.getBytes(StandardCharsets.UTF_8).length > 4096) throw new Rejected(path);
        for (String part : parts) {
            if (part.isEmpty() || part.equals(".") || part.equals("..") || part.indexOf('\\') >= 0)
                throw new Rejected(path);
            for (int i = 0; i < part.length(); i++) if (Character.isISOControl(part.charAt(i))) throw new Rejected(path);
        }
        return parts;
    }

    static String safeName(String name) {
        if (name == null || name.isEmpty()) return "file";
        name = name.replaceAll("[/\\\\\\p{Cntrl}]", "_");
        if (name.equals(".") || name.equals("..")) return "file";
        if (name.getBytes(StandardCharsets.UTF_8).length <= 220) return name;
        int dot = name.lastIndexOf('.');
        String extension = dot > 0 ? prefixByBytes(name.substring(dot), 80) : "";
        return prefixByBytes(dot > 0 ? name.substring(0, dot) : name,
                220 - extension.getBytes(StandardCharsets.UTF_8).length) + extension;
    }

    private static String prefixByBytes(String value, int bytes) {
        int end = 0;
        while (end < value.length()) {
            int cp = value.codePointAt(end);
            bytes -= cp < 128 ? 1 : cp < 2048 ? 2 : cp < 65536 ? 3 : 4;
            if (bytes < 0) break;
            end += Character.charCount(cp);
        }
        return value.substring(0, end);
    }

    static boolean isPartial(String name) {
        return name.matches("\\.karina-(?:[0-9a-f]{32}|qr-[0-9]+)\\.part");
    }

    static int response(DataInputStream input, String path) throws IOException {
        int value = input.readUnsignedByte();
        if (value == REJECTED) throw new Rejected(path);
        return value;
    }

    static byte[] prefix(InputStream input, long size, byte[] buffer) throws IOException {
        try {
            MessageDigest hash = MessageDigest.getInstance("SHA-256");
            while (size > 0) {
                int count = input.read(buffer, 0, (int) Math.min(size, buffer.length));
                if (count < 0) throw new EOFException();
                hash.update(buffer, 0, count);
                size -= count;
            }
            return hash.digest();
        } catch (NoSuchAlgorithmException error) { throw new IOException(error); }
    }

    static void acknowledge(DataInputStream input) throws IOException {
        if (input.readUnsignedByte() != 1) throw new IOException("Transfer was not acknowledged");
    }
}
