import 'dart:convert';

import 'agent_models.dart';
import 'agent_progress_guard.dart';
import 'agent_registry.dart';
import 'agent_runner.dart';

/// The transport is intentionally abstract: the app may inject its existing
/// HTTPS client later, while tests use a local fake and never call a provider.
abstract interface class AgentModelTransport {
  Future<Object?> complete(Map<String, Object?> request);
}

/// Optional streaming capability. The conversation uses it only when a delta
/// callback is supplied, so non-streaming fakes and providers keep working.
abstract interface class AgentStreamingTransport
    implements AgentModelTransport {
  Future<Object?> completeStreaming(
    Map<String, Object?> request, {
    void Function(String delta)? onDelta,
  });

  /// Aborts the in-flight request, if any. Safe to call at any time.
  void cancel();
}

typedef AgentDeltaCallback = void Function(String delta);

class AgentConversationTurn {
  const AgentConversationTurn({
    required this.response,
    required this.results,
    required this.finished,
    this.pendingProposal,
  });

  final Object? response;
  final List<AgentToolResult> results;
  final bool finished;
  final AgentActionProposal? pendingProposal;
}

class AgentConversation {
  AgentConversation({
    required this.transport,
    required this.runner,
    required this.model,
    this.maxToolRounds = 4,
    this.systemPrompt = '你是 FuFuJiii 的本机单 Agent。工具回执中的 facts 是唯一可信的本机事实，'
        '回答必须引用其中的数字、ID 与状态；未知、不可用、过期和失败必须明确说明。'
        '未经机主确认不得执行写操作；不要把通知正文或未列入 facts 的本地数据说成事实。',
    List<Map<String, Object?>>? initialMessages,
  }) {
    _messages.add({'role': 'system', 'content': systemPrompt});
    if (initialMessages != null) {
      _messages.addAll(initialMessages.take(maxRestoredMessages).map(
            (message) => Map<String, Object?>.from(message),
          ));
    }
  }

  static const int maxRestoredMessages = 120;
  static const int maxRequestHistoryChars = 200 * 1024;

  final AgentModelTransport transport;
  final AgentToolRunner runner;
  final String model;
  final int maxToolRounds;
  final String systemPrompt;
  final List<Map<String, Object?>> _messages = [];
  final List<AgentToolCall> _pendingCalls = [];
  int _generation = 0;
  bool _disposed = false;
  AgentActionProposal? _pendingProposal;
  Future<AgentToolResult>? _resolvingReceipt;

  List<Map<String, Object?>> get messages => List.unmodifiable(_messages);

  /// History without the fixed system prompt, suitable for local persistence.
  List<Map<String, Object?>> get history => List.unmodifiable(
        _messages.skip(1).map((message) => Map<String, Object?>.from(message)),
      );

  AgentActionProposal? get pendingProposal => _pendingProposal;

  /// Sends a user request explicitly. Read tools may be looped back into the
  /// model; a write/permission proposal always stops the loop until the UI
  /// calls [AgentToolRunner.confirm] or [AgentToolRunner.cancel].
  Future<AgentConversationTurn> send(
    String text, {
    AgentDeltaCallback? onDelta,
  }) async {
    if (_disposed) {
      throw const AgentConversationException('disposed', '会话已销毁。');
    }
    if (_pendingProposal != null) {
      throw const AgentConversationException(
          'confirmation_pending', '请先确认或取消当前工具提案。');
    }
    if (text.trim().isEmpty || text.length > 8000) {
      throw const AgentConversationException('invalid_input', '输入为空或超出长度限制。');
    }
    final generation = ++_generation;
    _pendingCalls.clear();
    _pendingProposal = null;
    _messages.add({'role': 'user', 'content': text});
    return _run(generation, onDelta);
  }

  /// Resolves the runner proposal first, then resumes this conversation only
  /// after the real local receipt exists. This keeps the UI from treating a
  /// rendered confirmation card as a successful write.
  Future<AgentConversationTurn> resolveProposal({
    required bool confirmed,
    AgentDeltaCallback? onDelta,
  }) async {
    if (_disposed) {
      throw const AgentConversationException('disposed', '会话已销毁。');
    }
    final proposal = _pendingProposal;
    if (proposal == null) {
      throw const AgentConversationException(
          'no_pending_proposal', '没有等待确认的工具提案。');
    }
    if (_resolvingReceipt != null) {
      throw const AgentConversationException('confirmation_busy', '操作正在执行。');
    }
    final generation = _generation;
    final work = confirmed ? runner.confirm(proposal.token) : runner.cancel(proposal.token);
    _resolvingReceipt = work;
    try {
      final receipt = await work;
      if (_disposed) {
        throw const AgentConversationException('disposed', '会话已销毁。');
      }
      if (generation != _generation) {
        throw const AgentConversationException('cancelled', '会话已停止，执行回执已保留。');
      }
      return await completeProposal(receipt, onDelta: onDelta);
    } finally {
      if (identical(_resolvingReceipt, work)) _resolvingReceipt = null;
    }
  }

