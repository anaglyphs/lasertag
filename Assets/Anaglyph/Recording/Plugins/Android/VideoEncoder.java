package com.anaglyph.recording;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.content.SharedPreferences;
import android.database.Cursor;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Matrix;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.media.MediaMuxer;
import android.net.Uri;
import android.os.Bundle;
import android.os.Environment;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.provider.MediaStore;
import android.util.Log;
import android.view.Surface;

import java.io.File;
import java.nio.ByteBuffer;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;

/** One recording into a pending H.264 movie, with an AAC track per live audio stream. */
public final class VideoEncoder {
    private static final String TAG = "AnaglyphVideoEncoder";

    // matches Anaglyph.Recording.VideoEncoderState
    private static final int IDLE = 0, RECORDING = 1, FINISHING = 2, SAVED = 3, FAILED = 4;
    // streams; the audio ones match Anaglyph.Recording.AudioTrack
    private static final int VIDEO = 0, GAME_AUDIO = 1, MICROPHONE = 2, STREAMS = 3;

    // bits per pixel per frame; 1080p at 30 fps comes to about 12 Mbit/s
    private static final double VIDEO_BITS_PER_PIXEL = 0.2;
    // AAC refuses more bits than a low sample rate can carry; two per sample suits every rate
    private static final int AUDIO_BITS_PER_SAMPLE_PER_CHANNEL = 2;
    private static final int KEY_FRAME_SECONDS = 1;
    private static final long WAIT_MICROS = 10000;
    private static final int CODEC_TIMEOUT_MS = 5000;
    private static final int TRACK_WAIT_MS = 2000;
    private static final int MAX_UNRETURNED_FRAMES = 120;
    private static final int MAX_HELD_BYTES = 8 << 20;
    private static final int MAX_QUEUED_AUDIO_BYTES = 2 << 20;
    private static final String PENDING_MOVIES = "anaglyph.pending-movies";
    private static final AtomicBoolean retrying = new AtomicBoolean();
    private static final String FOLDER = Environment.DIRECTORY_MOVIES + "/Lasertag";

    private static final class Packet {
        int stream;
        ByteBuffer data;
        MediaCodec.BufferInfo info;
    }

    private final Context context;
    private volatile int state = IDLE;
    private volatile String error = "";

    private HandlerThread thread;
    private Handler handler;
    private String name;
    private Uri item;
    private volatile boolean finalizing;
    private volatile int activeAudio, heardAudio;
    private long firstPacketAt;
    private int heldBytes;
    private final AtomicInteger queuedAudioBytes = new AtomicInteger();
    private final boolean[] submitted = new boolean[STREAMS];
    private final long[] audioEndMicros = new long[STREAMS];
    private final MediaCodec[] codecs = new MediaCodec[STREAMS];
    private final MediaFormat[] formats = new MediaFormat[STREAMS];
    private final int[] tracks = new int[STREAMS];
    private final long[] lastMicros = new long[STREAMS];
    private final int[] sampleRates = new int[STREAMS], channelCounts = new int[STREAMS];
    private Surface surface;
    private MediaMuxer muxer;
    private boolean muxing, videoWritten;
    private final ArrayList<Packet> heldUntilMuxing = new ArrayList<>();
    private final ArrayDeque<Long> drawnFrameMicros = new ArrayDeque<>();
    private Bitmap frame;
    private final Matrix bottomRowFirst = new Matrix();
    private final AtomicBoolean frameFree = new AtomicBoolean(true);

    public VideoEncoder(Context context) {
        this.context = context.getApplicationContext();
    }

    public int getState() { return finalizing ? FINISHING : state; }
    public String getError() { return error; }

