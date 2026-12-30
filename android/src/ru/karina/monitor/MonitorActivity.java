package ru.morror.monitor;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.media.MediaCodec;
import android.media.MediaFormat;
import android.os.Bundle;
import android.os.Build;
import android.view.Gravity;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.content.pm.ActivityInfo;
import android.content.res.Configuration;
import android.media.MediaCodecInfo;
import android.os.Handler;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import android.view.MotionEvent;
import android.view.SurfaceHolder;
import android.view.Surface;
import android.view.TextureView;
import android.graphics.SurfaceTexture;
import android.view.SurfaceView;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;
import org.json.JSONArray;
import org.json.JSONObject;
import java.io.*;
import java.net.*;
import java.nio.*;
import java.util.*;
import java.util.concurrent.ArrayBlockingQueue;

/** Native decoder and touch digitizer. There is no WebView or browser in this app. */
public final class MonitorActivity extends Activity implements SurfaceHolder.Callback {
    private static MonitorActivity currentActivity;
    private static int sessionPort;
    private static String sessionToken;
    private View surface;
    private volatile Surface outputSurface;
    private boolean started;
    private FrameLayout root;
    private TextView status;
    private volatile boolean closed, connected;
    private volatile Socket socket;
    private Thread receiver, sender, audioThread, decoderThread;
    private volatile MediaCodec decoder;
    private AudioTrack audio;
    private int videoWidth, videoHeight, videoFps, sampleRate, channels;
    private boolean floatAudio;
    private long sequence;
    private volatile long videoClockOffsetUs;
    private volatile int decodedFrames, renderedFrames, skippedInput;
    private boolean frameFeedback, waitForIdr, compatibility;
    private volatile boolean penEnabled;
    private int orientation;
    private long penUntil;
    private boolean exiting;
    private long feedbackPts,lastFeedback;
    private final Map<Integer,Integer> fingers = new HashMap<>();
    private final ArrayDeque<Control> controls = new ArrayDeque<>();
    private final ArrayBlockingQueue<byte[]> audioQueue = new ArrayBlockingQueue<>(8);
    private static final class Control { final String type; final byte[] body; final int kind;Control(String t, byte[] b) { this(t,b,16); } Control(String t,byte[] b,int k){type=t;body=b;kind=k;} }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        if(Build.VERSION.SDK_INT>=28){WindowManager.LayoutParams p=getWindow().getAttributes();p.layoutInDisplayCutoutMode=Build.VERSION.SDK_INT>=30?WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS:WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;getWindow().setAttributes(p);}
        if(getIntent().hasExtra("port")&&getIntent().hasExtra("token")){sessionPort=getIntent().getIntExtra("port",0);sessionToken=getIntent().getStringExtra("token");}
        if(currentActivity!=null&&currentActivity!=this){currentActivity.disconnect();currentActivity.finish();}currentActivity=this;
        android.util.Log.i("KarinaMonitor","Activity created "+System.identityHashCode(this)+" session="+getIntent().hasExtra("port"));
        orient(getIntent());
        root = new FrameLayout(this);
        getWindow().setBackgroundDrawable(new android.graphics.drawable.ColorDrawable(Color.BLACK));
        if(getIntent().getBooleanExtra("texture",false)) {
            TextureView view=new TextureView(this);
            view.setSurfaceTextureListener(new TextureView.SurfaceTextureListener(){
                public void onSurfaceTextureAvailable(SurfaceTexture texture,int width,int height) {
                    outputSurface=new Surface(texture);
                    start();
                }
                public void onSurfaceTextureSizeChanged(SurfaceTexture texture,int width,int height){resize();}
                public boolean onSurfaceTextureDestroyed(SurfaceTexture texture) {
                    disconnect();
                    if(outputSurface!=null)outputSurface.release();
                    outputSurface=null;
                    return true;
                }
                public void onSurfaceTextureUpdated(SurfaceTexture texture){ }
            });
            surface=view;
        } else {
            SurfaceView view=new SurfaceView(this);
            view.getHolder().addCallback(this);
            surface=view;
        }
        root.addView(surface, new FrameLayout.LayoutParams(-1,-1,Gravity.CENTER));
        status = new TextView(this); status.setTextColor(Color.WHITE); status.setTextSize(18); status.setGravity(Gravity.CENTER); status.setBackgroundColor(0xdd181922);
        root.addView(status,new FrameLayout.LayoutParams(-1,-1));
        LinearLayout toolbar = new LinearLayout(this); toolbar.setPadding(12,4,12,4);
        Button exit = new Button(this); exit.setText(getString(R.string.disconnect)); exit.setOnClickListener(v -> leave()); toolbar.addView(exit);
        root.addView(toolbar,new FrameLayout.LayoutParams(-2,-2,Gravity.TOP|Gravity.END));
        Runnable hideToolbar=()->toolbar.setVisibility(View.GONE);toolbar.postDelayed(hideToolbar,3000);
        root.setOnTouchListener((v,event)->{toolbar.setVisibility(View.VISIBLE);toolbar.removeCallbacks(hideToolbar);toolbar.postDelayed(hideToolbar,3000);return true;});
        surface.setOnTouchListener((v,e)->touch(e));
        surface.setOnHoverListener((v,e)->stylus(e));
        surface.setOnGenericMotionListener((v,e)->stylus(e));
        root.addOnLayoutChangeListener((v,a,b,c,d,e,f,g,h)->resize());
        setContentView(root); immersive();
        show(getString(R.string.monitor_instructions));
    }
    private void orient(Intent intent) {
        orientation=intent.getIntExtra("orientation",0);
        setRequestedOrientation(orientation==2 ? ActivityInfo.SCREEN_ORIENTATION_FULL_SENSOR :
                orientation==1 ? ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT : ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE);
    }
    private void immersive() {
        if(Build.VERSION.SDK_INT>=30) {
            getWindow().setDecorFitsSystemWindows(false);
            WindowInsetsController controller=getWindow().getInsetsController();
            if(controller!=null) {
                controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                controller.hide(WindowInsets.Type.systemBars());
            }
        } else {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_FULLSCREEN |
                View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY |
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN |
                View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
        }
    }
    @Override protected void onResume() { super.onResume(); immersive(); }
    @Override public void onBackPressed() { leave(); }
    private void leave() {
        exiting=true; sessionPort=0;sessionToken=null;
        if(!connected) {finish();return;}
        synchronized(controls){controls.addFirst(new Control("exit",new byte[0],21));controls.notifyAll();}
        surface.postDelayed(()->{if(exiting)finish();},250);
    }
    private final Runnable rotation=()->{
        if(orientation!=2 || !connected)return;
        byte portrait=(byte)(getResources().getConfiguration().orientation==Configuration.ORIENTATION_PORTRAIT?1:0);
        synchronized(controls){controls.addLast(new Control("rotate",new byte[]{portrait},20));controls.notifyAll();}
    };
    @Override public void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        immersive();resize();surface.removeCallbacks(rotation);surface.postDelayed(rotation,650);
    }
    @Override public void onWindowFocusChanged(boolean focus) { super.onWindowFocusChanged(focus); if(focus) immersive(); }
    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if(!intent.hasExtra("port") || !intent.hasExtra("token"))return;
        setIntent(intent);exiting=false;started=false;
        sessionPort=intent.getIntExtra("port",0);sessionToken=intent.getStringExtra("token");
        disconnect();
        if(intent.getBooleanExtra("texture",false)!=(surface instanceof TextureView)){recreate();return;}
        orient(intent);start();
    }
    @Override protected void onStop() {
        if(!isChangingConfigurations() && connected && !exiting)leave();
        super.onStop();
    }
    @Override public void surfaceCreated(SurfaceHolder holder) { android.util.Log.i("KarinaMonitor","Surface ready "+System.identityHashCode(this)); }
    @Override public void surfaceChanged(SurfaceHolder holder,int format,int width,int height) { android.util.Log.i("KarinaMonitor","Surface size "+width+"x"+height); outputSurface=holder.getSurface();start(); }
    @Override public void surfaceDestroyed(SurfaceHolder holder) { android.util.Log.i("KarinaMonitor","Surface closed "+System.identityHashCode(this));outputSurface=null;disconnect(); }
    @Override protected void onDestroy() { disconnect();if(currentActivity==this)currentActivity=null;super.onDestroy(); }
    private void show(String text) { runOnUiThread(()->{status.setText(text); status.setVisibility(View.VISIBLE);}); }
    private void resize() {
        if(videoWidth<=0 || videoHeight<=0 || root.getWidth()<=0 || root.getHeight()<=0) return;
        double scale=Math.min((double)root.getWidth()/videoWidth,(double)root.getHeight()/videoHeight);
        FrameLayout.LayoutParams p=new FrameLayout.LayoutParams((int)(videoWidth*scale),(int)(videoHeight*scale),Gravity.CENTER);
        if(root.getWidth()-p.width<=2&&root.getHeight()-p.height<=2){p.width=root.getWidth();p.height=root.getHeight();}
        if(surface.getLayoutParams().width!=p.width || surface.getLayoutParams().height!=p.height) surface.setLayoutParams(p);
    }
    private synchronized void start() {
        if(started || exiting || isFinishing() || isDestroyed() || outputSurface==null || !outputSurface.isValid())return;
        if(receiver!=null && receiver.isAlive()) {if(!connected)surface.postDelayed(()->start(),100);return;}
        int port=sessionPort; String token=sessionToken;
        if(port<1 || port>65535 || token==null || !token.matches("[a-f0-9]{64}")) return;
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        started=true;closed=false; penEnabled=false;penUntil=0;sequence=0;decodedFrames=0;renderedFrames=0;videoClockOffsetUs=Long.MAX_VALUE; fingers.clear();
        frameFeedback=false;waitForIdr=false;skippedInput=0;
        synchronized(controls){controls.clear();feedbackPts=0;}
        receiver=new Thread(()->receive(port,token),"Karina video"); receiver.start();
    }
    private void receive(int port,String token) {
        try {
            show(getString(R.string.monitor_connecting));
            Socket connection=new Socket(); socket=connection; connection.setTcpNoDelay(true); connection.connect(new InetSocketAddress("127.0.0.1",port),6000); connection.setSoTimeout(15000);
            DataOutputStream out=new DataOutputStream(new BufferedOutputStream(connection.getOutputStream(),8192));
            out.write("MRRMN001".getBytes("US-ASCII")); out.write(token.getBytes("US-ASCII")); out.flush(); connected=true;android.util.Log.i("KarinaMonitor","Native transport connected");
            sender=new Thread(()->send(connection,out),"Karina touch"); sender.start();
            DataInputStream in=new DataInputStream(new BufferedInputStream(connection.getInputStream(),65536));
            while(!closed) {
                int length=in.readInt(); if(length<9 || length>4*1024*1024) throw new IOException(getString(R.string.invalid_packet_size));
                int type=in.readUnsignedByte(); long pts=in.readLong(); byte[] data=new byte[length-9]; in.readFully(data);
                if(type==0) {
                    JSONObject hello=new JSONObject(new String(data,"UTF-8")); videoWidth=hello.getInt("width"); videoHeight=hello.getInt("height");
                    if(videoWidth<16 || videoHeight<16 || videoWidth>8192 || videoHeight>8192) throw new IOException(getString(R.string.invalid_resolution));
                    videoFps=Math.max(1,Math.min(144,hello.optInt("fps",30)));
                    compatibility=hello.optBoolean("compatibility",false);
                    penEnabled=hello.optBoolean("pen",false);
                    frameFeedback=hello.optBoolean("frameFeedback",false);
                    sampleRate=hello.optInt("sampleRate",48000); channels=hello.optInt("channels",2); floatAudio=hello.optBoolean("floatAudio",true);
                    CountDownLatch ready=new CountDownLatch(1);
                    runOnUiThread(()->{
                        immersive();
                        WindowManager.LayoutParams p=getWindow().getAttributes();
                        p.preferredRefreshRate=videoFps;
                        getWindow().setAttributes(p);
                        resize();
                        surface.removeCallbacks(rotation);surface.postDelayed(rotation,650);
                        // Let the layout traversal finish before attaching the decoder.
                        surface.postOnAnimation(()->surface.postOnAnimation(ready::countDown));
                    });
                    if(!ready.await(3,TimeUnit.SECONDS) || outputSurface==null || !outputSurface.isValid())
                        throw new IOException(getString(R.string.monitor_retry));
                } else if(type==1) {
                    videoClockOffsetUs=Math.min(videoClockOffsetUs,System.nanoTime()/1000-pts);
                    if(decoder==null) configureDecoder(data);
                    if(decoder!=null) decode(data,pts);
                } else if(type==2) enqueueAudio(data);
                else if(type==3) throw new IOException(new String(data,"UTF-8"));
                else if(type==4) {
                    // In-order video reset. Keep the socket, audio, contacts and
                    // cumulative render counters alive across encoder restarts.
                    if(data.length!=1)throw new IOException(getString(R.string.invalid_packet_size));
                    int rate=data[0]&255;
                    if(rate!=30 && rate!=60 && rate!=90 && rate!=120 && rate!=144)
                        throw new IOException(getString(R.string.invalid_packet_size));
                    releaseDecoder();
                    videoFps=rate;
                    waitForIdr=true;
                    videoClockOffsetUs=Long.MAX_VALUE;
                    runOnUiThread(()->{
                        WindowManager.LayoutParams p=getWindow().getAttributes();
                        p.preferredRefreshRate=rate;
                        getWindow().setAttributes(p);
                    });
                }
            }
        } catch(Exception e) { if(!closed) {android.util.Log.e("KarinaMonitor","Native receiver stopped",e);show(getString(R.string.stream_stopped, e.getMessage() == null ? getString(R.string.monitor_retry) : e.getMessage()));} }
        finally { connected=false; closeSocket(); releaseMedia();runOnUiThread(()->getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)); }
    }
    private static byte[] nal(byte[] data,int type) {
        for(int i=0;i+4<data.length;i++) {
            int prefix=data[i]==0 && data[i+1]==0 && data[i+2]==1?3:data[i]==0 && data[i+1]==0 && data[i+2]==0 && data[i+3]==1?4:0;
            if(prefix==0) continue; int start=i+prefix;
            if((data[start]&31)!=type) { i=start-1; continue; }
            int end=start+1;
            for(;end+3<data.length;end++) if(data[end]==0 && data[end+1]==0 && (data[end+2]==1 || data[end+2]==0 && data[end+3]==1)) break;
            if(end+3>=data.length) end=data.length;
            return Arrays.copyOfRange(data,i,end);
        }
        return null;
    }
    private void configureDecoder(byte[] data) throws Exception {
        byte[] sps=nal(data,7),pps=nal(data,8); if(sps==null || pps==null) return;
        MediaCodecInfo selected=MonitorProbe.decoderFor(videoWidth,videoHeight,videoFps);
        MediaCodec codec=selected==null?MediaCodec.createDecoderByType("video/avc"):MediaCodec.createByCodecName(selected.getName());
        try {
            MediaFormat f=MediaFormat.createVideoFormat("video/avc",videoWidth,videoHeight);
            f.setByteBuffer("csd-0",ByteBuffer.wrap(sps)); f.setByteBuffer("csd-1",ByteBuffer.wrap(pps));
            f.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE,4*1024*1024);
            f.setInteger(MediaFormat.KEY_FRAME_RATE,videoFps);
            if(!compatibility && Build.VERSION.SDK_INT>=30 && selected!=null &&
                    selected.getCapabilitiesForType("video/avc").isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency))
                f.setInteger(MediaFormat.KEY_LOW_LATENCY,1);
            Surface destination=outputSurface;
            if(destination==null || !destination.isValid())throw new IOException(getString(R.string.monitor_retry));
            codec.configure(f,destination,null,0);
            codec.setOnFrameRenderedListener((source,pts,nanos)->{
                if(decoder!=source || !connected)return;
                synchronized(controls) {
                    if(++renderedFrames==1)status.setVisibility(View.GONE);
                    if(frameFeedback && (lastFeedback==0 || pts-lastFeedback>=1000000L)) {
                        lastFeedback=pts; feedbackPts=pts; controls.notifyAll();
                    }
                }
            },new Handler(getMainLooper()));
            codec.start();
        } catch(Exception error){codec.release();throw error;}
        lastFeedback=0;
        decoder=codec;decoderThread=new Thread(()->drainDecoder(codec),"Karina decoder");decoderThread.start();
    }
    private void decode(byte[] data,long pts) throws Exception {
        // After missing an input frame, dependent pictures cannot be decoded safely.
        // Keep receiving packets and resume at an independent picture.
        if(waitForIdr && nal(data,5)==null) {skippedInput++;return;}
        int slot=decoder.dequeueInputBuffer(150000);
        if(slot<0) {skippedInput++;waitForIdr=true;return;}
        waitForIdr=false;
        ByteBuffer b=decoder.getInputBuffer(slot);
        if(b==null || b.capacity()<data.length) throw new IOException(getString(R.string.decoder_buffer));
        b.clear();b.put(data);decoder.queueInputBuffer(slot,0,data.length,pts,0);
    }
    private void drainDecoder(MediaCodec codec) {
        try {
            MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();boolean first=true;
            long maxLagUs=Math.max(80000,3000000/videoFps);
            long lastRender=0;
            while(!closed && connected && decoder==codec) {
                // Dequeue returns as soon as a frame is available. Wait longer between empty polls.
                int output=codec.dequeueOutputBuffer(info,100000);
                while(output>=0) {
                    long pts=info.presentationTimeUs;
                    int next=codec.dequeueOutputBuffer(info,0);
                    long now=System.nanoTime();
                    // Rebase after sustained delay or clock drift. A historical
                    // minimum offset must not suppress all future frames.
                    if(next<0 && !first && now-lastRender>500000000L)
                        videoClockOffsetUs=now/1000-pts;
                    boolean render=next<0 && (first || now/1000-pts-videoClockOffsetUs<=maxLagUs);
                    codec.releaseOutputBuffer(output,render);
                    synchronized(controls){decodedFrames++;}
                    if(render){lastRender=now;first=false;}
                    output=next;
                }
            }
        } catch(Exception error) {
            if(!closed && connected && decoder==codec){android.util.Log.e("KarinaMonitor","Decoder stopped",error);closeSocket();}
        }
    }
    private void enqueueAudio(byte[] data) {
        if(sampleRate<8000 || sampleRate>192000 || channels<1 || channels>2) return;
        if(audioThread==null) { audioThread=new Thread(()->playAudio(),"Karina audio");audioThread.start(); }
        if(!audioQueue.offer(data)) {audioQueue.poll();audioQueue.offer(data);}
    }
    private void playAudio() {
        try {
            int mask=channels==1?AudioFormat.CHANNEL_OUT_MONO:AudioFormat.CHANNEL_OUT_STEREO,enc=floatAudio?AudioFormat.ENCODING_PCM_FLOAT:AudioFormat.ENCODING_PCM_16BIT;
            audio=new AudioTrack.Builder().setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build()).setAudioFormat(new AudioFormat.Builder().setSampleRate(sampleRate).setChannelMask(mask).setEncoding(enc).build()).setTransferMode(AudioTrack.MODE_STREAM).setBufferSizeInBytes(Math.max(AudioTrack.getMinBufferSize(sampleRate,mask,enc),sampleRate*channels*(floatAudio?4:2)/10)).build();audio.play();
            float[] samples=new float[0];
            while(!closed && connected) {
                byte[] data=audioQueue.take();
                if(floatAudio) {
                    FloatBuffer buffer=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN).asFloatBuffer();
                    int count=buffer.remaining();
                    if(samples.length<count) samples=new float[count];
                    buffer.get(samples,0,count);
                    audio.write(samples,0,count,AudioTrack.WRITE_BLOCKING);
                } else audio.write(data,0,data.length);
            }
        } catch(Exception ignored) { }
    }
    private void enqueue(String type, JSONObject data, int kind) throws Exception {
        synchronized(controls) {
            if(("move".equals(type) || "penMove".equals(type)) && !controls.isEmpty() && controls.peekLast().type.equals(type))
                controls.removeLast();
            if(controls.size()>=64)throw new IOException(getString(R.string.control_channel_overload));
            controls.addLast(new Control(type,data.toString().getBytes("UTF-8"),kind));controls.notifyAll();
        }
    }
    private double coordinate(float pixel,int extent) {
        return Math.max(0,Math.min(1,pixel/Math.max(1.0,extent-1.0)));
    }
    private void cancelTouch() throws Exception {
        fingers.clear();
        enqueue("cancel",new JSONObject().put("type","cancel").put("sequence",++sequence).put("points",new JSONArray()),16);
    }
    private boolean stylus(MotionEvent e) {
        if(!penEnabled || !connected)return false;
        int i=0;
        while(i<e.getPointerCount() && e.getToolType(i)!=MotionEvent.TOOL_TYPE_STYLUS &&
                e.getToolType(i)!=MotionEvent.TOOL_TYPE_ERASER)i++;
        if(i==e.getPointerCount())return false;
        try {
            if(!fingers.isEmpty())cancelTouch();
            int action=e.getActionMasked();
            penUntil=android.os.SystemClock.uptimeMillis()+450;
            boolean exit=action==MotionEvent.ACTION_HOVER_EXIT || action==MotionEvent.ACTION_CANCEL;
            boolean down=!exit && action!=MotionEvent.ACTION_HOVER_MOVE && action!=MotionEvent.ACTION_HOVER_ENTER &&
                    !(e.getActionIndex()==i && (action==MotionEvent.ACTION_UP || action==MotionEvent.ACTION_POINTER_UP)) &&
                    e.getPressure(i)>0;
            double tilt=Math.min(Math.PI/2,e.getAxisValue(MotionEvent.AXIS_TILT,i)), angle=e.getOrientation(i);
            int buttons=e.getButtonState();
            JSONObject data=new JSONObject().put("x",coordinate(e.getX(i),surface.getWidth())).put("y",coordinate(e.getY(i),surface.getHeight()))
                .put("pressure",Math.round(1024*Math.max(0,Math.min(1,e.getPressure(i)))))
                .put("tiltX",Math.round(Math.toDegrees(Math.atan(Math.tan(tilt)*Math.sin(angle)))))
                .put("tiltY",Math.round(Math.toDegrees(Math.atan(-Math.tan(tilt)*Math.cos(angle)))))
                .put("down",down).put("exit",exit).put("barrel",(buttons&MotionEvent.BUTTON_STYLUS_PRIMARY)!=0)
                .put("eraser",e.getToolType(i)==MotionEvent.TOOL_TYPE_ERASER || (buttons&MotionEvent.BUTTON_STYLUS_SECONDARY)!=0);
            enqueue(action==MotionEvent.ACTION_MOVE || action==MotionEvent.ACTION_HOVER_MOVE?"penMove":"pen",data,22);
        } catch(Exception error){disconnect();show(getString(R.string.control_interrupted));}
        return true;
    }
    private boolean touch(MotionEvent event) {
        if(!connected || stylus(event)) return true;
        if(penEnabled && android.os.SystemClock.uptimeMillis()<penUntil)return true;
        try {
            int action=event.getActionMasked(),index=event.getActionIndex(); String type;
            if(Build.VERSION.SDK_INT>=33 && (event.getFlags()&MotionEvent.FLAG_CANCELED)!=0){cancelTouch();return true;}
            if(action==MotionEvent.ACTION_DOWN || action==MotionEvent.ACTION_POINTER_DOWN) {
                if(action==MotionEvent.ACTION_DOWN && !fingers.isEmpty())cancelTouch();
                if(action==MotionEvent.ACTION_POINTER_DOWN && fingers.isEmpty())return true;
                int id=1;while(fingers.containsValue(id)) id++;if(id>10) return true;
                fingers.put(event.getPointerId(index),id);type="start";
            } else if(action==MotionEvent.ACTION_MOVE) {if(fingers.isEmpty())return true;type="move";}
            else if(action==MotionEvent.ACTION_UP || action==MotionEvent.ACTION_POINTER_UP) {if(fingers.remove(event.getPointerId(index))==null)return true;type="end";}
            else if(action==MotionEvent.ACTION_CANCEL) {fingers.clear();type="cancel";}
            else return true;
            JSONArray points=new JSONArray();
            for(int i=0;i<event.getPointerCount();i++) {
                Integer id=fingers.get(event.getPointerId(i));if(id==null) continue;
                points.put(new JSONObject().put("id",id).put("x",coordinate(event.getX(i),surface.getWidth())).put("y",coordinate(event.getY(i),surface.getHeight())));
            }
            JSONObject packet=new JSONObject().put("type",type).put("sequence",++sequence).put("generation",0).put("points",points);
            enqueue(type,packet,16);
        } catch(Exception e) { disconnect(); show(getString(R.string.control_interrupted)); }
        return true;
    }
    private void send(Socket connection,DataOutputStream out) {
        long lastStats=android.os.SystemClock.elapsedRealtime();
        try { while(!closed && connected && socket==connection) {
            Control packet;
            long feedback;
            synchronized(controls) {
                if(controls.isEmpty() && feedbackPts==0) controls.wait(750);
                if(socket!=connection) return;
                packet=controls.pollFirst();feedback=feedbackPts;feedbackPts=0;
            }
            if(packet!=null) {out.writeInt(9+packet.body.length);out.writeByte(packet.kind);out.writeLong(0);out.write(packet.body);}
            else if(feedback==0) {out.writeInt(9);out.writeByte(17);out.writeLong(0);}
            if(feedback>0) {out.writeInt(9);out.writeByte(19);out.writeLong(feedback);}
            long now=android.os.SystemClock.elapsedRealtime();
            if(now-lastStats>=1000) {
                int rendered,decoded;
                synchronized(controls){rendered=renderedFrames;decoded=decodedFrames;}
                byte[] stats=new JSONObject().put("frames",rendered).put("decoded",decoded)
                        .put("skippedInput",skippedInput).toString().getBytes("UTF-8");
                out.writeInt(9+stats.length);out.writeByte(18);out.writeLong(0);out.write(stats);lastStats=now;
            }
            out.flush();
        }} catch(Exception e) {try{connection.close();}catch(IOException ignored){}}
    }
    private void closeSocket() {try{if(socket!=null) socket.close();}catch(IOException ignored){}socket=null;}
    private void disconnect() {closed=true;connected=false;closeSocket();if(sender!=null)sender.interrupt();if(audioThread!=null)audioThread.interrupt();}
    private void releaseDecoder() {
        MediaCodec previous=decoder;
        decoder=null;
        Thread drain=decoderThread;decoderThread=null;
        if(drain!=null && drain!=Thread.currentThread()){drain.interrupt();try{drain.join(1000);}catch(InterruptedException ignored){Thread.currentThread().interrupt();}}
        if(previous!=null){
            try{previous.stop();}catch(Exception ignored){}
            try{previous.release();}catch(Exception ignored){}
        }
    }
    private void releaseMedia() {
        if(audioThread!=null)audioThread.interrupt();
        releaseDecoder();
        if(audio!=null){try{audio.pause();audio.release();}catch(Exception ignored){}audio=null;}
        audioThread=null;audioQueue.clear();
    }
}