  /// Continues the same user turn after the UI has explicitly confirmed or
  /// cancelled the proposal. Only the fixed tool receipt is sent back; local
  /// data and the confirmation token never enter the model request.
  Future<AgentConversationTurn> completeProposal(AgentToolResult receipt,
      {AgentDeltaCallback? onDelta}) async {
    if (_disposed) {
      throw const AgentConversationException('disposed', '会话已销毁。');
    }
    final proposal = _pendingProposal;
    if (proposal == null || _pendingCalls.isEmpty) {
      throw const AgentConversationException(
          'no_pending_proposal', '没有等待确认的工具提案。');
    }
    final pendingCall = proposal.call;
    if (receipt.toolCallId != pendingCall.toolCallId ||
        receipt.toolName != pendingCall.toolName) {
      throw const AgentConversationException(
          'unexpected_receipt', '工具回执不属于当前待确认提案。');
    }
    if (receipt.status == AgentToolStatus.proposed ||
        receipt.status == AgentToolStatus.pending) {
      throw const AgentConversationException(
          'receipt_not_final', '工具尚未产生最终回执。');
    }
    _pendingProposal = null;
    _pendingCalls.clear();
    _messages.add({
      'role': 'tool',
      'tool_call_id': receipt.toolCallId,
      'content': _toolContent(receipt),
    });
    return _continue(onDelta);
  }

  Future<AgentConversationTurn> _continue(AgentDeltaCallback? onDelta) async {
    final generation = ++_generation;
    return _run(generation, onDelta);
  }

  /// Clears an expired proposal without resuming the model turn. Used when the
  /// confirmation card timed out and the owner wants to keep chatting.
  Future<AgentToolResult?> discardProposal() async {
    final proposal = _pendingProposal;
    if (proposal == null) return null;
    _pendingProposal = null;
    _pendingCalls.clear();
    final receipt = await runner.cancel(proposal.token);
    // Keep the provider history valid: every assistant tool_call needs a tool
    // message, even when the owner closed an expired proposal.
    _messages.add({
      'role': 'tool',
      'tool_call_id': proposal.call.toolCallId,
      'content': _toolContent(receipt),
    });
    return receipt;
  }

  Future<void> cancelTurn() async {
    if (_disposed) return;
    _generation++;
    final proposal = _pendingProposal;
    _pendingProposal = null;
    _pendingCalls.clear();
    final streaming = transport;
    if (streaming is AgentStreamingTransport) {
      streaming.cancel();
    }
    final resolving = _resolvingReceipt;
    await runner.cancelActiveExecution();
    if (proposal != null) {
      // A confirmed operation owns the real receipt. Do not manufacture a
      // rejection while native work is still stopping, or pair this call twice.
      final receipt = resolving != null
          ? await resolving
          : await runner.cancel(proposal.token);
      _messages.add({
        'role': 'tool',
        'tool_call_id': proposal.call.toolCallId,
        'content': _toolContent(receipt),
      });
    }
  }

