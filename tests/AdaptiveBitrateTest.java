package com.genymobile.scrcpy.video;

public final class AdaptiveBitrateTest {
    private static void check(boolean ok) {
        if (!ok) throw new AssertionError();
    }
    private static int interval(AdaptiveBitrate rate, int start, int stalls, int delay) {
        int target = 0;
        for (int i = 1; i <= 120; i++) {
            target = rate.sample(start + i * 1000 / 120, i % 30 == 0 && i / 30 <= stalls ? delay : 0, 1000);
        }
        check(rate.sentFps() == 120 && rate.measured() == 960000);
        return target;
    }
    public static void main(String[] args) {
        AdaptiveBitrate.request(18, -1);
        check(AdaptiveBitrate.latest().ceiling == 18000000 && AdaptiveBitrate.latest().minimum < 0);
        AdaptiveBitrate.request(16, 5);
        AdaptiveBitrate.request(1, 2);
        AdaptiveBitrate.request(0, 0);
        AdaptiveBitrate.request(101, -1);
        AdaptiveBitrate.request(10, -2);
        check(AdaptiveBitrate.latest().ceiling == 16000000 && AdaptiveBitrate.latest().minimum == 5000000);
        AdaptiveBitrate r = new AdaptiveBitrate(8000000, 0, 60);
        check(r.sample(500, 10, 500000) == 0);
        check(r.sample(1000, 10, 500000) == 8000000 && r.measured() == 8000000);
        check(r.sample(2000, 500, 100000) == 8000000);
        check(r.sample(3000, 0, 100) == 8000000);
        check(r.sample(4000, 400, 500000) == 8000000);
        check("pressure".equals(r.reason(false)));
        check(r.sample(5000, 400, 500000) == 6000000);
        check("down".equals(r.reason(true)) && "blocked".equals(r.reason(false)));
        for (int i = 6; i <= 30; i++) check(r.sample(i * 1000, 550, 200000) >= 2000000);
        check(r.sample(31000, 0, 1000) == 2000000);
        for (int i = 32; i < 35; i++) check(r.sample(i * 1000, 0, 500000) == 2000000);
        check(r.sample(35000, 0, 500000) == 3000000);
        check("up".equals(r.reason(true)) && "clear".equals(r.reason(false)));
        for (int i = 36; i < 70; i++) check(r.sample(i * 1000, 0, 500000) <= 8000000);
        check(r.sample(70000, 0, 100) == 8000000);
        for (int fps : new int[]{0, 30, 60, 90, 120, 144, 240}) {
            AdaptiveBitrate fast = new AdaptiveBitrate(16000000, 0, fps);
            check(interval(fast, 0, 4, 10) == 16000000);
            check(interval(fast, 1000, 1, 50) == 16000000);
            check(interval(fast, 2000, 4, 20) == 16000000);
            check(interval(fast, 3000, 4, 20) == (fps >= 120 ? 12000000 : 16000000));
        }
        AdaptiveBitrate idle = new AdaptiveBitrate(8000000, 0, 120);
        AdaptiveBitrate limited = new AdaptiveBitrate(8000000, 0, 120, 7000000);
        for (int i = 1; i <= 8; i++) check(limited.sample(i * 1000, 400, 500000) >= 7000000);
        check(limited.sample(9000, 0, 500000) == 7000000);
        check(idle.sample(5000, 0, 100) == 8000000 && idle.sentFps() == 0);
        check(interval(idle, 5000, 0, 0) == 8000000);
        System.out.println("PASS Adaptive bitrate, high FPS stalls, hysteresis, idle screen, limits, recovery and measured throughput");
    }
}
