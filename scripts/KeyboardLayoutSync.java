package com.genymobile.scrcpy.control;

import android.view.InputDevice;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;

import com.genymobile.scrcpy.util.Ln;

import java.io.IOException;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;

final class KeyboardLayoutSync implements LayoutMatcher.Keyboard {
    static final int KEYBOARD_ID = 1; // SC_HID_ID_KEYBOARD
    private static final int[] EXTRA = {
        KeyEvent.KEYCODE_LEFT_BRACKET, KeyEvent.KEYCODE_RIGHT_BRACKET, KeyEvent.KEYCODE_SEMICOLON,
        KeyEvent.KEYCODE_APOSTROPHE, KeyEvent.KEYCODE_COMMA, KeyEvent.KEYCODE_PERIOD, KeyEvent.KEYCODE_SLASH,
        KeyEvent.KEYCODE_2, KeyEvent.KEYCODE_3, KeyEvent.KEYCODE_7
    };

    private final UhidManager devices;
    private final ExecutorService executor;
    private boolean held;
    private boolean firstRequest = true;
    private char[] deferred;
    private Future<?> pending;

    KeyboardLayoutSync(UhidManager devices, ExecutorService executor) {
        this.devices = devices;
        this.executor = executor;
    }

    @Override
    public char[] read() {
        InputDevice keyboard = null;
        for (int id : InputDevice.getDeviceIds()) {
            InputDevice device = InputDevice.getDevice(id);
            if (device != null && "scrcpy".equals(device.getName())
                    && device.getKeyboardType() == InputDevice.KEYBOARD_TYPE_ALPHABETIC
                    && device.getVendorId() == 0 && device.getProductId() == 0) {
                if (keyboard != null) return null;
                keyboard = device;
            }
        }
        if (keyboard == null) return null;
        KeyCharacterMap map = keyboard.getKeyCharacterMap();
        char[] result = new char[LayoutMatcher.SIZE];
        int usable = 0;
        for (int i = 0; i < result.length; ++i) {
            int key = i < 26 ? KeyEvent.KEYCODE_A + i : EXTRA[i - 26];
            int value = map.get(key, i >= 33 ? KeyEvent.META_SHIFT_ON : 0);
            if (value > 0 && value <= Character.MAX_VALUE) {
                result[i] = (char) value;
                ++usable;
            }
        }
        return usable >= 20 ? result : null;
    }

    @Override
    public void next(boolean reverse) throws IOException {
        // Use the scrcpy keyboard itself so Android receives the correct device id.
        byte modifiers = (byte) (reverse ? 3 : 1); // left Ctrl, optionally Shift
        byte[] ctrl = {modifiers, 0, 0, 0, 0, 0, 0, 0};
        synchronized (devices) {
            if (Thread.currentThread().isInterrupted()) return;
            try {
                devices.writeInput(KEYBOARD_ID, ctrl);
                devices.writeInput(KEYBOARD_ID, new byte[] {modifiers, 0, 44, 0, 0, 0, 0, 0});
                devices.writeInput(KEYBOARD_ID, ctrl);
            } finally {
                devices.writeInput(KEYBOARD_ID, new byte[8]);
            }
        }
    }

    @Override
    public void pause() throws InterruptedException {
        Thread.sleep(25);
    }

    void request(char[] wanted) {
        boolean cancel = true;
        for (char c : wanted) if (c != 0) cancel = false;
        if (cancel) {
            close();
            return;
        }
        if (held) {
            deferred = wanted;
            return;
        }
        if (pending != null) pending.cancel(true);
        pending = executor.submit(() -> {
            try {
                // InputDevice registration can lag the opening UHID report.
                if (firstRequest) {
                    for (int i = 0; i < 10 && read() == null; ++i) pause();
                    firstRequest = false;
                }
                if (LayoutMatcher.select(this, wanted)) Ln.i("KARINA_LAYOUT_OK");
                else Ln.w("KARINA_LAYOUT_UNAVAILABLE");
            } catch (InterruptedException stopped) {
                Thread.currentThread().interrupt();
            } catch (IOException | RuntimeException | LinkageError unavailable) {
                Ln.w("KARINA_LAYOUT_UNAVAILABLE");
            }
        });
    }

    // Keep reports ordered so the first letter uses the new layout.
    void report(byte[] data) throws IOException {
        if (pending != null) {
            try {
                pending.get();
            } catch (InterruptedException stopped) {
                Thread.currentThread().interrupt();
                return;
            } catch (ExecutionException unavailable) {
                Ln.w("KARINA_LAYOUT_UNAVAILABLE");
            }
            pending = null;
        }
        devices.writeInput(KEYBOARD_ID, data);
        held = false;
        for (byte b : data) if (b != 0) held = true;
        if (!held && deferred != null) {
            char[] wanted = deferred;
            deferred = null;
            request(wanted);
        }
    }

    void close() {
        deferred = null;
        if (pending != null) pending.cancel(true);
        pending = null;
    }
}
