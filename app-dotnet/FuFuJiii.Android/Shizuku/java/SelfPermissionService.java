package io.fufujiii.shizuku;

import android.content.Context;
import android.os.Binder;
import android.os.IBinder;
import android.os.Process;
import android.os.RemoteException;
import android.os.SystemClock;
import java.io.IOException;
import java.io.InputStream;
import java.util.UUID;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/** A single-use Shizuku v13 UserService. No manifest service or no-arg fallback. */
public final class SelfPermissionService extends ISelfPermissionService.Stub {
    static final int OK = 0, FAILED = 1, TIMEOUT = 2, UNSUPPORTED = 3, REJECTED = 4, CANCELLED = 5;
    static final long GRANT_TIMEOUT_MS = 20000;
    private static final long COMMAND_TIMEOUT_MS = 6000;
    private static final int OUTPUT_LIMIT = 64 * 1024;
    private final int ownerUid;
    private boolean used;
    private boolean stopped;
    private String activeId;
    private java.lang.Process process;

    public SelfPermissionService(Context context) {
        ownerUid = SelfPermission.trustedUid(context);
        if (!SelfPermission.validBackend(Process.myUid())) throw new SecurityException("unavailable");
    }

    private boolean isOwner() {
        return Binder.getCallingUid() == ownerUid && SelfPermission.validBackend(Process.myUid());
    }

    private static boolean validId(String id) {
        try { return id != null && id.length() == 36 && UUID.fromString(id).toString().equals(id); }
        catch (IllegalArgumentException badId) { return false; }
    }

    private synchronized boolean admit(String id, long deadline) {
        long now = SystemClock.elapsedRealtime();
        if (used || stopped || deadline <= now || deadline - now > GRANT_TIMEOUT_MS) return false;
        used = true;
        activeId = id;
        return true;
    }

    @Override public void grant(String key, String id, long deadline, IGrantResult result) {
        if (result == null || !isOwner()) return;
        SelfPermission permission = SelfPermission.lookup(key);
        if (permission == null || !validId(id) || !admit(id, deadline)) {
            reply(result, validId(id) ? id : "", REJECTED);
            return;
        }
        IBinder client = result.asBinder();
        IBinder.DeathRecipient death = this::stop;
        try {
            client.linkToDeath(death, 0);
            new Thread(() -> {
                int status;
                try { status = permission.supported() ? run(permission, deadline) : UNSUPPORTED; }
                catch (Exception error) { status = FAILED; }
                finally {
                    stop();
                    unlink(client, death);
                }
                reply(result, id, status);
            }, "fufujiii-self-permission").start();
        } catch (Exception unavailable) {
            stop();
            unlink(client, death);
            reply(result, id, FAILED);
        }
    }

    @Override public synchronized void cancel(String id) {
        if (!isOwner() || !validId(id)) return;
        // A cancel can arrive before the queued one-way grant.
        if (activeId == null || activeId.equals(id)) stop();
    }

    @Override public void destroy() {
        int caller = Binder.getCallingUid();
        if (!SelfPermission.validBackend(caller) && !isOwner()) throw new SecurityException("unavailable");
        stop();
        System.exit(0); // Only this dedicated non-daemon UserService process.
    }

    private synchronized void stop() {
        stopped = true;
        if (process != null) process.destroyForcibly();
    }

    private int run(SelfPermission permission, long deadline) throws Exception {
        final java.lang.Process child;
        long end = Math.min(deadline, SystemClock.elapsedRealtime() + COMMAND_TIMEOUT_MS);
        synchronized (this) {
            if (stopped) return CANCELLED;
            if (SystemClock.elapsedRealtime() >= end) return TIMEOUT;
            child = process = permission.command(ownerUid).redirectErrorStream(true).start();
        }
        AtomicBoolean outputFailed = new AtomicBoolean();
        try (InputStream output = child.getInputStream()) {
            child.getOutputStream().close();
            Thread drain = new Thread(() -> {
                try {
                    byte[] buffer = new byte[4096];
                    int count, total = 0;
                    while ((count = output.read(buffer)) != -1) {
                        total += count;
                        if (total > OUTPUT_LIMIT) throw new IOException();
                    }
                } catch (IOException error) {
                    outputFailed.set(true);
                    child.destroyForcibly();
                }
            }, "fufujiii-discard-output");
            drain.setDaemon(true);
            drain.start();
            long remaining = end - SystemClock.elapsedRealtime();
            if (remaining <= 0 || !child.waitFor(remaining, TimeUnit.MILLISECONDS)) return TIMEOUT;
            drain.join(200);
            synchronized (this) {
                if (stopped) return CANCELLED;
                if (SystemClock.elapsedRealtime() >= end) return TIMEOUT;
                return !drain.isAlive() && !outputFailed.get() && child.exitValue() == 0 ? OK : FAILED;
            }
        } finally {
            child.destroyForcibly();
            child.waitFor(200, TimeUnit.MILLISECONDS);
            synchronized (this) { process = null; }
        }
    }

    private static void unlink(IBinder client, IBinder.DeathRecipient death) {
        try { client.unlinkToDeath(death, 0); } catch (RuntimeException ignored) { }
    }

    private static void reply(IGrantResult result, String id, int status) {
        try { result.onComplete(id, status); } catch (RemoteException ignored) { }
    }
}
