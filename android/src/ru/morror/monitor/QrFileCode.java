package ru.morror.monitor;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.LuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

final class QrFileCode {
    static final String VERSION = "KARINA-FILES/2";
    final String host, token;
    final int port;
    private final byte[] fingerprint;
    private SSLContext tls;

    private QrFileCode(String host, int port, byte[] fingerprint, String token) {
        this.host = host;
        this.port = port;
        this.fingerprint = fingerprint;
        this.token = token;
    }

    static QrFileCode decode(LuminanceSource image) throws ReaderException {
        return parse(new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(image))).getText());
    }

    static QrFileCode parse(String text) {
        String[] parts = text.split("\\|", -1);
        if (parts.length != 5 || !VERSION.equals(parts[0]) || !parts[1].matches("[0-9]{1,3}(\\.[0-9]{1,3}){3}") ||
                !parts[2].matches("[0-9]{1,5}") || !parts[3].matches("[A-F0-9]{64}") || !parts[4].matches("[a-f0-9]{64}")) return null;
        for (String part : parts[1].split("\\.")) if (Integer.parseInt(part) > 255) return null;
        int port = Integer.parseInt(parts[2]);
        if (port < 1024 || port > 65535) return null;
        byte[] fingerprint = new byte[32];
        for (int i = 0; i < fingerprint.length; i++) fingerprint[i] = (byte) Integer.parseInt(parts[3].substring(i * 2, i * 2 + 2), 16);
        return new QrFileCode(parts[1], port, fingerprint, parts[4]);
    }

    SSLSocket connect(Socket socket) throws IOException, GeneralSecurityException {
        socket.setSoTimeout(45000);
        socket.setTcpNoDelay(true);
        socket.connect(new InetSocketAddress(host, port), 6000);
        if (tls == null) {
            SSLContext context = SSLContext.getInstance("TLS");
            context.init(null, new TrustManager[] { new CertificatePin(fingerprint) }, null);
            tls = context;
        }
        SSLSocket secure = (SSLSocket) tls.getSocketFactory().createSocket(socket, host, port, true);
        try {
            secure.setEnabledProtocols(new String[] { "TLSv1.2" });
            secure.startHandshake();
            return secure;
        } catch (IOException | RuntimeException error) {
            try { secure.close(); } catch (IOException cleanup) { error.addSuppressed(cleanup); }
            throw error;
        }
    }

    private static final class CertificatePin implements X509TrustManager {
        private final byte[] expected;

        CertificatePin(byte[] expected) { this.expected = expected; }
        @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
        @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
            throw new CertificateException("Unexpected client certificate");
        }
        @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
            if (chain == null || chain.length != 1) throw new CertificateException("Unexpected certificate chain");
            try {
                byte[] actual = MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded());
                if (!MessageDigest.isEqual(expected, actual)) throw new CertificateException("Certificate does not match the QR code");
            } catch (java.security.NoSuchAlgorithmException error) { throw new CertificateException(error); }
        }
    }
}
