import 'dart:convert';

import 'agent_models.dart';

class AgentToolDefinition {
  const AgentToolDefinition({
    required this.name,
    required this.risk,
    required this.argumentKeys,
    this.requiredKeys = const {},
    required this.validate,
  });

  final String name;
  final AgentToolRisk risk;
  final Set<String> argumentKeys;
  final Set<String> requiredKeys;
  final Map<String, Object?> Function(Map<String, Object?> arguments) validate;
}

class AgentToolRegistry {
  AgentToolRegistry({List<AgentToolDefinition>? definitions})
      : _definitions = {
          for (final definition in definitions ?? _defaultDefinitions)
            definition.name: definition,
        };

  final Map<String, AgentToolDefinition> _definitions;

  Iterable<AgentToolDefinition> get definitions => _definitions.values;

  AgentToolDefinition definition(String name) =>
      _definitions[name] ??
      (throw AgentProtocolException('unknown_tool', '工具未注册。'));

  AgentToolCall validateCall(AgentToolCall call) {
    final definition = this.definition(call.toolName);
    _validateId(call.toolCallId);
    if (!call.arguments.keys.every(definition.argumentKeys.contains) ||
        !(definition.requiredKeys.isEmpty
                ? definition.argumentKeys
                : definition.requiredKeys)
            .every(call.arguments.containsKey)) {
      throw AgentProtocolException('unexpected_arguments', '工具参数不符合严格协议。');
    }
    final args = definition.validate(call.arguments);
    return AgentToolCall(
      toolCallId: call.toolCallId,
      toolName: call.toolName,
      arguments: Map.unmodifiable(args),
    );
  }

  /// Parses only the assistant response shape needed by this layer. Unknown
  /// tool names, duplicate IDs, malformed JSON and non-object arguments fail
  /// closed. A response may contain normal metadata outside `choices`.
  List<AgentToolCall> parseToolCalls(Object? response) {
    if (response is! Map) {
      throw AgentProtocolException('invalid_response', '模型响应格式无效。');
    }
    final choices = response['choices'];
    if (choices is! List || choices.length != 1 || choices.first is! Map) {
      throw AgentProtocolException('invalid_response', '模型响应缺少唯一 choices。');
    }
    final choice = choices.first as Map;
    final message = choice['message'];
    if (message is! Map) {
      throw AgentProtocolException('invalid_response', '模型响应缺少 message。');
    }
    final calls = message['tool_calls'] ?? const [];
    if (calls is! List || calls.length > 8) {
      throw AgentProtocolException('invalid_tool_calls', '工具调用数量超限。');
    }
    final ids = <String>{};
    final result = <AgentToolCall>[];
    for (final raw in calls) {
      if (raw is! Map ||
          raw.length != 3 ||
          !raw.keys.every(const {'id', 'type', 'function'}.contains) ||
          raw['type'] != 'function' ||
          raw['function'] is! Map) {
        throw AgentProtocolException('invalid_tool_call', '工具调用格式无效。');
      }
      final function = raw['function'] as Map;
      if (function.length != 2 ||
          !function.keys.every(const {'name', 'arguments'}.contains) ||
          function['name'] is! String ||
          function['arguments'] is! String) {
        throw AgentProtocolException('invalid_tool_call', '工具调用参数格式无效。');
      }
      final id = raw['id'];
      if (id is! String || !_validId(id) || !ids.add(id)) {
        throw AgentProtocolException('duplicate_tool_call', '工具调用 ID 无效或重复。');
      }
      final encoded = function['arguments'] as String;
      if (encoded.length > 16 * 1024) {
        throw AgentProtocolException('arguments_too_large', '工具参数超限。');
      }
      Object? decoded;
      try {
        decoded = jsonDecode(encoded);
      } catch (_) {
        throw AgentProtocolException('invalid_arguments', '工具参数不是有效 JSON。');
      }
      if (decoded is! Map || decoded.keys.any((key) => key is! String)) {
        throw AgentProtocolException('invalid_arguments', '工具参数必须是 JSON 对象。');
      }
      final args = <String, Object?>{
        for (final entry in decoded.entries) entry.key as String: entry.value,
      };
      result.add(validateCall(AgentToolCall(
        toolCallId: id,
        toolName: function['name'] as String,
        arguments: args,
      )));
    }
    return List.unmodifiable(result);
  }
}

class AgentProtocolException implements Exception {
  const AgentProtocolException(this.code, this.message);
  final String code;
  final String message;
  @override
  String toString() => message;
}

const _uuid = r'^[A-Za-z0-9._:-]{1,120}$';
bool _validId(String value) => RegExp(_uuid).hasMatch(value);
void _validateId(String value) {
  if (!_validId(value)) {
    throw const AgentProtocolException('invalid_id', '工具调用 ID 无效。');
  }
}

