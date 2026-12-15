package com.genymobile.scrcpy.video;

public final class AdaptiveBitrateTest {
    private static void check(boolean ok) {
        if (!ok) throw new AssertionError();
    }
    public static void main(String[] args) {
        AdaptiveBitrate r = new AdaptiveBitrate(8000000, 0);
        check(r.sample(500, 10, 500000) == 0);
        check(r.sample(1000, 10, 500000) == 8000000 && r.measured() == 8000000);
        check(r.sample(2000, 500, 100000) == 8000000);
        check(r.sample(3000, 0, 100) == 8000000);
        check(r.sample(4000, 400, 500000) == 8000000);
        check(r.sample(5000, 400, 500000) == 6000000);
        for (int i = 6; i <= 30; i++) check(r.sample(i * 1000, 550, 200000) >= 2000000);
        check(r.sample(31000, 0, 1000) == 2000000);
        for (int i = 32; i < 35; i++) check(r.sample(i * 1000, 0, 500000) == 2000000);
        check(r.sample(35000, 0, 500000) == 3000000);
        for (int i = 36; i < 70; i++) check(r.sample(i * 1000, 0, 500000) <= 8000000);
        check(r.sample(70000, 0, 100) == 8000000);
        System.out.println("PASS Adaptive bitrate congestion, hysteresis, idle screen, limits, recovery and measured throughput");
    }
}