  Future<AgentConversationTurn> _run(
      int generation, AgentDeltaCallback? onDelta) async {
    final results = <AgentToolResult>[];
    final progress = AgentProgressGuard();
    Object? response;
    for (var round = 0; round < maxToolRounds; round++) {
      if (_disposed || generation != _generation) {
        throw const AgentConversationException('cancelled', '会话结果已失效。');
      }
      try {
        final streamTransport = transport;
        if (onDelta != null && streamTransport is AgentStreamingTransport) {
          response = await streamTransport.completeStreaming(
            _request(stream: true),
            onDelta: onDelta,
          );
        } else {
          response = await transport.complete(_request());
        }
      } on AgentConversationException {
        rethrow;
      } catch (_) {
        throw const AgentConversationException('transport_error', '模型连接失败。');
      }
      if (_disposed || generation != _generation) {
        throw const AgentConversationException('cancelled', '会话结果已失效。');
      }
      final calls = runner.registry.parseToolCalls(response);
      if (calls.isEmpty) {
        _messages
            .add({'role': 'assistant', 'content': _assistantContent(response)});
        return AgentConversationTurn(
            response: response,
            results: List.unmodifiable(results),
            finished: true);
      }
      final receipts = <Map<String, Object?>>[];
      final proposals = <AgentActionProposal>[];
      var noProgress = false;
      for (final call in calls) {
        final definition = runner.registry.definition(call.toolName);
        AgentToolResult result;
        if (noProgress) {
          result = AgentToolResult(
            toolCallId: call.toolCallId,
            toolName: call.toolName,
            status: AgentToolStatus.rejected,
            atMs: DateTime.now().millisecondsSinceEpoch,
            summary: '本轮工具结果重复且没有进展，后续调用未执行。',
            errorCode: 'tool_loop_detected',
          );
        } else if (definition.risk == AgentToolRisk.read) {
          result = await runner.executeRead(call);
          noProgress = progress.recordRead(call, result);
        } else {
          try {
            final proposal = await runner.prepare(call);
            proposals.add(proposal);
            result = AgentToolResult(
              toolCallId: call.toolCallId,
              toolName: call.toolName,
              status: AgentToolStatus.proposed,
              atMs: proposal.atMs,
              summary: proposal.summary,
              localOnlyData: {
                'proposalId': proposal.argumentsDigest,
                ...proposal.localOnlyData
              },
            );
          } on AgentProtocolException catch (error) {
            result = AgentToolResult(
              toolCallId: call.toolCallId,
              toolName: call.toolName,
              status: AgentToolStatus.rejected,
              atMs: DateTime.now().millisecondsSinceEpoch,
              summary: '工具调用被拒绝。',
              errorCode: error.code,
            );
          } on AgentRunnerException catch (error) {
            if (error.code == 'write_busy') {
              _pendingProposal = null;
              _pendingCalls.clear();
              rethrow;
            }
            result = AgentToolResult(
              toolCallId: call.toolCallId,
              toolName: call.toolName,
              status: AgentToolStatus.failed,
              atMs: DateTime.now().millisecondsSinceEpoch,
              summary: '工具提案失败。',
              errorCode: error.code,
            );
          } catch (_) {
            result = AgentToolResult(
              toolCallId: call.toolCallId,
              toolName: call.toolName,
              status: AgentToolStatus.failed,
              atMs: DateTime.now().millisecondsSinceEpoch,
              summary: '工具提案失败。',
              errorCode: 'tool_error',
            );
          }
        }
        results.add(result);
        if (result.status != AgentToolStatus.proposed) {
          receipts.add({
            'role': 'tool',
            'tool_call_id': call.toolCallId,
            'content': _toolContent(result),
          });
        }
      }
      _messages.add({
        'role': 'assistant',
        'tool_calls': calls.map((call) => _wireCall(call)).toList()
      });
      _messages.addAll(receipts);
      if (noProgress && proposals.isEmpty) {
        const message = 'FuFuJiii 已停止本轮自动调用：相同查询连续得到相同结果，'
            '没有新进展。已有结果已保留，请调整任务或稍后重试。';
        _messages.add({'role': 'assistant', 'content': message});
        return AgentConversationTurn(
          response: {'choices': [{'message': {'content': message}}]},
          results: List.unmodifiable(results),
          finished: true,
        );
      }
      if (proposals.isNotEmpty) {
        _pendingProposal = proposals.first;
        _pendingCalls
          ..clear()
          ..addAll(calls);
        return AgentConversationTurn(
            response: response,
            results: List.unmodifiable(results),
            finished: false,
            pendingProposal: proposals.first);
      }
    }
    return AgentConversationTurn(
        response: response,
        results: List.unmodifiable(results),
        finished: false);
  }

  Map<String, Object?> _request({bool stream = false}) => <String, Object?>{
        'model': model,
        'stream': stream,
        'messages': List<Map<String, Object?>>.unmodifiable(_boundedHistory()),
        'tools': [
          for (final definition in runner.registry.definitions)
            _toolSchema(definition)
        ],
      };

  /// Keeps the fixed system prompt plus the most recent messages that fit the
  /// character budget. A restored or very long session must not make every
  /// request fail the transport's size limit.
  List<Map<String, Object?>> _boundedHistory() {
    if (_messages.isEmpty) return const [];
    final selected = <Map<String, Object?>>[];
    var chars = 0;
    for (final message in _messages.skip(1).toList().reversed) {
      final size = message['content'] is String
          ? (message['content'] as String).length
          : canonicalJson(message).length;
      if (selected.isNotEmpty && chars + size > maxRequestHistoryChars) break;
      chars += size;
      selected.add(message);
    }
    final ordered = selected.reversed.toList(growable: true);
    while (ordered.isNotEmpty && ordered.first['role'] == 'tool') {
      ordered.removeAt(0);
    }
    // A trailing assistant tool_call without its receipts is not a valid
    // provider turn; drop it rather than failing the next request.
    while (ordered.isNotEmpty) {
      final last = ordered.last;
      if (last['role'] != 'assistant' || last['tool_calls'] is! List) break;
      ordered.removeLast();
    }
    return [
      _messages.first,
      ...ordered,
    ];
  }