Map<String, Object?> _noArguments(Map<String, Object?> args) => const {};
String _string(Map<String, Object?> args, String key, {int max = 120}) {
  final value = args[key];
  if (value is! String || value.trim().isEmpty || value.length > max) {
    throw const AgentProtocolException('invalid_arguments', '字符串参数无效。');
  }
  return value;
}

String _optionalString(Object? value, String field, int max) {
  if (value is! String || value.trim().isEmpty || value.trim().length > max) {
    throw AgentProtocolException('invalid_arguments', '$field 无效。');
  }
  return value.trim();
}

bool _bool(Map<String, Object?> args, String key) {
  final value = args[key];
  if (value is! bool) {
    throw const AgentProtocolException('invalid_arguments', '布尔参数无效。');
  }
  return value;
}

String _uuidValue(Object? value, String field) {
  if (value is! String ||
      !RegExp(
        r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$',
      ).hasMatch(value)) {
    throw AgentProtocolException('invalid_arguments', '$field 必须为 UUID。');
  }
  return value.toLowerCase();
}

String _enum(Object? value, String field, Set<String> values) {
  if (value is! String || !values.contains(value)) {
    throw AgentProtocolException('invalid_arguments', '$field 无效。');
  }
  return value;
}

List<String> _uuidList(Object? value, String field, int max) {
  if (value is! List || value.length > max) {
    throw AgentProtocolException('invalid_arguments', '$field 列表无效。');
  }
  final result = [for (final item in value) _uuidValue(item, field)];
  if (result.toSet().length != result.length) {
    throw AgentProtocolException('invalid_arguments', '$field 包含重复项。');
  }
  return List.unmodifiable(result);
}

List<String> _stringList(Object? value, String field, int max) {
  if (value is! List ||
      value.length > max ||
      value.any((item) =>
          item is! String || item.trim().isEmpty || item.length > 120)) {
    throw AgentProtocolException('invalid_arguments', '$field 列表无效。');
  }
  final result = [for (final item in value) item as String];
  if (result.toSet().length != result.length) {
    throw AgentProtocolException('invalid_arguments', '$field 包含重复项。');
  }
  return List.unmodifiable(result);
}

Map<String, Object?> _feedback(Map<String, Object?> args) {
  final action = _string(args, 'action');
  if (!const {'complete', 'snooze', 'allow', 'resume'}.contains(action)) {
    throw const AgentProtocolException('invalid_arguments', '反馈动作无效。');
  }
  final minutes = args['minutes'];
  if (const {'snooze', 'allow'}.contains(action)) {
    if (minutes is! int || minutes < 1 || minutes > 1440) {
      throw const AgentProtocolException('invalid_arguments', '反馈时长无效。');
    }
  } else if (minutes != null) {
    throw const AgentProtocolException('invalid_arguments', '此反馈不接受时长。');
  }
  return {
    'ruleId': _string(args, 'ruleId', max: 80),
    'action': action,
    if (minutes != null) 'minutes': minutes,
  };
}

Map<String, Object?> _sandboxExecution(Map<String, Object?> args) {
  final argv = args['argv'];
  final cwd = args['cwd'] ?? '.';
  final timeout = args['timeoutMs'] ?? 60000;
  if (argv is! List || argv.isEmpty || argv.length > 128 ||
      argv.any((v) => v is! String || v.contains('\u0000')) ||
      (argv.first as String).isEmpty ||
      argv.fold<int>(0, (n, v) => n + utf8.encode(v as String).length + 1) > 8192 ||
      cwd is! String || cwd.isEmpty || cwd.length > 512 ||
      cwd.startsWith('/') || cwd.contains('\\') || cwd.contains(':') ||
      cwd.contains('\u0000') || cwd.split('/').contains('..') ||
      timeout is! int || timeout < 1000 || timeout > 300000) {
    throw const AgentProtocolException('invalid_arguments', '执行参数无效。');
  }
  return {'argv': List<String>.unmodifiable(argv.cast<String>()),
    'cwd': cwd, 'timeoutMs': timeout};
}

