package com.anaglyph.npuprobe;

import android.app.Activity;
import android.graphics.Typeface;
import android.os.Bundle;
import android.widget.ScrollView;
import android.widget.TextView;

public class ProbeActivity extends Activity {
    /** Compiled in only when the ONNX Runtime package was available to the build. */
    private static final String NETWORK_STAGE = "com.anaglyph.npuprobe.OrtProbe";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        TextView text = new TextView(this);
        text.setTypeface(Typeface.MONOSPACE);
        text.setTextSize(14);
        text.setPadding(32, 32, 32, 32);
        ScrollView scroll = new ScrollView(this);
        scroll.addView(text);
        setContentView(scroll);

        Report report = new Report(line -> runOnUiThread(() -> text.append(line + "\n")));
        new Thread(() -> {
            new DeviceChecks().run(this, report);
            try {
                ((ProbeStage) Class.forName(NETWORK_STAGE).getDeclaredConstructor().newInstance()).run(this, report);
            } catch (ClassNotFoundException e) {
                report.line("network stage: not in this build (built without the ONNX Runtime package)");
            } catch (Throwable e) {
                report.failure("network stage", e);
            }
            report.line("DONE");
        }, "probe").start();
    }
}
