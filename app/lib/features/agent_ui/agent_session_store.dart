import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/features/agent_ui/agent_message.dart';
import 'package:path_provider/path_provider.dart';

/// One persisted agent conversation.
///
/// Only the visible transcript and the model history are stored. Confirmation
/// proposals and tokens are deliberately not persisted: they are short-lived
/// and must be re-created by a fresh turn.
class AgentChatSession {
  const AgentChatSession({
    required this.id,
    required this.title,
    required this.createdAtMs,
    required this.updatedAtMs,
    required this.messages,
    required this.modelMessages,
  });

  final String id;
  final String title;
  final int createdAtMs;
  final int updatedAtMs;
  final List<AgentUiMessage> messages;
  final List<Map<String, Object?>> modelMessages;

  AgentChatSession copyWith({
    String? title,
    int? updatedAtMs,
    List<AgentUiMessage>? messages,
    List<Map<String, Object?>>? modelMessages,
  }) =>
      AgentChatSession(
        id: id,
        title: title ?? this.title,
        createdAtMs: createdAtMs,
        updatedAtMs: updatedAtMs ?? this.updatedAtMs,
        messages: messages ?? this.messages,
        modelMessages: modelMessages ?? this.modelMessages,
      );

  Map<String, Object?> toJson() => {
        'schemaVersion': 1,
        'id': id,
        'title': title,
        'createdAtMs': createdAtMs,
        'updatedAtMs': updatedAtMs,
        'messages': [
          for (final message
              in _bounded(messages, FileAgentSessionStore.maxUiMessages))
            _messageToJson(message)
        ],
        'modelMessages': _boundedModel(modelMessages),
      };
}

abstract interface class AgentSessionStore {
  Future<List<AgentChatSession>> list();
  Future<AgentChatSession?> load(String id);
  Future<void> save(AgentChatSession session);
  Future<void> delete(String id);
}

/// File-backed session store with atomic writes and bounded retention.
///
/// The model history is JSON-safe (system prompt excluded). A corrupt file is
/// skipped on read instead of failing the whole session list.
class FileAgentSessionStore implements AgentSessionStore {
  FileAgentSessionStore({
    Future<Directory> Function()? directoryProvider,
    this.maxSessions = 20,
  }) : _directoryProvider = directoryProvider ?? _defaultDirectory;

  static const int maxUiMessages = 200;
  static const int maxModelMessages = 120;
  static const int maxFileBytes = 384 * 1024;

  final Future<Directory> Function() _directoryProvider;
  final int maxSessions;
  Future<void> _writeQueue = Future<void>.value();

  @override
  Future<List<AgentChatSession>> list() async {
    final dir = await _resolveDirectory();
    if (!await dir.exists()) return const [];
    final sessions = <AgentChatSession>[];
    await for (final entity in dir.list()) {
      if (entity is! File || !entity.path.endsWith('.json')) continue;
      final session = await _readFile(entity);
      if (session != null) sessions.add(session);
    }
    sessions.sort((a, b) => b.updatedAtMs.compareTo(a.updatedAtMs));
    return List.unmodifiable(sessions);
  }

  @override
  Future<AgentChatSession?> load(String id) async {
    if (!_validId(id)) return null;
    final dir = await _resolveDirectory();
    final file = File(_pathFor(dir, id));
    if (!await file.exists()) return null;
    return _readFile(file);
  }

  @override
  Future<void> save(AgentChatSession session) {
    final operation = _writeQueue.then((_) => _saveNow(session));
    _writeQueue = operation.catchError((_) {});
    return operation;
  }

  @override
  Future<void> delete(String id) async {
    if (!_validId(id)) return;
    final dir = await _resolveDirectory();
    final file = File(_pathFor(dir, id));
    if (await file.exists()) await file.delete();
  }

  Future<void> _saveNow(AgentChatSession session) async {
    if (!_validId(session.id)) {
      throw ArgumentError.value(session.id, 'id', '会话 ID 无效');
    }
    final dir = await _resolveDirectory();
    if (!await dir.exists()) await dir.create(recursive: true);

    var payload = session.toJson();
    var encoded = jsonEncode(payload);
    if (encoded.length > maxFileBytes) {
      payload = _trimToBudget(session);
      encoded = jsonEncode(payload);
    }
    if (encoded.length > maxFileBytes) {
      throw StateError('会话数据超过本地保存上限');
    }

    final target = File(_pathFor(dir, session.id));
    final temp = File('${target.path}.tmp');
    await temp.writeAsString(encoded, flush: true);
    await temp.rename(target.path);
    await _prune(dir);
  }

  Future<void> _prune(Directory dir) async {
    final files = <File>[];
    await for (final entity in dir.list()) {
      if (entity is File && entity.path.endsWith('.json')) files.add(entity);
    }
    if (files.length <= maxSessions) return;
    final stats = <(File, DateTime)>[];
    for (final file in files) {
      stats.add((file, await file.lastModified()));
    }
    stats.sort((a, b) => a.$2.compareTo(b.$2));
    for (final entry in stats.take(files.length - maxSessions)) {
      try {
        await entry.$1.delete();
      } catch (_) {
        // A concurrent delete is fine; retention is best effort.
      }
    }
  }

