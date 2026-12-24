package com.mindful.android.shizuku;

// Only an opaque operation id and fixed result code; never command output.
oneway interface IShizukuGrantCallback {
    void onComplete(String operationId, int status);
}
