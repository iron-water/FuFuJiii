package io.fufujiii.shizuku;

import android.app.Activity;
import android.app.AlertDialog;
import android.app.Application;
import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Bundle;
import android.os.CancellationSignal;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.Process;
import android.os.SystemClock;
import java.lang.ref.WeakReference;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import rikka.shizuku.Shizuku;

/** Only this facade is projected into C#. Never expose Shizuku's general IPC APIs. */
public final class ShizukuBridge {
    private static final Handler MAIN = new Handler(Looper.getMainLooper());
    private static final AtomicInteger REQUEST_CODE = new AtomicInteger(0x10000);
    private static volatile Activity foreground;
    private static volatile Operation active;
    private static boolean observing;

    private ShizukuBridge() { }

    public static synchronized void observe(Context context) {
        if (observing) return;
        Application app = (Application) context.getApplicationContext();
        app.registerActivityLifecycleCallbacks(new Application.ActivityLifecycleCallbacks() {
            public void onActivityResumed(Activity a) { foreground = a; }
            public void onActivityPaused(Activity a) {
                if (foreground == a) foreground = null;
                Operation op = active;
                // The manager dialog may itself pause the Activity during requestPermission.
                if (op != null && op.activity.get() == a && op.grant) op.cancel();
            }
            public void onActivityDestroyed(Activity a) {
                if (foreground == a) foreground = null;
                Operation op = active;
                if (op != null && op.activity.get() == a) op.cancel();
            }
            public void onActivityCreated(Activity a, Bundle b) { }
            public void onActivityStarted(Activity a) { }
            public void onActivityStopped(Activity a) { }
            public void onActivitySaveInstanceState(Activity a, Bundle b) { }
        });
        Shizuku.addBinderDeadListener(ShizukuBridge::invalidate, MAIN);
        Shizuku.addBinderReceivedListener(ShizukuBridge::invalidate, MAIN);
        observing = true;
    }

    private static void invalidate() {
        Operation op = active;
        if (op != null && (op.owner != Shizuku.getBinder() || !op.owner.isBinderAlive())) op.cancel();
    }

    public static Activity foregroundActivity() { return foreground; }

    /** Absent fields mean unknown. Never infer an authorization from a failed query. */
    public static Bundle readBackend() {
        Bundle result = new Bundle();
        IBinder owner = Shizuku.getBinder();
        if (owner == null || !owner.pingBinder()) return result;
        result.putBoolean("alive", true);
        try {
            int version = Shizuku.getVersion();
            if (version >= 0) result.putInt("version", version);
            int uid = Shizuku.getUid();
            if (uid >= 0) result.putInt("uid", uid);
            if (version >= 13 && SelfPermission.validBackend(uid)) {
                result.putBoolean("granted", authorized());
            }
        } catch (RuntimeException unavailable) { result.putBoolean("error", true); }
        if (owner != Shizuku.getBinder() || !owner.pingBinder()) {
            result.clear();
            result.putBoolean("error", true);
        }
        return result;
    }

    static boolean authorized() {
        return Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED;
    }

    private static synchronized Operation begin(Activity activity, CancellationSignal signal, boolean grant) {
        if (active != null || Looper.myLooper() == Looper.getMainLooper() || activity == null ||
                activity != foreground || activity.isFinishing() || activity.isDestroyed() ||
                signal.isCanceled() || SelfPermission.trustedUid(activity) != Process.myUid()) return null;
        IBinder owner = Shizuku.getBinder();
        if (owner == null) return null;
        return active = new Operation(activity, owner, signal, grant);
    }

    public static boolean requestAuthorization(Activity activity, int requestCode, CancellationSignal signal) {
        try (Operation op = begin(activity, signal, false)) {
            if (op == null || !op.supported() || authorized() || Shizuku.shouldShowRequestPermissionRationale()) {
                return false;
            }
            // Synchronous compatibility callers only ask whether a prompt was dispatched.
            if (requestCode > 0) {
                if (requestCode > 0xffff || !op.current() || foreground != activity) return false;
                Shizuku.requestPermission(requestCode);
                return true;
            }
            int code = REQUEST_CODE.incrementAndGet();
            if (code <= 0) return false;
            CountDownLatch reply = new CountDownLatch(1);
            Shizuku.OnRequestPermissionResultListener listener = (id, ignored) -> {
                if (id == code) reply.countDown();
            };
            Shizuku.addRequestPermissionResultListener(listener, MAIN);
            try {
                if (!op.current() || foreground != activity) return false;
                Shizuku.requestPermission(code);
                return op.await(reply) && authorized();
            } finally { Shizuku.removeRequestPermissionResultListener(listener); }
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return false;
        }
    }

