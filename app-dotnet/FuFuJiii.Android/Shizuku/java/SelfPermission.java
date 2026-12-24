package io.fufujiii.shizuku;

import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.os.Build;

/** Closed set shared by the confirmation UI and the separate UserService process. */
enum SelfPermission {
    NOTIFICATIONS("notifications", 33, "发送通知", null),
    USAGE("usageAccess", 21, "查看应用使用情况", "GET_USAGE_STATS"),
    OVERLAY("overlay", 23, "在其他应用上层显示", "SYSTEM_ALERT_WINDOW"),
    EXACT_ALARMS("exactAlarms", 31, "设置精确闹钟", "SCHEDULE_EXACT_ALARM");

    final String key;
    final int minimumSdk;
    final String label;
    private final String appOp;

    SelfPermission(String key, int minimumSdk, String label, String appOp) {
        this.key = key;
        this.minimumSdk = minimumSdk;
        this.label = label;
        this.appOp = appOp;
    }

    static SelfPermission lookup(String key) {
        for (SelfPermission permission : values()) {
            if (permission.key.equals(key)) return permission;
        }
        return null;
    }

    static boolean validBackend(int uid) { return uid == 0 || uid == 2000; }

    static int trustedUid(Context context) {
        ApplicationInfo app = context.getApplicationInfo();
        if (app == null || !ShizukuBuild.PACKAGE.equals(context.getPackageName()) ||
                !ShizukuBuild.PACKAGE.equals(app.packageName) || app.uid < 0 ||
                app.uid % 100000 < 10000 || app.uid % 100000 > 19999) {
            throw new SecurityException("unavailable");
        }
        return app.uid;
    }

    boolean supported() { return Build.VERSION.SDK_INT >= minimumSdk; }

    ProcessBuilder command(int trustedUid) {
        String user = Integer.toString(trustedUid / 100000);
        if (this == NOTIFICATIONS) {
            return new ProcessBuilder("/system/bin/pm", "grant", "--user", user,
                    ShizukuBuild.PACKAGE, "android.permission.POST_NOTIFICATIONS");
        }
        return new ProcessBuilder("/system/bin/appops", "set", "--user", user,
                ShizukuBuild.PACKAGE, appOp, "allow");
    }
}
