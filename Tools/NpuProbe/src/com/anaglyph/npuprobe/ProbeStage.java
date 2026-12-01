package com.anaglyph.npuprobe;

import android.content.Context;

interface ProbeStage {
    void run(Context context, Report report);
}