    public boolean begin(String path, int width, int height, int framesPerSecond, int sampleRate, int channels,
                         int microphoneSampleRate, int microphoneChannels) {
        if (state != IDLE) return false;
        try {
            name = new File(path).getName();

            MediaFormat videoRequest = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height);
            videoRequest.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            videoRequest.setInteger(MediaFormat.KEY_BIT_RATE, (int) (width * (double) height * framesPerSecond * VIDEO_BITS_PER_PIXEL));
            videoRequest.setInteger(MediaFormat.KEY_FRAME_RATE, framesPerSecond);
            videoRequest.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, KEY_FRAME_SECONDS);
            MediaCodec video = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
            codecs[VIDEO] = video;
            video.configure(videoRequest, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            surface = video.createInputSurface();
            video.start();

            if (sampleRate > 0) startAudioEncoder(GAME_AUDIO, sampleRate, channels);
            if (microphoneSampleRate > 0) {
                try {
                    startAudioEncoder(MICROPHONE, microphoneSampleRate, microphoneChannels);
                } catch (Exception e) {
                    Log.w(TAG, "recording without the microphone", e);
                    releaseCodec(MICROPHONE);
                }
            }

            for (int stream = 0; stream < STREAMS; stream++) {
                tracks[stream] = -1;
                lastMicros[stream] = -1;
            }

            frame = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
            frame.setHasAlpha(false);
            bottomRowFirst.setScale(1, -1);
            bottomRowFirst.postTranslate(0, height);

            thread = new HandlerThread(TAG);
            thread.start();
            handler = new Handler(thread.getLooper());
            state = RECORDING;
            return true;
        } catch (Exception e) {
            fail(e);
            release();
            if (thread != null) thread.quitSafely();
            return false;
        }
    }

    private void startAudioEncoder(int stream, int sampleRate, int channels) throws Exception {
        sampleRates[stream] = sampleRate;
        channelCounts[stream] = channels;
        MediaFormat request = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_AAC, sampleRate, channels);
        request.setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC);
        request.setInteger(MediaFormat.KEY_BIT_RATE, AUDIO_BITS_PER_SAMPLE_PER_CHANNEL * sampleRate * channels);
        MediaCodec codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC);
        codecs[stream] = codec;
        codec.configure(request, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
        codec.start();
        activeAudio |= 1 << stream;
    }

    public boolean canAcceptVideo() { return state == RECORDING && frameFree.get(); }

    public boolean hasAudio(int stream) { return (activeAudio & (1 << stream)) != 0; }

    // The direct buffers belong to Unity only until these calls return.
    public boolean appendVideo(ByteBuffer rgba, long micros) {
        if (state != RECORDING || !frameFree.compareAndSet(true, false)) return false;
        try {
            rgba.rewind();
            frame.copyPixelsFromBuffer(rgba);
            if (!handler.post(() -> {
                try {
                    if (state == FAILED) return;
                    drain(VIDEO, false);
                    if (drawnFrameMicros.size() >= MAX_UNRETURNED_FRAMES) throw new IllegalStateException("The video encoder stopped producing frames");
                    Canvas canvas = surface.lockHardwareCanvas();
                    try {
                        canvas.drawBitmap(frame, bottomRowFirst, null);
                    } finally {
                        surface.unlockCanvasAndPost(canvas);
                    }
                    drawnFrameMicros.add(micros);
                    drain(VIDEO, false);
                    if (!muxing) {
                        for (int i = GAME_AUDIO; i < STREAMS; i++)
                            if (submitted[i] && formats[i] == null && codecs[i] != null) drain(i, false);
                    }
                } catch (Exception e) {
                    fail(e);
                } finally {
                    frameFree.set(true);
                }
            })) throw new IllegalStateException("The video encoder stopped");
            return true;
        } catch (Exception e) {
            frameFree.set(true);
            fail(e);
            return false;
        }
    }

    public void appendAudio(int stream, ByteBuffer samples, int byteCount, long micros) {
        if (state != RECORDING || !hasAudio(stream) || byteCount <= 0) return;
        if (queuedAudioBytes.get() + byteCount > MAX_QUEUED_AUDIO_BYTES) {
            error = "The device fell behind and stopped recording early.";
            Log.w(TAG, error);
            finish();
            return;
        }

        try {
            byte[] copy = new byte[byteCount];
            samples.rewind();
            samples.get(copy);
            heardAudio |= 1 << stream;
            queuedAudioBytes.addAndGet(byteCount);
            if (!handler.post(() -> {
                try {
                    if (state == FAILED || codecs[stream] == null) return;
                    encodeAudio(stream, copy, micros);
                } catch (Exception e) {
                    fail(e);
                } finally {
                    queuedAudioBytes.addAndGet(-byteCount);
                }
            })) throw new IllegalStateException("The audio encoder stopped");
        } catch (Exception e) {
            fail(e);
        }
    }

    private int audioBuffer(int stream) throws Exception {
        long deadline = SystemClock.elapsedRealtime() + CODEC_TIMEOUT_MS;
        do {
            int index = codecs[stream].dequeueInputBuffer(WAIT_MICROS);
            if (index >= 0) return index;
            drain(stream, false);
        } while (SystemClock.elapsedRealtime() < deadline);
        throw new IllegalStateException("The audio encoder stopped accepting samples");
    }

    private void encodeAudio(int stream, byte[] samples, long micros) throws Exception {
        MediaCodec audio = codecs[stream];
        int bytesPerFrame = 2 * channelCounts[stream];
        int offset = 0;
        while (offset < samples.length) {
            int index = audioBuffer(stream);
            ByteBuffer input = audio.getInputBuffer(index);
            input.clear();
            int count = Math.min(samples.length - offset, input.capacity());
            count -= count % bytesPerFrame;
            if (count <= 0) throw new IllegalStateException("The audio buffer cannot hold one sample");
            input.put(samples, offset, count);
            audio.queueInputBuffer(index, 0, count, micros + 1000000L * (offset / bytesPerFrame) / sampleRates[stream], 0);
            offset += count;
            submitted[stream] = true;
            audioEndMicros[stream] = micros + 1000000L * (offset / bytesPerFrame) / sampleRates[stream];
            drain(stream, false);
        }
    }

    // Close admission now. Work accepted before this point drains in handler order.
    public synchronized void finish() {
        if (finalizing || handler == null) return;
        finalizing = true;
        if (state == RECORDING) state = FINISHING;
        if (!handler.post(this::finishOnWorker)) {
            fail(new IllegalStateException("The recorder stopped"));
            finalizing = false;
        }
    }

    private void finishOnWorker() {
        try {
            if (finishMovie()) publish();
        } catch (Exception e) {
            fail(e);
        } finally {
            thread.quitSafely();
            handler = null;
            finalizing = false;
        }
    }

    private boolean finishMovie() throws Exception {
        boolean completed = false;
        try {
            if (state != FAILED) {
                for (int stream = VIDEO; stream < STREAMS; stream++) {
                    try {
                        if (stream == VIDEO) {
                            codecs[VIDEO].signalEndOfInputStream();
                            drain(VIDEO, true);
                        } else endAudio(stream);
                    } catch (Exception e) {
                        fail(e);
                        if (!muxing) break;
                    }
                }
                if (!muxing && state != FAILED) startMuxing();
            }
            // A codec can fail after the muxer has enough to finalize a shorter clip.
            if (!muxing) return false;
            muxer.stop();
            completed = videoWritten;
            if (!completed) fail(new IllegalStateException("No video frames were recorded"));
            return completed;
        } finally {
            release();
            if (!completed) discardIncomplete();
        }
    }

    private void endAudio(int stream) throws Exception {
        MediaCodec audio = codecs[stream];
        if (audio == null || !submitted[stream]) return;
        int index = audioBuffer(stream);
        audio.queueInputBuffer(index, 0, 0, audioEndMicros[stream], MediaCodec.BUFFER_FLAG_END_OF_STREAM);
        drain(stream, true);
    }

    private void drain(int stream, boolean untilEnd) throws Exception {
        MediaCodec codec = codecs[stream];
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        long deadline = SystemClock.elapsedRealtime() + CODEC_TIMEOUT_MS;
        while (SystemClock.elapsedRealtime() < deadline) {
            int index = codec.dequeueOutputBuffer(info, untilEnd ? WAIT_MICROS : 0);
            if (index == MediaCodec.INFO_TRY_AGAIN_LATER) {
                if (!untilEnd) return;
                continue;
            }
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                formats[stream] = codec.getOutputFormat();
                continue;
            }
            if (index < 0) continue;

            try {
                boolean setup = (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
                if (!setup && info.size > 0) {
                    // Video time is when Unity drew it, not when it reached the codec.
                    if (stream == VIDEO) {
                        Long drawn = drawnFrameMicros.poll();
                        info.presentationTimeUs = drawn != null ? drawn : 0;
                    }
                    info.presentationTimeUs = Math.max(info.presentationTimeUs, lastMicros[stream] + 1);
                    lastMicros[stream] = info.presentationTimeUs;
                    if (formats[stream] == null) formats[stream] = codec.getOutputFormat(index);
                    ByteBuffer data = codec.getOutputBuffer(index);
                    data.position(info.offset);
                    data.limit(info.offset + info.size);
                    write(stream, data, info);
                }
                if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) return;
            } finally {
                codec.releaseOutputBuffer(index, false);
            }
        }
        throw new IllegalStateException("The encoder did not finish its output");
    }

    private void write(int stream, ByteBuffer data, MediaCodec.BufferInfo info) throws Exception {
        if (!muxing) {
            long now = SystemClock.elapsedRealtime();
            if (heldUntilMuxing.isEmpty()) firstPacketAt = now;
            boolean full = info.size > MAX_HELD_BYTES - heldBytes;
            boolean timedOut = state == RECORDING && now - firstPacketAt >= TRACK_WAIT_MS && !waitingForFirstInput();
            if (readyToMux() || full || timedOut) startMuxing();
        }

        if (muxing) {
            writeSample(stream, data, info);
            return;
        }
        Packet packet = new Packet();
        packet.stream = stream;
        packet.data = ByteBuffer.allocate(info.size);
        packet.data.put(data);
        packet.data.flip();
        packet.info = new MediaCodec.BufferInfo();
        packet.info.set(0, info.size, info.presentationTimeUs, info.flags);
        heldUntilMuxing.add(packet);
        heldBytes += info.size;
    }

    private void writeSample(int stream, ByteBuffer data, MediaCodec.BufferInfo info) {
        if (tracks[stream] < 0) return;
        muxer.writeSampleData(tracks[stream], data, info);
        if (stream == VIDEO) videoWritten = true;
    }

    private boolean waitingForFirstInput() {
        // A delayed draw can reach the deadline just ahead of the first queued PCM.
        for (int stream = GAME_AUDIO; stream < STREAMS; stream++)
            if (!submitted[stream] && (heardAudio & (1 << stream)) != 0) return true;
        return false;
    }

    private boolean readyToMux() {
        if (lastMicros[VIDEO] < 0) return false;
        for (int stream = GAME_AUDIO; stream < STREAMS; stream++)
            if (codecs[stream] != null && (!submitted[stream] || formats[stream] == null)) return false;
        return true;
    }

    private void startMuxing() throws Exception {
        if (formats[VIDEO] == null || lastMicros[VIDEO] < 0)
            throw new IllegalStateException("No video frames were recorded");
        openMovie();
        tracks[VIDEO] = muxer.addTrack(formats[VIDEO]);
        for (int stream = GAME_AUDIO; stream < STREAMS; stream++) {
            if (submitted[stream] && formats[stream] != null) tracks[stream] = muxer.addTrack(formats[stream]);
            else releaseCodec(stream);
        }
        muxer.start();
        muxing = true;
        for (Packet packet : heldUntilMuxing) writeSample(packet.stream, packet.data, packet.info);
        heldUntilMuxing.clear();
        heldBytes = 0;
    }

    private void openMovie() throws Exception {
        ContentResolver resolver = context.getContentResolver();
        ContentValues values = new ContentValues();
        values.put(MediaStore.Video.Media.DISPLAY_NAME, name);
        values.put(MediaStore.Video.Media.MIME_TYPE, "video/mp4");
        values.put(MediaStore.Video.Media.RELATIVE_PATH, FOLDER);
        values.put(MediaStore.Video.Media.IS_PENDING, 1);
        item = resolver.insert(MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY), values);
        if (item == null) throw new IllegalStateException("The device refused the video");
        // MediaMuxer duplicates the descriptor. The pending movie is the only copy.
        try (ParcelFileDescriptor output = resolver.openFileDescriptor(item, "rw")) {
            if (output == null) throw new IllegalStateException("The device could not open the video");
            muxer = new MediaMuxer(output.getFileDescriptor(), MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4);
        }
    }

    private void discardIncomplete() {
        if (item == null) return;
        try {
            context.getContentResolver().delete(item, null, null);
        } catch (Exception e) {
            Log.w(TAG, "Could not remove the unfinished video", e);
        }
    }

    private void publish() {
        SharedPreferences pending = context.getSharedPreferences(PENDING_MOVIES, Context.MODE_PRIVATE);
        String key = item.toString();
        if (!pending.edit().putString(key, name).commit())
            Log.w(TAG, "Could not persist the pending movie " + key);
        if (state == FAILED) {
            error += "\nReopen camera mode to add the partial video to Movies.";
            return;
        }
        if (!publish(context, pending, key))
            throw new IllegalStateException("Movies did not confirm the save. Reopen camera mode to retry.");
        state = SAVED;
    }

    private static boolean publish(Context context, SharedPreferences pending, String key) {
        try {
            ContentValues values = new ContentValues();
            values.put(MediaStore.Video.Media.IS_PENDING, 0);
            if (context.getContentResolver().update(Uri.parse(key), values, null, null) != 1) {
                Log.w(TAG, "The device did not publish " + key);
                return false;
            }
            pending.edit().remove(key).apply();
            return true;
        } catch (Exception e) {
            Log.w(TAG, "Could not publish " + key, e);
            return false;
        }
    }

    // Retry the same completed MediaStore entries once per camera-mode visit.
    public static void retryPending(Context activity) {
        if (!retrying.compareAndSet(false, true)) return;
        Context app = activity.getApplicationContext();
        new Thread(() -> {
            try {
                SharedPreferences pending = app.getSharedPreferences(PENDING_MOVIES, Context.MODE_PRIVATE);
                for (String key : pending.getAll().keySet()) retryMovie(app, pending, key);
            } finally {
                retrying.set(false);
            }
        }, TAG + "-publish").start();
    }

    private static void retryMovie(Context context, SharedPreferences pending, String key) {
        String name = pending.getString(key, null);
        if (name == null) return;
        String[] columns = { MediaStore.Video.Media.DISPLAY_NAME, MediaStore.Video.Media.IS_PENDING };
        Bundle query = new Bundle();
        query.putInt(MediaStore.QUERY_ARG_MATCH_PENDING, MediaStore.MATCH_INCLUDE);
        try (Cursor row = context.getContentResolver().query(Uri.parse(key), columns, query, null)) {
            if (row == null) return;
            if (!row.moveToFirst() || row.getInt(1) == 0 || !row.getString(0).endsWith(name)) {
                pending.edit().remove(key).apply();
                return;
            }
        } catch (Exception e) {
            Log.w(TAG, "Could not inspect " + key, e);
            return;
        }
        publish(context, pending, key);
    }

    private void release() {
        for (int stream = 0; stream < STREAMS; stream++) releaseCodec(stream);
        try { if (surface != null) surface.release(); } catch (Exception ignored) { }
        try { if (muxer != null) muxer.release(); } catch (Exception ignored) { }
        if (frame != null) frame.recycle();
        surface = null;
        muxer = null;
        frame = null;
        heldUntilMuxing.clear();
        drawnFrameMicros.clear();
    }

    private void releaseCodec(int stream) {
        MediaCodec codec = codecs[stream];
        if (codec == null) return;
        activeAudio &= ~(1 << stream);
        codecs[stream] = null;
        try { codec.stop(); } catch (Exception ignored) { }
        try { codec.release(); } catch (Exception ignored) { }
    }

    private synchronized void fail(Exception e) {
        if (state == FAILED) return;
        Log.e(TAG, "recording failed", e);
        error = e.getMessage() != null ? e.getMessage() : e.toString();
        state = FAILED;
    }
}
