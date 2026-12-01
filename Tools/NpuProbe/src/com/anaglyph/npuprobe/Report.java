package com.anaglyph.npuprobe;

import android.util.Log;

/** Every finding goes to logcat as it is found, so a native crash loses nothing. */
final class Report {
    interface Listener {
        void onLine(String line);
    }

    static final String TAG = "NpuProbe";
    private final Listener listener;

    Report(Listener listener) {
        this.listener = listener;
    }

    void line(String text) {
        Log.i(TAG, text);
        listener.onLine(text);
    }

    void failure(String what, Throwable cause) {
        String message = cause.getMessage();
        line(what + ": FAILED: " + cause.getClass().getSimpleName() + (message == null ? "" : ": " + message.trim()));
    }
}