final List<AgentToolDefinition> _defaultDefinitions = [
  AgentToolDefinition(
      name: 'sandbox.status', risk: AgentToolRisk.read,
      argumentKeys: const {}, validate: _noArguments),
  AgentToolDefinition(
      name: 'sandbox.install', risk: AgentToolRisk.write,
      argumentKeys: const {}, validate: _noArguments),
  AgentToolDefinition(
      name: 'sandbox.execute', risk: AgentToolRisk.write,
      argumentKeys: const {'argv', 'cwd', 'timeoutMs'},
      requiredKeys: const {'argv'}, validate: _sandboxExecution),
  AgentToolDefinition(
      name: 'device.status',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'device.shizuku_status',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'supervision.snapshot',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'notification.summary',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'usage.today',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'shizuku.status',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'momentum.snapshot',
      risk: AgentToolRisk.read,
      argumentKeys: const {},
      validate: _noArguments),
  AgentToolDefinition(
      name: 'supervision.prepare_rules',
      risk: AgentToolRisk.draft,
      argumentKeys: const {'rules'},
      validate: (args) {
        final rules = args['rules'];
        if (rules is! List || rules.isEmpty || rules.length > 10) {
          throw const AgentProtocolException('invalid_arguments', '候选规则数量无效。');
        }
        return {'rules': rules};
      }),
  AgentToolDefinition(
      name: 'supervision.commit_draft',
      risk: AgentToolRisk.write,
      argumentKeys: const {'rules'},
      validate: (args) {
        final rules = args['rules'];
        if (rules is! List || rules.isEmpty || rules.length > 10) {
          throw const AgentProtocolException('invalid_arguments', '候选规则数量无效。');
        }
        return {'rules': rules};
      }),
  AgentToolDefinition(
      name: 'supervision.apply_feedback',
      risk: AgentToolRisk.write,
      argumentKeys: const {'action', 'ruleId', 'minutes'},
      requiredKeys: const {'action', 'ruleId'},
      validate: _feedback),
  AgentToolDefinition(
      name: 'supervision.set_enabled',
      risk: AgentToolRisk.write,
      argumentKeys: const {'enabled'},
      validate: (args) => {'enabled': _bool(args, 'enabled')}),
  AgentToolDefinition(
      name: 'notification.mark_reviewed',
      risk: AgentToolRisk.write,
      argumentKeys: const {'id'},
      validate: (args) => {'id': _string(args, 'id', max: 80)}),
  AgentToolDefinition(
      name: 'permission.open',
      risk: AgentToolRisk.permission,
      argumentKeys: const {'capability'},
      validate: (args) {
        final capability = _string(args, 'capability');
        if (!const {
          'usageAccess',
          'notifications',
          'overlay',
          'exactAlarms',
          'shizuku'
        }.contains(capability)) {
          throw const AgentProtocolException(
              'invalid_arguments', '权限能力不在允许枚举内。');
        }
        return {'capability': capability};
      }),
  AgentToolDefinition(
      name: 'momentum.create_commitment',
      risk: AgentToolRisk.write,
      argumentKeys: const {
        'title',
        'ruleText',
        'verification',
        'linkedRuleIds'
      },
      validate: (args) {
        final title = _string(args, 'title', max: 120);
        final ruleText = _string(args, 'ruleText', max: 1000);
        final verification = _string(args, 'verification');
        if (!const {'observable', 'selfReport'}.contains(verification)) {
          throw const AgentProtocolException('invalid_arguments', '承诺验证方式无效。');
        }
        final linked = _uuidList(args['linkedRuleIds'], 'linkedRuleIds', 20);
        if (verification == 'observable' && linked.isEmpty) {
          throw const AgentProtocolException(
              'invalid_arguments', '可观察承诺至少需要一个规则。');
        }
        return {
          'title': title,
          'ruleText': ruleText,
          'verification': verification,
          'linkedRuleIds': linked,
        };
      }),
  AgentToolDefinition(
      name: 'momentum.raise_verdict',
      risk: AgentToolRisk.write,
      argumentKeys: const {'commitmentId', 'source', 'evidenceIds'},
      validate: (args) => {
            'commitmentId': _uuidValue(args['commitmentId'], 'commitmentId'),
            'source': _enum(args['source'], 'source',
                const {'observation', 'selfReport', 'manual'}),
            'evidenceIds': _stringList(args['evidenceIds'], 'evidenceIds', 50),
          }),
  AgentToolDefinition(
      name: 'momentum.decide_verdict',
      risk: AgentToolRisk.write,
      argumentKeys: const {
        'pendingVerdictId',
        'outcome',
        'precedentId',
        'precedentDescription'
      },
      requiredKeys: const {'pendingVerdictId', 'outcome'},
      validate: (args) {
        final outcome =
            _enum(args['outcome'], 'outcome', const {'violation', 'precedent'});
        final precedentId = args['precedentId'] == null
            ? null
            : _uuidValue(args['precedentId'], 'precedentId');
        final description = args['precedentDescription'] == null
            ? null
            : _optionalString(
                args['precedentDescription'], 'precedentDescription', 500);
        if (outcome == 'precedent' &&
            (precedentId == null || description == null)) {
          throw const AgentProtocolException(
              'invalid_arguments', '永久判例必须提供 ID 和描述。');
        }
        if (outcome == 'violation' &&
            (precedentId != null || description != null)) {
          throw const AgentProtocolException(
              'invalid_arguments', '违规判决不能携带判例字段。');
        }
        return {
          'pendingVerdictId':
              _uuidValue(args['pendingVerdictId'], 'pendingVerdictId'),
          'outcome': outcome,
          if (precedentId != null) 'precedentId': precedentId,
          if (description != null) 'precedentDescription': description,
        };
      }),
  AgentToolDefinition(
      name: 'momentum.archive_commitment',
      risk: AgentToolRisk.write,
      argumentKeys: const {'commitmentId'},
      validate: (args) =>
          {'commitmentId': _uuidValue(args['commitmentId'], 'commitmentId')}),
];
