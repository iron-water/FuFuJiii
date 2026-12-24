import 'dart:async';

import 'package:mindful/features/sandbox/sandbox_api.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

abstract interface class AgentSandboxPort {
  Future<SandboxStatus> getStatus();
  Future<SandboxStatus> install();
  Future<SandboxExecution> execute({
    required String executionId,
    required List<String> argv,
    required String cwd,
    required int timeoutMs,
  });
  Future<SandboxExecution> cancel(String executionId);
  Future<void> close();
}

/// Session identity is assigned locally and never supplied by a model.
class ApiAgentSandboxPort implements AgentSandboxPort {
  ApiAgentSandboxPort({SandboxApi? api, String? sessionId})
      : _api = api ?? SandboxApi(),
        _sessionId = sessionId ?? createFeedbackOperationId();

  final SandboxApi _api;
  final String _sessionId;
  bool _closed = false;

  @override
  Future<SandboxStatus> getStatus() => _api.getStatus();

  @override
  Future<SandboxStatus> install() async {
    if (_closed) throw StateError('执行会话已关闭。');
    return _api.installRuntime();
  }

  @override
  Future<SandboxExecution> execute({
    required String executionId,
    required List<String> argv,
    required String cwd,
    required int timeoutMs,
  }) async {
    if (_closed) throw StateError('执行会话已关闭。');
    var receipt = await _api.startExecution(
      sessionId: _sessionId, executionId: executionId,
      argv: argv, cwd: cwd, timeoutMs: timeoutMs,
    );
    final deadline = Stopwatch()..start();
    while (!receipt.isTerminal) {
      if (_closed || deadline.elapsedMilliseconds > timeoutMs + 65000) {
        return cancel(executionId);
      }
      await Future<void>.delayed(const Duration(milliseconds: 200));
      receipt = await _api.getExecution(
        sessionId: _sessionId, executionId: executionId,
      );
    }
    return receipt;
  }

  @override
  Future<SandboxExecution> cancel(String executionId) async {
    var receipt = await _api.cancelExecution(
      sessionId: _sessionId, executionId: executionId,
    );
    final deadline = Stopwatch()..start();
    while (!receipt.isTerminal && deadline.elapsedMilliseconds < 4000) {
      await Future<void>.delayed(const Duration(milliseconds: 100));
      receipt = await _api.getExecution(
        sessionId: _sessionId, executionId: executionId,
      );
    }
    return receipt;
  }

  @override
  Future<void> close() async {
    _closed = true;
    await _api.cancelSession(_sessionId);
  }
}
