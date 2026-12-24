import 'package:flutter/services.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

class AiPolicyApi {
  AiPolicyApi({MethodChannel? channel})
      : _channel = channel ?? const MethodChannel('fufujiii.supervision.v1');
  final MethodChannel _channel;

  Future<SupervisionSnapshot> commitDraft(
      {required String operationId,
      required List<SupervisionRule> baseRules,
      required List<SupervisionRule> rules}) async {
    final result =
        await _channel.invokeMapMethod<dynamic, dynamic>('commitDraft', {
      'operationId': operationId,
      'baseRules': baseRules.map((rule) => rule.toMap()).toList(),
      'rules': rules.map((rule) => rule.toMap()).toList(),
    });
    if (result == null) throw PlatformException(code: 'empty_snapshot');
    return SupervisionSnapshot.fromMap(result);
  }
}