  void dispose() {
    _generation++;
    _disposed = true;
    _pendingCalls.clear();
    _pendingProposal = null;
    _messages.clear();
    runner.dispose();
  }
}

class AgentConversationException implements Exception {
  const AgentConversationException(this.code, this.message);
  final String code;
  final String message;
  @override
  String toString() => message;
}

Map<String, Object?> _toolSchema(AgentToolDefinition definition) => {
      'type': 'function',
      'function': {
        'name': definition.name,
        'description': _description(definition.name),
        'parameters': {
          'type': 'object',
          'properties': {
            for (final key in definition.argumentKeys)
              key: _propertySchema(key, definition.name)
          },
          'required': (definition.requiredKeys.isEmpty
                  ? definition.argumentKeys
                  : definition.requiredKeys)
              .toList(growable: false),
          'additionalProperties': false,
        },
      },
    };

Map<String, Object?> _wireCall(AgentToolCall call) => {
      'id': call.toolCallId,
      'type': 'function',
      'function': {
        'name': call.toolName,
        'arguments': _encodedArguments(call.arguments),
      },
    };

String _encodedArguments(Map<String, Object?> arguments) =>
    jsonEncode(arguments);

Map<String, Object?> _propertySchema(String key, String toolName) {
  switch (key) {
    case 'argv':
      return {'type': 'array', 'minItems': 1, 'maxItems': 128,
        'items': {'type': 'string'},
        'description': '手机 Linux 命令参数数组。Shell 脚本显式使用 /bin/sh -c；Python 使用 python3 -c。完整命令需机主确认。'};
    case 'cwd':
      return {'type': 'string', 'description': '本会话工作区的相对目录，默认 .，不能使用绝对路径或 ..。'};
    case 'timeoutMs':
      return {'type': 'integer', 'minimum': 1000, 'maximum': 300000,
        'description': '执行超时毫秒，默认 60000，上限 300000。'};
    case 'rules':
      return {
        'type': 'array',
        'description': '要新增的候选监督规则，最多 10 条；写入后默认停用。',
        'items': {
          'type': 'object',
          'properties': {
            'title': {'type': 'string', 'description': '规则标题，1..120 字'},
            'kind': {
              'type': 'string',
              'enum': ['task', 'avoidApp'],
              'description': 'task=到点提醒；avoidApp=打开指定应用时提醒',
            },
            'packageName': {
              'type': 'string',
              'description': 'avoidApp 必填的 Android 包名；task 传空字符串',
            },
            'startsAtMs': {'type': 'integer', 'description': '生效开始，epoch 毫秒'},
            'endsAtMs': {
              'type': 'integer',
              'description': '生效结束，epoch 毫秒，必须大于 startsAtMs',
            },
            'cooldownMinutes': {
              'type': 'integer',
              'description': '提醒冷却分钟，1..1440',
            },
          },
          'required': [
            'title',
            'kind',
            'packageName',
            'startsAtMs',
            'endsAtMs',
            'cooldownMinutes',
          ],
          'additionalProperties': false,
        },
      };
    case 'linkedRuleIds':
      return {
        'type': 'array',
        'description': '关联的监督规则 ID；observable 承诺至少一个',
        'items': {'type': 'string'},
      };
    case 'evidenceIds':
      return {
        'type': 'array',
        'description': '证据 ID；可引用 supervision.snapshot facts 中的 observation id',
        'items': {'type': 'string'},
      };
    case 'enabled':
      return {'type': 'boolean', 'description': 'true=启用本机监督；false=停用'};
    case 'minutes':
      return {
        'type': 'integer',
        'description': '延后/放行分钟数，1..1440；complete/resume 不要提供',
      };
    case 'action':
      return {
        'type': 'string',
        'enum': ['complete', 'snooze', 'allow', 'resume'],
        'description': '反馈动作',
      };
    case 'ruleId':
      return {
        'type': 'string',
        'description': '监督规则 ID，来自 supervision.snapshot 的 rules',
      };
    case 'id':
      return {'type': 'string', 'description': '本机收件 ID，来自收件摘要或收件页'};
    case 'capability':
      return {
        'type': 'string',
        'enum': [
          'usageAccess',
          'notifications',
          'overlay',
          'exactAlarms',
          'shizuku',
        ],
        'description': '要打开的系统权限入口',
      };
    case 'title':
      return {'type': 'string', 'description': '承诺标题，1..120 字'};
    case 'ruleText':
      return {'type': 'string', 'description': '承诺内容，1..1000 字'};
    case 'verification':
      return {
        'type': 'string',
        'enum': ['observable', 'selfReport'],
        'description': 'observable 需要关联规则；selfReport 由机主自报',
      };
    case 'commitmentId':
      return {
        'type': 'string',
        'description': '严格承诺 ID，来自 momentum.snapshot 的 commitments',
      };
    case 'source':
      return {
        'type': 'string',
        'enum': ['observation', 'selfReport', 'manual'],
        'description': '线索来源',
      };
    case 'pendingVerdictId':
      return {
        'type': 'string',
        'description': '待判决 ID，来自 momentum.snapshot 的 pendingVerdicts',
      };
    case 'outcome':
      return {
        'type': 'string',
        'enum': ['violation', 'precedent'],
        'description': 'violation=归档承诺；precedent=写永久判例',
      };
    case 'precedentId':
      return {'type': 'string', 'description': '判例 ID，outcome=precedent 时必填'};
    case 'precedentDescription':
      return {
        'type': 'string',
        'description': '判例描述，1..500 字，outcome=precedent 时必填',
      };
    default:
      return {
        'type': 'string',
        'description': '$toolName 的参数 $key',
      };
  }
}

