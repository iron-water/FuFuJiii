import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/features/agent_core/agent_progress_guard.dart';

void main() {
  AgentToolCall call({String name = 'sandbox.status', Map<String, Object?> args = const {}}) =>
      AgentToolCall(toolCallId: 'call', toolName: name, arguments: args);
  AgentToolResult receipt({String facts = 'ready', int at = 1}) => AgentToolResult(
      toolCallId: 'call-$at', toolName: 'sandbox.status', status: AgentToolStatus.completed,
      atMs: at, summary: 'status', modelVisibleSummary: facts);

  test('stops on third unchanged read, ignoring IDs and timestamps', () {
    final guard = AgentProgressGuard();
    expect(guard.recordRead(call(), receipt()), false);
    expect(guard.recordRead(call(), receipt(at: 2)), false);
    expect(guard.recordRead(call(), receipt(at: 3)), true);
  });
  test('changed evidence resets only the matching query', () {
    final guard = AgentProgressGuard();
    guard.recordRead(call(), receipt());
    guard.recordRead(call(), receipt());
    expect(guard.recordRead(call(), receipt(facts: 'installing')), false);
    expect(guard.recordRead(call(), receipt(facts: 'installing')), false);
  });
  test('interleaving cannot hide a repeated query', () {
    final guard = AgentProgressGuard();
    for (var i = 0; i < 2; i++) {
      expect(guard.recordRead(call(), receipt()), false);
      guard.recordRead(call(name: 'device.status'), receipt(facts: '$i'));
    }
    expect(guard.recordRead(call(), receipt()), true);
  });
  test('canonical argument order matches and different arguments do not', () {
    final guard = AgentProgressGuard();
    guard.recordRead(call(args: {'a': 1, 'b': 2}), receipt());
    guard.recordRead(call(args: {'b': 2, 'a': 1}), receipt());
    expect(guard.recordRead(call(args: {'a': 2, 'b': 2}), receipt()), false);
    expect(guard.recordRead(call(args: {'a': 1, 'b': 2}), receipt()), true);
  });
  test('new turn instance resets history; stored query count is bounded', () {
    final guard = AgentProgressGuard();
    for (var i = 0; i < 40; i++) {
      guard.recordRead(call(args: {'i': i}), receipt());
    }
    expect(guard.recordRead(call(args: {'i': 0}), receipt()), false);
    expect(AgentProgressGuard().recordRead(call(), receipt()), false);
  });
}
