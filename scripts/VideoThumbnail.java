import android.graphics.Bitmap;
import android.media.MediaDataSource;
import android.media.MediaMetadataRetriever;
import android.os.Build;
import android.util.Base64;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.RandomAccessFile;

// Invoked by the ADB shell. Only a small JPEG crosses the connection.
public final class VideoThumbnail extends MediaDataSource {
    private final RandomAccessFile file;

    private VideoThumbnail(String path) throws IOException {
        file = new RandomAccessFile(path, "r");
    }

    public synchronized int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
        file.seek(position);
        return file.read(buffer, offset, size);
    }

    public long getSize() throws IOException { return file.length(); }
    public void close() throws IOException { file.close(); }

    public static void main(String[] args) throws Exception {
        MediaMetadataRetriever video = new MediaMetadataRetriever();
        try (VideoThumbnail file = new VideoThumbnail(args[0])) {
            // A standalone shell process has no application context for Android's
            // file descriptor conversion. MediaDataSource supports direct seeking.
            video.setDataSource(file);
            Bitmap frame = Build.VERSION.SDK_INT >= 27
                ? video.getScaledFrameAtTime(-1, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, 200, 200)
                : video.getFrameAtTime(-1);
            if (frame == null) return;
            int width = frame.getWidth(), height = frame.getHeight();
            int edge = Math.max(width, height);
            if (edge > 200) {
                frame = Bitmap.createScaledBitmap(frame, Math.max(1, width * 200 / edge),
                    Math.max(1, height * 200 / edge), true);
            }
            ByteArrayOutputStream bytes = new ByteArrayOutputStream();
            if (frame.compress(Bitmap.CompressFormat.JPEG, 82, bytes))
                System.out.println(Base64.encodeToString(bytes.toByteArray(), Base64.NO_WRAP));
        } finally {
            video.release();
        }
    }
}
