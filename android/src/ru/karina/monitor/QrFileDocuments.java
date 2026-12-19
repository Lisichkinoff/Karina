package ru.morror.monitor;

import android.content.ContentResolver;
import android.database.Cursor;
import android.net.Uri;
import android.provider.DocumentsContract;
import android.provider.OpenableColumns;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

final class QrFileDocuments {
    static final class Item {
        final Uri uri;
        final String path;
        final long size;
        Item(Uri uri, String path, long size) { this.uri = uri; this.path = path; this.size = size; }
    }

    static List<Item> files(ContentResolver resolver, Collection<Uri> uris) throws IOException {
        List<Item> files = new ArrayList<>();
        for (Uri uri : uris) {
            String name = "file";
            long size = -1;
            try (Cursor metadata = resolver.query(uri, new String[] { OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE }, null, null, null)) {
                if (metadata != null && metadata.moveToFirst()) {
                    int nameColumn = metadata.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                    int sizeColumn = metadata.getColumnIndex(OpenableColumns.SIZE);
                    if (nameColumn >= 0 && !metadata.isNull(nameColumn)) name = metadata.getString(nameColumn);
                    if (sizeColumn >= 0 && !metadata.isNull(sizeColumn)) size = Math.max(-1, metadata.getLong(sizeColumn));
                }
            } catch (RuntimeException ignored) { }
            add(files, new Item(uri, QrFileWire.safeName(name), size));
        }
        return files;
    }

    static List<Item> tree(ContentResolver resolver, Uri tree) throws IOException {
        String rootId = DocumentsContract.getTreeDocumentId(tree);
        Uri root = DocumentsContract.buildDocumentUriUsingTree(tree, rootId);
        String name;
        try (Cursor cursor = resolver.query(root, new String[] { DocumentsContract.Document.COLUMN_DISPLAY_NAME }, null, null, null)) {
            if (cursor == null || !cursor.moveToFirst()) throw new IOException("Folder is unavailable");
            name = QrFileWire.safeName(cursor.getString(0));
        }
        List<Item> files = new ArrayList<>();
        add(files, new Item(root, name, QrFileWire.DIRECTORY));
        children(resolver, tree, rootId, name, 1, files);
        return files;
    }

    private static void children(ContentResolver resolver, Uri tree, String parent, String path, int depth, List<Item> files) throws IOException {
        if (depth >= 32) throw new IOException("QR folder tree is too deep");
        String[] columns = { DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                DocumentsContract.Document.COLUMN_MIME_TYPE, DocumentsContract.Document.COLUMN_SIZE };
        Uri directory = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parent);
        Set<String> folderNames = new HashSet<>();
        try (Cursor cursor = resolver.query(directory, columns, null, null, null)) {
            if (cursor == null) throw new IOException("Folder is unavailable");
            while (cursor.moveToNext()) {
                String id = cursor.getString(0);
                boolean folder = DocumentsContract.Document.MIME_TYPE_DIR.equals(cursor.getString(2));
                String original = QrFileWire.safeName(cursor.getString(1));
                String name = original;
                if (folder) for (int suffix = 2; !folderNames.add(name); suffix++) name = original + " (" + suffix + ")";
                String relative = path + "/" + name;
                long size = folder ? QrFileWire.DIRECTORY : cursor.isNull(3) ? -1 : Math.max(-1, cursor.getLong(3));
                add(files, new Item(DocumentsContract.buildDocumentUriUsingTree(tree, id), relative, size));
                if (folder) children(resolver, tree, id, relative, depth + 1, files);
            }
        }
    }

    private static void add(List<Item> files, Item item) throws IOException {
        if (files.size() >= QrFileWire.MAX_ENTRIES) throw new IOException("Too many files in QR transfer");
        files.add(item);
    }
}
