import 'agent_models.dart';

/// Per-turn, bounded no-progress detection. Only public facts participate;
/// call IDs/timestamps and private local data cannot hide a repeated result.
/// This is a FuFuJiii implementation, not imported upstream detector code.
class AgentProgressGuard {
  static const repeatLimit = 3;
  static const entryLimit = 32;
  final Map<String, ({String evidence, int repeats})> _reads = {};

  bool recordRead(AgentToolCall call, AgentToolResult result) {
    final key = canonicalJson([call.toolName, call.arguments]);
    final evidence = canonicalJson([
      result.status.value,
      result.errorCode,
      result.modelVisibleSummary ?? result.summary,
    ]);
    final previous = _reads.remove(key);
    final repeats = previous?.evidence == evidence ? previous!.repeats + 1 : 1;
    _reads[key] = (evidence: evidence, repeats: repeats);
    while (_reads.length > entryLimit) {
      _reads.remove(_reads.keys.first);
    }
    return repeats >= repeatLimit;
  }
}
