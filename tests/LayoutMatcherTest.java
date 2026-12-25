package com.genymobile.scrcpy.control;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataOutputStream;
import java.util.Arrays;

public final class LayoutMatcherTest {
    private static final char[] EN = "abcdefghijklmnopqrstuvwxyz[];',./@#&".toCharArray();
    private static final char[] RU = "фисвуапршолдьтщзйкыегмцчняхъжэбю.\"№?".toCharArray();

    private static final class FakeKeyboard implements LayoutMatcher.Keyboard {
        final char[][] layouts;
        int index;
        int steps;
        int polls;
        FakeKeyboard(char[]... layouts) { this.layouts = layouts; }
        public char[] read() { return layouts[index]; }
        public void next(boolean reverse) {
            index = (index + (reverse ? -1 : 1) + layouts.length) % layouts.length;
            ++steps;
        }
        public void pause() { ++polls; }
    }

    private static void check(boolean ok) {
        if (!ok) throw new AssertionError();
    }

    public static void main(String[] args) throws Exception {
        check(RU.length == LayoutMatcher.SIZE && EN.length == LayoutMatcher.SIZE);
        ByteArrayOutputStream stream = new ByteArrayOutputStream();
        DataOutputStream wire = new DataOutputStream(stream);
        wire.writeByte(191);
        for (char c : RU) wire.writeChar(c);
        wire.writeByte(190);
        wire.writeByte(20);
        wire.writeByte(-1);
        ControlMessageReader reader = new ControlMessageReader(new ByteArrayInputStream(stream.toByteArray()));
        ControlMessage request = reader.read();
        check(request.getType() == 191 && Arrays.equals(request.layout, RU));
        check(reader.read().ceilingMbps == 20);

        FakeKeyboard kb = new FakeKeyboard(RU, EN);
        check(LayoutMatcher.select(kb, RU) && kb.steps == 0);
        check(LayoutMatcher.select(kb, EN) && kb.steps == 1 && kb.index == 1);
        check(LayoutMatcher.select(kb, RU) && kb.steps == 2 && kb.index == 0);
        char[] de = EN.clone();
        de[24] = 'z';
        de[25] = 'y';
        check(!LayoutMatcher.select(kb, de) && kb.index == 0);
        kb = new FakeKeyboard(EN, RU, de);
        check(LayoutMatcher.select(kb, de) && kb.index == 2 && kb.steps == 2);
        check(!LayoutMatcher.select(kb, new char[36]) && kb.steps == 2);
        kb = new FakeKeyboard(EN);
        check(!LayoutMatcher.select(kb, RU) && kb.steps == 1 && kb.polls <= 12);
        kb = new FakeKeyboard((char[])null);
        check(!LayoutMatcher.select(kb, RU) && kb.steps == 0);
        System.out.println("PASS Layout wire format, Russian, English, German, no redundant switches, missing and unsupported layouts");
    }
}
