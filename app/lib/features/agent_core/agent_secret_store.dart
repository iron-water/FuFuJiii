import 'package:flutter/services.dart';

/// Opt-in, device-bound storage for the agent API key (`fufujiii.secrets.v1`).
///
/// The native side encrypts with an Android Keystore AES-GCM key and keeps the
/// ciphertext out of backups. Nothing is persisted unless the user explicitly
/// chooses "remember on this device"; callers keep the in-memory session key
/// path as the default.
class AgentSecretStore {
  AgentSecretStore({MethodChannel? channel})
      : _channel = channel ?? const MethodChannel('fufujiii.secrets.v1');

  static const _apiKeyName = 'agentApiKey';
  static const _maxLength = 4096;

  final MethodChannel _channel;

  /// Returns the remembered key, or null when none is stored or it became
  /// unreadable (the native side then discards it).
  Future<String?> readApiKey() async {
    final value = await _channel
        .invokeMethod<String>('read', const {'name': _apiKeyName});
    if (value == null || value.trim().isEmpty) return null;
    return value;
  }

  Future<bool> hasApiKey() async =>
      await _channel.invokeMethod<bool>('has', const {'name': _apiKeyName}) ??
      false;

  Future<void> rememberApiKey(String apiKey) async {
    final value = apiKey.trim();
    if (value.isEmpty ||
        value.length > _maxLength ||
        value.contains('\n') ||
        value.contains('\r')) {
      throw ArgumentError('invalid api key');
    }
    await _channel.invokeMethod<bool>(
      'write',
      {'name': _apiKeyName, 'value': value},
    );
  }

  Future<void> forgetApiKey() =>
      _channel.invokeMethod<bool>('delete', const {'name': _apiKeyName});
}
