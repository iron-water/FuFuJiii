package io.fufujiii.shizuku;

import android.content.ComponentName;
import android.content.ServiceConnection;
import android.os.Binder;
import android.os.IBinder;
import android.os.Process;
import android.os.RemoteException;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import rikka.shizuku.Shizuku;

/** One confirmed action owns one connection and one non-daemon service. */
final class GrantSession implements ServiceConnection {
    private final ShizukuBridge.Operation op;
    private final SelfPermission permission;
    private final String id = UUID.randomUUID().toString();
    private final CountDownLatch connected = new CountDownLatch(1);
    private final CountDownLatch completed = new CountDownLatch(1);
    private final AtomicReference<IBinder> remote = new AtomicReference<>();
    private final AtomicInteger status = new AtomicInteger(-1);
    private final IBinder.DeathRecipient death;
    private final Shizuku.UserServiceArgs args;
    private final int backendUid;

    GrantSession(ShizukuBridge.Operation op, SelfPermission permission) {
        this.op = op;
        this.permission = permission;
        backendUid = Shizuku.getUid();
        death = op::cancel;
        ComponentName component = new ComponentName(ShizukuBuild.PACKAGE, SelfPermissionService.class.getName());
        args = new Shizuku.UserServiceArgs(component)
                .daemon(false).version(1).processNameSuffix("self_permissions")
                .tag("fufujiii-self-permissions-v1-" + Process.myUid() + "-" + id);
    }

    @Override public void onServiceConnected(ComponentName name, IBinder binder) {
        if (binder == null) op.cancel();
        else if (op.current()) remote.compareAndSet(null, binder);
        connected.countDown();
    }

    @Override public void onServiceDisconnected(ComponentName name) {
        if (status.get() < 0) op.cancel();
    }

    private final IGrantResult callback = new IGrantResult.Stub() {
        @Override public void onComplete(String operationId, int code) {
            if (Binder.getCallingUid() != backendUid || !id.equals(operationId) || !op.current()) return;
            int checked = code >= SelfPermissionService.OK && code <= SelfPermissionService.CANCELLED
                    ? code : SelfPermissionService.FAILED;
            if (status.compareAndSet(-1, checked)) completed.countDown();
        }
    };

    int execute() throws RemoteException, InterruptedException {
        if (!op.current() || !SelfPermission.validBackend(backendUid)) return SelfPermissionService.REJECTED;
        ISelfPermissionService service = null;
        try {
            Shizuku.bindUserService(args, this);
            if (!op.await(connected)) return SelfPermissionService.CANCELLED;
            IBinder binder = remote.get();
            if (binder == null || !binder.pingBinder()) return SelfPermissionService.FAILED;
            binder.linkToDeath(death, 0);
            service = ISelfPermissionService.Stub.asInterface(binder);
            if (!ShizukuBridge.authorized() || !op.current()) return SelfPermissionService.REJECTED;
            service.grant(permission.key, id, op.deadline, callback);
            return op.await(completed) ? status.get() : SelfPermissionService.CANCELLED;
        } finally {
            op.cancel();
            if (service != null) {
                try { service.cancel(id); } catch (Exception ignored) { }
                try { service.asBinder().unlinkToDeath(death, 0); } catch (RuntimeException ignored) { }
            }
            // Never send a stale destroy to a different backend. Also release the local connection.
            if (op.owner == Shizuku.getBinder() && op.owner.isBinderAlive()) {
                try { Shizuku.unbindUserService(args, this, true); } catch (RuntimeException ignored) { }
            }
            try { Shizuku.unbindUserService(args, this, false); } catch (RuntimeException ignored) { }
        }
    }
}
