package ru.morror.monitor;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.res.Configuration;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.view.Display;
import android.view.WindowManager;

/** Explicit, shell-only preflight. Never starts an activity or accesses screen content. */
public final class MonitorProbe extends BroadcastReceiver {
    static MediaCodecInfo decoderFor(int w, int h, int fps) {
        for (MediaCodecInfo codec : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (codec.isEncoder()) continue;
            try {
                MediaCodecInfo.CodecCapabilities caps = codec.getCapabilitiesForType("video/avc");
                if (caps.getVideoCapabilities().areSizeAndRateSupported(w,h,fps)) return codec;
            } catch (IllegalArgumentException ignored) { }
        }
        return null;
    }

    @Override public void onReceive(Context context, Intent intent) {
        int w=intent.getIntExtra("width",0), h=intent.getIntExtra("height",0);
        if(w<16 || h<16 || w>8192 || h>8192) return;
        Display display=((WindowManager)context.getSystemService(Context.WINDOW_SERVICE)).getDefaultDisplay();
        Display.Mode current=display.getMode();
        float max=current.getRefreshRate();
        for(Display.Mode mode:display.getSupportedModes()) {
            if(mode.getPhysicalWidth()==current.getPhysicalWidth() && mode.getPhysicalHeight()==current.getPhysicalHeight())
                max=Math.max(max,mode.getRefreshRate());
        }
        boolean portrait=context.getResources().getConfiguration().orientation==Configuration.ORIENTATION_PORTRAIT;
        int orientation=intent.getIntExtra("orientation",0);
        if(orientation==1 || (orientation==2 && portrait)) { int tmp=w; w=h; h=tmp; }
        StringBuilder rates=new StringBuilder();
        for(int rate:new int[]{30,60,90,120,144}) {
            if(max+0.5f>=rate && decoderFor(w,h,rate)!=null) rates.append(",").append(rate);
        }
        setResultData("Karina:"+w+"x"+h+":"+Math.round(max)+rates);
    }
}
