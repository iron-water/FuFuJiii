package com.mindful.android.shizuku;

import com.mindful.android.shizuku.IShizukuGrantCallback;

interface IShizukuPermissionService {
    // Official reserved destroy transaction: FIRST_CALL_TRANSACTION + 16777114.
    void destroy() = 16777114;
    oneway void grant(String capability, String operationId, long deadlineElapsedMs, IShizukuGrantCallback callback) = 1;
    oneway void cancel(String operationId) = 2;
}