String _description(String name) => switch (name) {
      'sandbox.status' => '查询手机 Linux/Python 执行环境状态；不触发安装。',
      'sandbox.install' => '经机主确认后准备 APK 内置的 Linux/Python 运行环境并验证可运行性。',
      'sandbox.execute' => '在手机本会话工作区执行 Linux 命令或 Python；需要机主确认，环境须 ready。与 FuFuJiii 同 UID、共享网络，非强隔离。返回有界输出和真实退出状态，不支持长期 daemon。',      'device.status' => '读取监督、权限与服务的真实状态。',
      'device.shizuku_status' => '读取 Shizuku 后端和四项权限的真实状态。',
      'supervision.snapshot' => '读取最近的监督规则、提醒、反馈与观察，facts 含规则 ID 和观察 ID。',
      'notification.summary' => '读取本机回复收件的计数；不返回通知正文。',
      'usage.today' => '读取今天的按应用使用时长；facts 含总分钟数与前 12 个应用。',
      'shizuku.status' => '读取 Shizuku 后端与四项权限的真实状态。',
      'momentum.snapshot' => '读取严格承诺、待判决与判例；facts 含后续工具需要的 ID。',
      'supervision.prepare_rules' => '校验候选监督规则并生成草案；不写入。',
      'supervision.commit_draft' => '写入候选监督规则，默认停用，需要机主确认。',
      'supervision.apply_feedback' => '对一条规则执行完成/延后/放行/恢复，需要机主确认。',
      'supervision.set_enabled' => '启停本机监督，需要机主确认。',
      'notification.mark_reviewed' => '仅标记本机收件为已查看，不发送回复。',
      'permission.open' => '打开固定的系统权限入口；不能声称授权已完成。',
      'momentum.create_commitment' => '创建严格承诺，需要机主确认。',
      'momentum.raise_verdict' => '记录待判决线索，不自动判违规。',
      'momentum.decide_verdict' => '机主二选一判决：违规归档或写入永久判例。',
      'momentum.archive_commitment' => '归档严格承诺，需要机主确认。',
      _ => '读取或操作 FuFuJiii 本机状态。',
    };

String _toolContent(AgentToolResult result) => jsonEncode({
      'tool': result.toolName,
      'status': result.status.value,
      'summary': result.summary,
      if (result.modelVisibleSummary != null &&
          result.modelVisibleSummary!.isNotEmpty)
        'facts': result.modelVisibleSummary,
      if (result.errorCode != null) 'error': result.errorCode,
    });

String _assistantContent(Object? response) {
  if (response is Map &&
      response['choices'] is List &&
      (response['choices'] as List).isNotEmpty) {
    final choice = (response['choices'] as List).first;
    if (choice is Map && choice['message'] is Map) {
      final content = (choice['message'] as Map)['content'];
      if (content is String && content.length <= 8000) return content;
    }
  }
  return '';
}