    public static int grantConfirmed(Activity activity, String capability, CancellationSignal signal) {
        SelfPermission permission = SelfPermission.lookup(capability);
        if (permission == null) return SelfPermissionService.REJECTED;
        if (!permission.supported()) return SelfPermissionService.UNSUPPORTED;
        try (Operation op = begin(activity, signal, true)) {
            if (op == null || !op.supported() || !authorized()) return SelfPermissionService.REJECTED;
            if (!op.confirm(permission)) return SelfPermissionService.CANCELLED;
            if (!op.supported() || !authorized()) return SelfPermissionService.REJECTED;
            return new GrantSession(op, permission).execute();
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return SelfPermissionService.CANCELLED;
        } catch (Exception unavailable) { return SelfPermissionService.FAILED; }
    }

    static final class Operation implements AutoCloseable {
        // The SDK can retain a connection until a dead backend has been cleared.
        final WeakReference<Activity> activity;
        final IBinder owner;
        final boolean grant;
        final long deadline;
        private final CancellationSignal signal;
        private volatile boolean closed;

        Operation(Activity activity, IBinder owner, CancellationSignal signal, boolean grant) {
            this.activity = new WeakReference<>(activity);
            this.owner = owner;
            this.signal = signal;
            this.grant = grant;
            deadline = SystemClock.elapsedRealtime() + (grant ? SelfPermissionService.GRANT_TIMEOUT_MS : 45000);
        }

        boolean supported() {
            return current() && Shizuku.getVersion() >= 13 && SelfPermission.validBackend(Shizuku.getUid());
        }

        boolean current() {
            return !closed && !signal.isCanceled() && SystemClock.elapsedRealtime() < deadline &&
                    (!grant || (foreground != null && foreground == activity.get())) &&
                    owner == Shizuku.getBinder() && owner.isBinderAlive();
        }

        void cancel() { closed = true; }

        boolean await(CountDownLatch latch) throws InterruptedException {
            while (current()) {
                if (latch.await(100, TimeUnit.MILLISECONDS)) return current();
            }
            return false;
        }

        boolean confirm(SelfPermission permission) throws InterruptedException {
            Activity activity = this.activity.get();
            if (activity == null) return false;
            CountDownLatch answer = new CountDownLatch(1);
            AtomicBoolean accepted = new AtomicBoolean();
            AtomicReference<AlertDialog> dialog = new AtomicReference<>();
            MAIN.post(() -> {
                if (!current() || activity.isFinishing() || activity.isDestroyed()) { answer.countDown(); return; }
                try {
                    AlertDialog prompt = new AlertDialog.Builder(activity)
                            .setTitle("确认通过 Shizuku 开启权限")
                            .setMessage("仅为 FuFuJiii（" + ShizukuBuild.PACKAGE + "）开启“" + permission.label + "”。")
                            .setNegativeButton("取消", null)
                            .setPositiveButton("确认开启", (d, which) -> accepted.set(current()))
                            .setOnDismissListener(d -> answer.countDown()).create();
                    dialog.set(prompt);
                    prompt.show();
                    prompt.getButton(AlertDialog.BUTTON_POSITIVE).setFilterTouchesWhenObscured(true);
                } catch (RuntimeException unavailable) { answer.countDown(); }
            });
            try { return await(answer) && accepted.get(); }
            finally {
                MAIN.post(() -> {
                    AlertDialog prompt = dialog.getAndSet(null);
                    if (prompt != null && prompt.isShowing() && !activity.isDestroyed()) prompt.dismiss();
                });
            }
        }

        @Override public void close() {
            closed = true;
            synchronized (ShizukuBridge.class) { if (active == this) active = null; }
        }
    }
}
