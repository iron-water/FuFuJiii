import 'dart:convert';
import 'dart:io';

import 'package:path_provider/path_provider.dart';
import 'ai_policy_models.dart';

abstract class AiPolicyConfigStore {
  Future<AiPolicyConfig> load();
  Future<void> save(AiPolicyConfig config);
}

/// The type deliberately has no apiKey field, so secrets cannot be persisted.
class FileAiPolicyConfigStore implements AiPolicyConfigStore {
  FileAiPolicyConfigStore({Future<File> Function()? file})
      : _file = file ?? _defaultFile;
  final Future<File> Function() _file;
  static Future<File> _defaultFile() async {
    final directory = await getApplicationSupportDirectory();
    return File('${directory.path}/ai_policy_config.json');
  }

  @override
  Future<AiPolicyConfig> load() async {
    try {
      final file = await _file();
      if (!await file.exists()) return const AiPolicyConfig();
      final map = jsonDecode(await file.readAsString());
      if (map is! Map ||
          map.length != 2 ||
          map['fullEndpointUrl'] is! String ||
          map['model'] is! String) {
        throw const FormatException();
      }
      return AiPolicyConfig(
          fullEndpointUrl: map['fullEndpointUrl'], model: map['model']);
    } catch (_) {
      throw const AiPolicyException(
          'config_storage_error', '无法读取 AI 配置，请重新填写并保存。');
    }
  }

  @override
  Future<void> save(AiPolicyConfig config) async {
    try {
      final file = await _file();
      await file.parent.create(recursive: true);
      final temporary = File('${file.path}.tmp');
      await temporary.writeAsString(jsonEncode(config.toMap()), flush: true);
      await temporary.rename(file.path);
    } catch (_) {
      throw const AiPolicyException('config_storage_error', 'AI 配置保存失败，请重试。');
    }
  }
}
