package com.genymobile.scrcpy.control;

import java.io.ByteArrayInputStream;

public final class RateProtocolTest {
    public static void main(String[] args) throws Exception {
        byte[] wire = {(byte)190, 23, -1, (byte)190, 16, 5, 10, 0};
        ControlMessageReader reader = new ControlMessageReader(new ByteArrayInputStream(wire));
        ControlMessage fixed = reader.read();
        ControlMessage adaptive = reader.read();
        ControlMessage power = reader.read();
        if (fixed.getType() != ControlMessage.TYPE_KARINA_RATE || fixed.ceilingMbps != 23 || fixed.floorMbps != -1
                || adaptive.getType() != ControlMessage.TYPE_KARINA_RATE || adaptive.ceilingMbps != 16 || adaptive.floorMbps != 5
                || power.getType() != ControlMessage.TYPE_SET_DISPLAY_POWER || power.getOn()) {
            throw new AssertionError("Invalid live control stream");
        }
        System.out.println("PASS Fixed and adaptive bitrate messages followed by a phone control event");
    }
}
