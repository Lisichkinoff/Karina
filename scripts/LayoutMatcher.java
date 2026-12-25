package com.genymobile.scrcpy.control;

import java.io.IOException;
import java.util.Arrays;

// Compare fixed physical key positions, independent of language names, OEM
// display strings and the order in which the user installed the layouts.
final class LayoutMatcher {
    static final int SIZE = 36;

    interface Keyboard {
        char[] read();
        void next(boolean reverse) throws IOException;
        void pause() throws InterruptedException;
    }

    private static boolean matches(char[] wanted, char[] current) {
        int compared = 0;
        for (int i = 0; i < SIZE; ++i) {
            if (wanted[i] == 0 || current[i] == 0) continue;
            // National punctuation variants often differ between Windows and Android.
            if (wanted[i] != current[i] && (i < 26 || Character.isLetter(wanted[i]) || Character.isLetter(current[i]))) return false;
            ++compared;
        }
        return compared >= 20;
    }

    private static char[] advance(Keyboard keyboard, char[] before, boolean reverse)
            throws IOException, InterruptedException {
        if (Thread.currentThread().isInterrupted()) throw new InterruptedException();
        keyboard.next(reverse);
        for (int poll = 0; poll < 12; ++poll) {
            keyboard.pause();
            char[] after = keyboard.read();
            if (after != null && !Arrays.equals(before, after)) return after;
        }
        return null;
    }

    static boolean select(Keyboard keyboard, char[] wanted) throws IOException, InterruptedException {
        int usable = 0;
        for (char c : wanted) if (c != 0) ++usable;
        if (usable < 20) return false;
        char[] original = keyboard.read();
        if (original == null) return false;
        if (matches(wanted, original)) return true;

        // Stop if Android ignored the shortcut or we are back where we started.
        char[] current = original;
        for (int i = 0; i < 6; ++i) {
            current = advance(keyboard, current, false);
            if (current == null || Arrays.equals(original, current)) return false;
            if (matches(wanted, current)) return true;
        }
        // A device with more than six layouts should not be left on an
        // arbitrary intermediate layout when no match was found.
        for (int i = 0; i < 6 && current != null && !Arrays.equals(original, current); ++i) {
            current = advance(keyboard, current, true);
        }
        return false;
    }
}
