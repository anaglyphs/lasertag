package com.anaglyph.npuprobe;

import android.content.Context;
import android.system.Os;

import ai.onnxruntime.NodeInfo;
import ai.onnxruntime.OnnxTensor;
import ai.onnxruntime.OrtEnvironment;
import ai.onnxruntime.OrtLoggingLevel;
import ai.onnxruntime.OrtSession;
import ai.onnxruntime.TensorInfo;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.Map;
import java.util.Random;

/**
 * Runs networks through ONNX Runtime's Qualcomm provider on the NPU. A session that may not
 * fall back to the CPU only opens when the NPU took the whole network.
 */
final class OrtProbe implements ProbeStage {
    private static final String TINY_MODEL = "tiny_conv.onnx", XFEAT_MODEL = "xfeat_dense.onnx";
    private static final int WARM_UP_RUNS = 3, TIMED_RUNS = 20;

    private enum Target { CPU, NPU_ONLY, NPU_WITH_CPU_FALLBACK }

    @Override
    public void run(Context context, Report report) {
        String libraries = context.getApplicationInfo().nativeLibraryDir;
        try {
            // where the DSP looks for the skel library that runs on it
            Os.setenv("ADSP_LIBRARY_PATH", libraries + ";/vendor/lib/rfsa/adsp;/vendor/dsp/cdsp;/system/lib/rfsa/adsp;/dsp", true);
        } catch (Exception e) {
            report.failure("set ADSP_LIBRARY_PATH", e);
        }

        OrtEnvironment environment = OrtEnvironment.getEnvironment(OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING, "npuprobe");
        report.line("ONNX Runtime " + environment.getVersion() + ", providers " + OrtEnvironment.getAvailableProviders());

        boolean tinyOnCpu = time(context, report, environment, TINY_MODEL, Target.CPU);
        boolean tinyOnNpu = time(context, report, environment, TINY_MODEL, Target.NPU_ONLY);
        time(context, report, environment, XFEAT_MODEL, Target.CPU);
        boolean xfeatOnNpu = tinyOnNpu && time(context, report, environment, XFEAT_MODEL, Target.NPU_ONLY);
        boolean xfeatPartly = tinyOnNpu && !xfeatOnNpu && time(context, report, environment, XFEAT_MODEL, Target.NPU_WITH_CPU_FALLBACK);

        if (!tinyOnCpu) report.line("VERDICT: inconclusive, ONNX Runtime itself failed");
        else if (!tinyOnNpu) report.line("VERDICT: the NPU is NOT reachable from an app on this headset");
        else if (xfeatOnNpu) report.line("VERDICT: the NPU is reachable and runs all of XFeat");
        else if (xfeatPartly) report.line("VERDICT: the NPU is reachable; XFeat runs with some layers on the CPU (see logcat for which)");
        else report.line("VERDICT: the NPU is reachable; XFeat as exported does not run on it");
    }

    /** False when the session could not open or run. */
    private static boolean time(Context context, Report report, OrtEnvironment environment, String model, Target target) {
        String what = model + " on " + target;
        try (OrtSession.SessionOptions options = new OrtSession.SessionOptions()) {
            if (target != Target.CPU) {
                Map<String, String> qualcomm = new HashMap<>();
                qualcomm.put("backend_path", "libQnnHtp.so");
                // the models are float; the NPU's float path is half precision
                qualcomm.put("enable_htp_fp16_precision", "1");
                qualcomm.put("htp_performance_mode", "burst");
                options.addQnn(qualcomm);
            }
            if (target == Target.NPU_ONLY) options.addConfigEntry("session.disable_cpu_ep_fallback", "1");
            // verbose names the provider each layer went to
            if (target == Target.NPU_WITH_CPU_FALLBACK) options.setSessionLogLevel(OrtLoggingLevel.ORT_LOGGING_LEVEL_VERBOSE);

            long openStart = System.nanoTime();
            try (OrtSession session = environment.createSession(read(context, model), options)) {
                double openMs = (System.nanoTime() - openStart) / 1e6;

                String inputName = session.getInputNames().iterator().next();
                NodeInfo input = session.getInputInfo().get(inputName);
                long[] shape = ((TensorInfo) input.getInfo()).getShape();
                int length = 1;
                for (long dimension : shape) length *= (int) dimension;

                FloatBuffer values = ByteBuffer.allocateDirect(length * 4).order(ByteOrder.nativeOrder()).asFloatBuffer();
                Random random = new Random(1);
                for (int i = 0; i < length; i++) values.put(random.nextFloat());
                values.rewind();

                try (OnnxTensor tensor = OnnxTensor.createTensor(environment, values, shape)) {
                    Map<String, OnnxTensor> inputs = Collections.singletonMap(inputName, tensor);
                    for (int i = 0; i < WARM_UP_RUNS; i++) session.run(inputs).close();

                    double[] ms = new double[TIMED_RUNS];
                    for (int i = 0; i < TIMED_RUNS; i++) {
                        long start = System.nanoTime();
                        session.run(inputs).close();
                        ms[i] = (System.nanoTime() - start) / 1e6;
                    }
                    Arrays.sort(ms);
                    report.line(String.format("%s: OK, median %.2f ms, fastest %.2f ms, session opened in %.0f ms",
                            what, ms[TIMED_RUNS / 2], ms[0], openMs));
                }
            }
            return true;
        } catch (Throwable e) {
            report.failure(what, e);
            return false;
        }
    }

    private static byte[] read(Context context, String asset) throws Exception {
        try (InputStream in = context.getAssets().open(asset); ByteArrayOutputStream out = new ByteArrayOutputStream()) {
            byte[] chunk = new byte[1 << 16];
            for (int n = in.read(chunk); n > 0; n = in.read(chunk)) out.write(chunk, 0, n);
            return out.toByteArray();
        }
    }
}
