package com.anaglyph.npuprobe;

import android.content.Context;
import android.os.Build;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileReader;

/** What the headset exposes of the DSP to an ordinary app, without any Qualcomm library. */
final class DeviceChecks implements ProbeStage {
    private static final String DSP_CALL_LIBRARY = "libcdsprpc.so";

    private static final String[] DSP_DEVICE_NODES = {
        "/dev/fastrpc-cdsp", "/dev/fastrpc-cdsp-secure", "/dev/adsprpc-smd", "/dev/adsprpc-smd-secure",
    };

    private static final String[] VENDOR_LIBRARY_DIRECTORIES = {
        "/vendor/lib64", "/vendor/lib/rfsa/adsp", "/vendor/dsp/cdsp", "/vendor/lib/rfsa/dsp",
    };

    @Override
    public void run(Context context, Report report) {
        report.line("device: " + Build.MANUFACTURER + " " + Build.MODEL + ", Android API " + Build.VERSION.SDK_INT
                + ", build " + Build.DISPLAY);
        if (Build.VERSION.SDK_INT >= 31) report.line("chip: " + Build.SOC_MANUFACTURER + " " + Build.SOC_MODEL);
        report.line("board: " + Build.BOARD + ", hardware " + Build.HARDWARE);

        File vendorLibrary = new File("/vendor/lib64/" + DSP_CALL_LIBRARY);
        report.line(vendorLibrary + ": " + describe(vendorLibrary));
        reportPublicLibraryLists(report);

        try {
            System.load(vendorLibrary.getPath());
            report.line("load " + DSP_CALL_LIBRARY + ": OK");
        } catch (Throwable e) {
            report.failure("load " + DSP_CALL_LIBRARY, e);
        }

        for (String node : DSP_DEVICE_NODES) report.line(node + ": " + describe(new File(node)));
        for (String directory : VENDOR_LIBRARY_DIRECTORIES) reportQualcommLibraries(report, new File(directory));
    }

    private static String describe(File file) {
        if (!file.exists()) return "not visible";
        return "exists" + (file.canRead() ? ", readable" : ", not readable") + (file.canWrite() ? ", writable" : "");
    }

    /** Vendor libraries an app may load are named in these lists. */
    private static void reportPublicLibraryLists(Report report) {
        File[] lists = new File("/vendor/etc").listFiles((directory, name) -> name.startsWith("public.libraries"));
        if (lists == null || lists.length == 0) {
            report.line("/vendor/etc/public.libraries*.txt: not visible");
            return;
        }

        for (File list : lists) {
            boolean named = false;
            try (BufferedReader reader = new BufferedReader(new FileReader(list))) {
                for (String line = reader.readLine(); line != null; line = reader.readLine())
                    if (line.contains("cdsprpc")) named = true;
                report.line(list + ": " + (named ? "names " : "does not name ") + DSP_CALL_LIBRARY);
            } catch (Exception e) {
                report.failure("read " + list, e);
            }
        }
    }

    private static void reportQualcommLibraries(Report report, File directory) {
        String[] names = directory.list((d, name) -> name.contains("Qnn") || name.contains("SNPE") || name.contains("snpe"));
        if (names == null) report.line(directory + ": not listable");
        else report.line(directory + ": " + (names.length == 0 ? "no Qualcomm AI libraries" : String.join(", ", names)));
    }
}
