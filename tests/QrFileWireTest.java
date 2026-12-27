package ru.morror.monitor;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Collections;

public final class QrFileWireTest {
    private static void check(boolean value, String test) {
        if (!value) throw new AssertionError(test);
        System.out.println("PASS " + test);
    }

    public static void main(String[] args) throws Exception {
        String path = String.join("/", Collections.nCopies(32, "x"));
        check(QrFileWire.parts(path).length == 32, "32 QR components are allowed");
        for (String invalid : new String[] {path + "/x", "../escape", "a//b", "a\\b",
                String.join("", Collections.nCopies(1025, "🌍"))}) {
            try { QrFileWire.parts(invalid); throw new AssertionError("Invalid path accepted"); }
            catch (QrFileWire.Rejected error) { check(invalid.equals(error.getMessage()), "Permanent QR path rejection"); }
        }
        String name = QrFileWire.safeName(String.join("", Collections.nCopies(128, "🌍")) + ".txt");
        check(name.endsWith(".txt") && StandardCharsets.UTF_8.newEncoder().canEncode(name)
                && name.getBytes(StandardCharsets.UTF_8).length <= 220, "Unicode name and extension");
        check(QrFileWire.isPartial(".karina-qr-12345.part") &&
                QrFileWire.isPartial(".karina-0123456789abcdef0123456789abcdef.part") &&
                !QrFileWire.isPartial(".karina-v1.part") && !QrFileWire.isPartial(".notes"), "Inbox filter");
        Path root = Files.createTempDirectory("karina-inbox");
        Path file = root.resolve(".folder").resolve(".notes");
        try (QrReceivedBatch batch = new QrReceivedBatch("test", 1, root.toFile())) {
            ByteArrayOutputStream data = new ByteArrayOutputStream();
            DataOutputStream wire = new DataOutputStream(data);
            QrFileWire.writePath(wire, ".folder/.notes");
            wire.writeLong(1);
            wire.writeByte(0);
            wire.writeInt(1);
            wire.writeByte(42);
            wire.writeInt(0);
            batch.readEntry(new DataInputStream(new ByteArrayInputStream(data.toByteArray())),
                    new DataOutputStream(new ByteArrayOutputStream()), 0);
            check(Files.readAllBytes(file)[0] == 42, "Dot-prefixed folder and file are preserved");
        } finally {
            Files.deleteIfExists(file);
            Files.deleteIfExists(file.getParent());
            Files.deleteIfExists(root);
        }
    }
}
