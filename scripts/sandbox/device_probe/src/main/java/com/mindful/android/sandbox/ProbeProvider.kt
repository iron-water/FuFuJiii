package com.mindful.android.sandbox

import android.content.ContentProvider
import android.content.ContentValues
import android.database.Cursor
import android.net.Uri
import android.os.Binder
import android.os.Bundle
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** Independent UID, fixed benign suite, shell-only. Never installed as the product package. */
class ProbeProvider : ContentProvider() {
    @Volatile private var state = "idle"
    @Volatile private var report = "{}"
    override fun onCreate() = true
    override fun call(method: String, arg: String?, extras: Bundle?): Bundle {
        check(Binder.getCallingUid() == 2000) { "shell_only" }
        if (method == "run") synchronized(this) {
            check(state == "idle") { "already_started" }
            state = "running"
            Thread({ suite() }, "sandbox-probe").start()
        } else require(method == "status")
        return Bundle().apply { putString("state", state); putString("report", report) }
    }

    private fun suite() {
        val results = JSONArray()
        val root = JSONObject().put("applicationId", context!!.packageName).put("results", results)
        val manager = SandboxManager.get(context!!)
        val session = UUID.randomUUID().toString()
        fun record(name: String, passed: Boolean, evidence: Any?) {
            results.put(JSONObject().put("name", name).put("passed", passed).put("evidence", evidence))
        }
        fun execute(argv: List<String>, timeout: Long = 10000, cancel: Boolean = false,
                    sessionId: String = session): Map<String, Any?> {
            val key = ExecutionKey(sessionId, UUID.randomUUID().toString())
            val request = ExecutionRequest(key, argv, ".", timeout)
            manager.start(request)
            if (cancel) {
                val until = System.nanoTime() + TimeUnit.SECONDS.toNanos(5)
                while (manager.get(key)["state"] in setOf("queued", "starting") && System.nanoTime() < until) Thread.sleep(20)
                check(manager.get(key)["state"] == "running") { "cancel_test_not_running" }
                manager.cancel(key)
            }
            val until = System.nanoTime() + TimeUnit.SECONDS.toNanos(30)
            var receipt = manager.get(key)
            while (receipt["state"] !in TERMINAL_STATES && System.nanoTime() < until) {
                Thread.sleep(50); receipt = manager.get(key)
            }
            check(receipt["state"] in TERMINAL_STATES) { "probe_deadline" }
            return receipt
        }
        try {
            root.put("before", JSONObject(manager.status()))
            // Diagnostics stay in the isolated package; never expose host paths through Agent receipts.
            val installer = RuntimeInstaller(context!!, File(context!!.filesDir, "sandbox/runtime"))
            installer.install(installer.manifest())
            var installed: Map<String, Any?>? = null
            val done = CountDownLatch(1)
            manager.install { installed = it; done.countDown() }
            check(done.await(120, TimeUnit.SECONDS)) { "install_deadline" }
            record("runtime_health", installed?.get("state") == "ready", JSONObject(installed!!))
            check(installed?.get("state") == "ready") { "runtime_not_ready" }
            val shell = execute(listOf("/bin/sh", "-c", "printf 'FUFUJIII-SHELL'; printf safe > marker.txt"))
            record("shell", shell["exitCode"] == 0 && shell["output"] == "FUFUJIII-SHELL", JSONObject(shell))
            val python = execute(listOf("/usr/bin/python3", "-c", "import json,sqlite3,ssl; print(json.dumps({'sum':sum(range(101)),'unicode':'手机✓'},ensure_ascii=False))"))
            record("python_stdlib_unicode", python["exitCode"] == 0 && (python["output"] as String).contains("5050"), JSONObject(python))
            val failure = execute(listOf("/bin/sh", "-c", "exit 7"))
            record("nonzero_exit", failure["state"] == "exited" && failure["exitCode"] == 7, JSONObject(failure))
            val output = execute(listOf("/usr/bin/python3", "-c", "import sys; sys.stdout.write('中'*40000); sys.stderr.write('TAIL')"))
            record("bounded_output", output["exitCode"] == 0 && output["truncated"] == true &&
                (output["output"] as String).toByteArray().size <= 65536 && output["totalOutputBytes"] == 120004L,
                JSONObject(output.filterKeys { it != "output" }).put("retainedBytes", (output["output"] as String).toByteArray().size))
            val timed = execute(listOf("/bin/sh", "-c", "sleep 20"), 1000)
            record("timeout", timed["state"] == "timedOut", JSONObject(timed))
            val cancelled = execute(listOf("/bin/sh", "-c", "sleep 20"), cancel = true)
            record("cancel_running", cancelled["state"] == "cancelled" && cancelled["startedAtMs"] != null, JSONObject(cancelled))
            val key = ExecutionKey(session, UUID.randomUUID().toString())
            manager.cancel(key)
            val pre = manager.start(ExecutionRequest(key, listOf("/bin/sh", "-c", "exit 99"), ".", 1000))
            record("cancel_before_start", pre["state"] == "cancelled" && pre["startedAtMs"] == null, JSONObject(pre))
            val isolated = execute(listOf("/bin/sh", "-c", "test ! -e marker.txt"), sessionId = UUID.randomUUID().toString())
            record("session_workspace", isolated["exitCode"] == 0, JSONObject(isolated))
            root.put("after", JSONObject(manager.status()))
            state = if ((0 until results.length()).all { results.getJSONObject(it).getBoolean("passed") }) "passed" else "failed"
        } catch (error: Exception) {
            root.put("error", error.message ?: error.javaClass.simpleName)
            root.put("diagnostic", error.stackTraceToString())
            state = "failed"
        } finally {
            manager.cancelSession(session)
            report = root.put("state", state).toString(2)
            File(context!!.filesDir, "probe-report.json").writeText(report)
        }
    }

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor? = null
    override fun getType(uri: Uri): String? = null
    override fun insert(uri: Uri, values: ContentValues?): Uri? = null
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?) = 0
    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?) = 0
}