  Future<AgentChatSession?> _readFile(File file) async {
    try {
      final raw = await file.readAsString();
      final decoded = jsonDecode(raw);
      if (decoded is! Map || decoded['schemaVersion'] != 1) return null;
      final id = decoded['id'];
      final title = decoded['title'];
      final createdAt = decoded['createdAtMs'];
      final updatedAt = decoded['updatedAtMs'];
      if (id is! String ||
          !_validId(id) ||
          title is! String ||
          createdAt is! int ||
          updatedAt is! int) {
        return null;
      }
      final messages = <AgentUiMessage>[];
      final rawMessages = decoded['messages'];
      if (rawMessages is List) {
        for (final rawMessage in rawMessages) {
          final message = _messageFromJson(rawMessage);
          if (message != null) messages.add(message);
        }
      }
      final modelMessages = <Map<String, Object?>>[];
      final rawModel = decoded['modelMessages'];
      if (rawModel is List) {
        for (final rawMessage in rawModel) {
          if (rawMessage is Map) {
            modelMessages.add(
                Map<String, Object?>.from(rawMessage.cast<dynamic, dynamic>()));
          }
        }
      }
      return AgentChatSession(
        id: id,
        title: title,
        createdAtMs: createdAt,
        updatedAtMs: updatedAt,
        messages: List.unmodifiable(messages),
        modelMessages: List.unmodifiable(modelMessages),
      );
    } catch (_) {
      return null;
    }
  }

  Future<Directory> _resolveDirectory() async {
    try {
      final base = await _directoryProvider();
      return base;
    } catch (_) {
      return Directory('${Directory.systemTemp.path}/fufujiii_agent_sessions');
    }
  }

  static Future<Directory> _defaultDirectory() async {
    final base = await getApplicationSupportDirectory();
    return Directory('${base.path}${Platform.pathSeparator}agent_sessions');
  }

  static String _pathFor(Directory dir, String id) =>
      '${dir.path}${Platform.pathSeparator}$id.json';

  static bool _validId(String id) =>
      RegExp(r'^[A-Za-z0-9_-]{8,64}$').hasMatch(id);
}

String createAgentSessionId({Random? random}) {
  final rng = random ?? Random.secure();
  final suffix = List<int>.generate(8, (_) => rng.nextInt(256))
      .map((byte) => byte.toRadixString(16).padLeft(2, '0'))
      .join();
  return 's${DateTime.now().millisecondsSinceEpoch.toRadixString(36)}_$suffix';
}

String agentSessionTitle(String firstUserText) {
  final normalized = firstUserText.replaceAll(RegExp(r'\s+'), ' ').trim();
  if (normalized.isEmpty) return '新对话';
  return normalized.length <= 28
      ? normalized
      : '${normalized.substring(0, 28)}…';
}

Map<String, Object?> _messageToJson(AgentUiMessage message) {
  final result = message.toolResult;
  return {
    'type': message.type.name,
    'content': message.content,
    'atMs': message.atMs,
    'isLocalFact': message.isLocalFact,
    if (result != null)
      'tool': {
        'toolName': result.toolName,
        'status': result.status.value,
        'atMs': result.atMs,
        'summary': result.summary,
        if (result.errorCode != null) 'errorCode': result.errorCode,
      },
  };
}

AgentUiMessage? _messageFromJson(Object? value) {
  if (value is! Map) return null;
  final typeName = value['type'];
  final content = value['content'];
  final atMs = value['atMs'];
  if (typeName is! String || content is! String || atMs is! int) return null;
  final type = AgentChatBubbleType.values
      .where((candidate) => candidate.name == typeName)
      .firstOrNull;
  if (type == null || type == AgentChatBubbleType.proposal) return null;

  AgentToolResult? toolResult;
  final rawTool = value['tool'];
  if (rawTool is Map) {
    final toolName = rawTool['toolName'];
    final statusName = rawTool['status'];
    final summary = rawTool['summary'];
    if (toolName is String && statusName is String && summary is String) {
      final status = AgentToolStatus.values
          .where((candidate) => candidate.value == statusName)
          .firstOrNull;
      if (status != null) {
        toolResult = AgentToolResult(
          toolCallId: toolName,
          toolName: toolName,
          status: status,
          atMs: rawTool['atMs'] is int ? rawTool['atMs'] as int : atMs,
          summary: summary,
          errorCode: rawTool['errorCode'] as String?,
        );
      }
    }
  }

  if (type == AgentChatBubbleType.toolResult && toolResult == null) {
    return null;
  }
  return AgentUiMessage(
    type: type,
    content: content,
    atMs: atMs,
    isLocalFact: value['isLocalFact'] == true,
    toolResult: toolResult,
  );
}

Iterable<T> _bounded<T>(List<T> values, int max) =>
    values.length <= max ? values : values.sublist(values.length - max);

List<Map<String, Object?>> _boundedModel(List<Map<String, Object?>> values) => [
      for (final message
          in _bounded(values, FileAgentSessionStore.maxModelMessages))
        Map<String, Object?>.from(message)
    ];

Map<String, Object?> _trimToBudget(AgentChatSession session) {
  var messages = session.messages;
  var modelMessages = session.modelMessages;
  while (messages.length > 20 || modelMessages.length > 20) {
    final dropUi = messages.length > 20;
    final dropModel = modelMessages.length > 20;
    if (dropUi) {
      messages = messages.sublist(messages.length - (messages.length ~/ 2));
    }
    if (dropModel) {
      modelMessages = modelMessages
          .sublist(modelMessages.length - (modelMessages.length ~/ 2));
    }
    final candidate = session
        .copyWith(
          messages: messages,
          modelMessages: modelMessages,
        )
        .toJson();
    if (jsonEncode(candidate).length <= FileAgentSessionStore.maxFileBytes) {
      return candidate;
    }
    if (!dropUi && !dropModel) break;
  }
  return session
      .copyWith(
        messages: _bounded(session.messages, 20).toList(),
        modelMessages: _bounded(session.modelMessages, 20).toList(),
      )
      .toJson();
}
