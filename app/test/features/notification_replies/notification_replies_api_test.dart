import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/notification_replies/notification_replies_api.dart';

import 'notification_replies_fixtures.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  const channel = MethodChannel('fufujiii.notificationReplies.v1');
  final messenger =
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  test('default channel sends null read arguments and only the ID for markReviewed', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return inboxMap([entryMap(reviewed: call.method == 'markReviewed')]);
    });
    final api = NotificationRepliesApi();
    expect((await api.getSnapshot()).entries.single.reviewed, false);
    expect((await api.markReviewed(replyId)).entries.single.reviewed, true);
    expect(calls.map((call) => call.method), ['getSnapshot', 'markReviewed']);
    expect(calls.first.arguments, isNull);
    expect(calls.last.arguments, {'id': replyId});
  });

  test('null, wrong schema and corrupted entries are errors rather than empty success', () async {
    final api = NotificationRepliesApi();
    for (final response in [
      null,
      [],
      {
        'schemaVersion': 1,
        'entries': [null],
      },
    ]) {
      messenger.setMockMethodCallHandler(channel, (_) async => response);
      await expectLater(api.getSnapshot(), throwsFormatException);
    }
  });

  test('mark acknowledgement must contain this ID as reviewed', () async {
    final api = NotificationRepliesApi();
    for (final response in [
      inboxMap([]),
      inboxMap(),
      inboxMap([entryMap(id: secondReplyId, reviewed: true)]),
    ]) {
      messenger.setMockMethodCallHandler(channel, (_) async => response);
      await expectLater(api.markReviewed(replyId), throwsFormatException);
    }
  });

  test('invalid IDs never invoke native and native storage failure remains failure', () async {
    var calls = 0;
    messenger.setMockMethodCallHandler(channel, (_) async {
      calls++;
      throw PlatformException(
        code: 'storage_error',
        message: 'private native detail',
      );
    });
    final api = NotificationRepliesApi();
    for (final id in ['', 'oops', '$replyId\n']) {
      await expectLater(api.markReviewed(id), throwsArgumentError);
    }
    expect(calls, 0);
    await expectLater(
      api.markReviewed(replyId),
      throwsA(isA<PlatformException>()),
    );
    expect(calls, 1);
  });
}
