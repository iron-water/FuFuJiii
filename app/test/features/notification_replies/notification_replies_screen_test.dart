import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/notification_replies/notification_replies_api.dart';
import 'package:mindful/features/notification_replies/notification_replies_screen.dart';

import 'notification_replies_fixtures.dart';

final _refresh = find.byKey(const Key('notification-replies-refresh'));
final _review = find.byKey(
  const ValueKey('notification-reply-review-$replyId'),
);
final _goal = find.byKey(const ValueKey('notification-reply-goal-$replyId'));
final _supervision = find.byKey(const Key('notification-replies-supervision'));
final _error = find.byKey(const Key('notification-replies-error'));

Future<void> showInbox(
  WidgetTester tester,
  FakeRepliesApi api, {
  FutureOr<void> Function(String)? onGoal,
  FutureOr<void> Function()? onSupervision,
}) async {
  tester.view.physicalSize = const Size(1000, 1800);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.resetPhysicalSize);
  addTearDown(tester.view.resetDevicePixelRatio);
  await tester.pumpWidget(
    MaterialApp(
      home: NotificationRepliesScreen(
        api: api,
        onUseAsGoal: onGoal,
        onOpenSupervision: onSupervision,
      ),
    ),
  );
  await tester.pump();
}

void resume(WidgetTester tester) {
  tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
  tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
}

void main() {
  testWidgets('loading is not an empty success; confirmed empty snapshot is', (
    tester,
  ) async {
    final gate = Completer<ReplyInboxSnapshot>();
    final api = FakeRepliesApi()..read = () => gate.future;
    await showInbox(tester, api);
    expect(find.byKey(const Key('notification-replies-empty')), findsNothing);
    expect(tester.widget<IconButton>(_refresh).onPressed, isNull);
    gate.complete(ReplyInboxSnapshot.fromMap(inboxMap([])));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('notification-replies-empty')), findsOneWidget);
    expect(_error, findsNothing);
  });

  testWidgets(
    'renders plain text/source/status honestly, no automatic mark or polling; unwired disabled',
    (tester) async {
      final api = FakeRepliesApi();
      await showInbox(tester, api);
      await tester.pumpAndSettle();
      expect(find.text(replyText), findsOneWidget);
      expect(
        tester
            .widget<SelectableText>(
              find.byKey(const ValueKey('notification-reply-text-$replyId')),
            )
            .data,
        replyText,
      );
      expect(find.textContaining('本机收到时间（本地）'), findsOneWidget);
      expect(find.text('来自监督提醒'), findsOneWidget);
      expect(find.textContaining('rule-来源-1'), findsNothing);
      expect(find.textContaining(replyId), findsNothing);
      expect(find.text('待查看'), findsOneWidget);
      expect(find.textContaining('未调整规则、未发送AI'), findsOneWidget);
      expect(find.textContaining('暂不可用'), findsNWidgets(2));
      expect(tester.widget<FilledButton>(_goal).onPressed, isNull);
      expect(tester.widget<OutlinedButton>(_supervision).onPressed, isNull);
      await tester.pump(const Duration(minutes: 1));
      expect(api.reads, 1);
      expect(api.markedIds, isEmpty);
    },
  );

  testWidgets(
    'first invalid snapshot is an error, never an empty inbox success',
    (tester) async {
      final api = FakeRepliesApi()
        ..read = () async =>
            ReplyInboxSnapshot.fromMap({'schemaVersion': 1, 'entries': null});
      await showInbox(tester, api);
      await tester.pumpAndSettle();
      expect(_error, findsOneWidget);
      expect(find.byKey(const Key('notification-replies-empty')), findsNothing);
      expect(api.markedIds, isEmpty);
    },
  );

  testWidgets(
    'failed refresh keeps the previous list and does not echo exception body',
    (tester) async {
      final api = FakeRepliesApi();
      await showInbox(tester, api);
      api.read = () async => throw PlatformException(
        code: 'storage_error',
        message: 'SECRET-EXCEPTION',
      );
      await tester.tap(_refresh);
      await tester.pumpAndSettle();
      expect(find.text(replyText), findsOneWidget);
      expect(_error, findsOneWidget);
      expect(find.textContaining('SECRET-EXCEPTION'), findsNothing);
      expect(find.byKey(const Key('notification-replies-empty')), findsNothing);
    },
  );

  testWidgets(
    'mark waits for native snapshot and blocks duplicate operations',
    (tester) async {
      final gate = Completer<ReplyInboxSnapshot>();
      final api = FakeRepliesApi()..mark = (_) => gate.future;
      await showInbox(tester, api, onGoal: (_) {}, onSupervision: () {});
      // Invoke twice before the next frame as well as attempting a second tap during the request.
      final onPressed = tester.widget<OutlinedButton>(_review).onPressed!;
      onPressed();
      onPressed();
      await tester.pump();
      expect(api.markedIds, [replyId]);
      expect(find.text('待查看'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(_review).onPressed, isNull);
      expect(tester.widget<FilledButton>(_goal).onPressed, isNull);
      expect(tester.widget<IconButton>(_refresh).onPressed, isNull);
      gate.complete(inbox(reviewed: true));
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsNothing);
      expect(tester.widget<OutlinedButton>(_review).onPressed, isNull);
      expect(api.markedIds, [replyId]);
    },
  );

  testWidgets(
    'failed save retains pending text; explicit retry succeeds without fake success',
    (tester) async {
      final api = FakeRepliesApi()
        ..mark = (_) async =>
            throw PlatformException(code: 'storage_error', message: replyText);
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsOneWidget);
      expect(find.text(replyText), findsOneWidget);
      expect(find.textContaining('未能确认已查看状态已保存'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(_review).onPressed, isNotNull);
      api.mark = (_) async => inbox(reviewed: true);
      await tester.tap(_review);
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsNothing);
      expect(_error, findsNothing);
      expect(api.markedIds, [replyId, replyId]);
    },
  );

  testWidgets(
    'valid envelope without target reviewed is not a successful mark',
    (tester) async {
      final api = FakeRepliesApi()
        ..mark = (_) async => ReplyInboxSnapshot.fromMap(inboxMap([]));
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsOneWidget);
      expect(find.text(replyText), findsOneWidget);
      expect(find.byKey(const Key('notification-replies-empty')), findsNothing);
      expect(_error, findsOneWidget);
    },
  );

  testWidgets(
    'older resume read cannot overwrite a newer read followed by a successful write',
    (tester) async {
      final api = FakeRepliesApi();
      await showInbox(tester, api);
      final oldRead = Completer<ReplyInboxSnapshot>();
      api.read = () => oldRead.future;
      resume(tester);
      await tester.pump();
      final newRead = Completer<ReplyInboxSnapshot>();
      api.read = () => newRead.future;
      resume(tester);
      await tester.pump();
      newRead.complete(inbox());
      await tester.pumpAndSettle();
      await tester.tap(_review);
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsNothing);
      oldRead.complete(
        inbox(),
      ); // old pending snapshot arrives after reviewed snapshot
      await tester.pumpAndSettle();
      expect(find.text('待查看'), findsNothing);
      expect(tester.widget<OutlinedButton>(_review).onPressed, isNull);
      expect(api.markedIds, [replyId]);
    },
  );

  testWidgets(
    'resume during write defers one refresh and preserves save failure message',
    (tester) async {
      final gate = Completer<ReplyInboxSnapshot>();
      final api = FakeRepliesApi()..mark = (_) => gate.future;
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pump();
      resume(tester);
      resume(tester);
      await tester.pump();
      expect(api.reads, 1);
      gate.completeError(
        PlatformException(code: 'storage_error', message: 'PRIVATE'),
      );
      await tester.pumpAndSettle();
      expect(api.reads, 2);
      expect(find.text('待查看'), findsOneWidget);
      expect(_error, findsOneWidget);
      expect(find.textContaining('最新状态仍为待查看'), findsOneWidget);
      expect(find.textContaining('PRIVATE'), findsNothing);
    },
  );

  testWidgets(
    'resume success clears a previous read error without requiring manual refresh',
    (tester) async {
      final api = FakeRepliesApi()
        ..read = () async => throw StateError('private read error');
      await showInbox(tester, api);
      await tester.pumpAndSettle();
      expect(_error, findsOneWidget);
      api.read = () async => inbox();
      resume(tester);
      await tester.pumpAndSettle();
      expect(_error, findsNothing);
      expect(find.text(replyText), findsOneWidget);
      expect(find.text('待查看'), findsOneWidget);
    },
  );

  testWidgets(
    'failed mark followed by queued durable reviewed snapshot reconciles the failure visibly',
    (tester) async {
      final gate = Completer<ReplyInboxSnapshot>();
      final api = FakeRepliesApi()..mark = (_) => gate.future;
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pump();
      api.read = () async => inbox(reviewed: true);
      resume(tester); // native getSnapshot can retry its pending commit and now confirm reviewed
      await tester.pump();
      expect(api.reads, 1);
      gate.completeError(
        PlatformException(code: 'storage_error', message: 'PRIVATE-SAVE'),
      );
      await tester.pumpAndSettle();
      expect(api.reads, 2);
      expect(find.text('待查看'), findsNothing);
      expect(_error, findsNothing);
      expect(
        find.byKey(const Key('notification-replies-notice')),
        findsOneWidget,
      );
      expect(find.textContaining('上次标记未能确认保存；已重新核对'), findsOneWidget);
      expect(find.textContaining('已有列表已保留'), findsNothing);
      expect(find.textContaining('PRIVATE-SAVE'), findsNothing);
      expect(api.markedIds, [replyId]);
    },
  );

  testWidgets(
    'queued read missing a failed target adopts the current list but does not claim the mark succeeded',
    (tester) async {
      final gate = Completer<ReplyInboxSnapshot>();
      final api = FakeRepliesApi()..mark = (_) => gate.future;
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pump();
      api.read = () async => ReplyInboxSnapshot.fromMap(inboxMap([]));
      resume(tester);
      gate.completeError(PlatformException(code: 'storage_error'));
      await tester.pumpAndSettle();
      expect(api.reads, 2);
      expect(
        find.byKey(const Key('notification-replies-empty')),
        findsOneWidget,
      );
      expect(_error, findsOneWidget);
      expect(find.textContaining('无法核对上次标记结果'), findsOneWidget);
      expect(
        find.byKey(const Key('notification-replies-notice')),
        findsNothing,
      );
      expect(find.textContaining('已有列表已保留'), findsNothing);
    },
  );

  testWidgets(
    'dispose during first read ignores late result and error without setState',
    (tester) async {
      for (final fail in [false, true]) {
        final gate = Completer<ReplyInboxSnapshot>();
        final api = FakeRepliesApi()..read = () => gate.future;
        await showInbox(tester, api);
        await tester.pumpWidget(const MaterialApp(home: SizedBox()));
        if (fail) {
          gate.completeError(StateError('late-read'));
        } else {
          gate.complete(inbox());
        }
        await tester.pumpAndSettle();
        expect(tester.takeException(), isNull);
      }
    },
  );

  testWidgets(
    'dispose during save ignores late failure and causes no extra read',
    (tester) async {
      final gate = Completer<ReplyInboxSnapshot>();
      final api = FakeRepliesApi()..mark = (_) => gate.future;
      await showInbox(tester, api);
      await tester.tap(_review);
      await tester.pump();
      resume(tester); // queue a refresh, then close before write returns
      await tester.pumpWidget(const MaterialApp(home: SizedBox()));
      gate.completeError(StateError('late-save'));
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
      expect(api.reads, 1);
    },
  );

  testWidgets(
    'goal callback receives original Unicode plain text once; late failure after close is ignored',
    (tester) async {
      final gate = Completer<void>();
      final api = FakeRepliesApi();
      final goals = <String>[];
      await showInbox(
        tester,
        api,
        onGoal: (text) {
          goals.add(text);
          return gate.future;
        },
      );
      final onPressed = tester.widget<FilledButton>(_goal).onPressed!;
      onPressed();
      onPressed();
      await tester.pump();
      expect(goals, [replyText]);
      expect(api.markedIds, isEmpty);
      expect(find.text('待查看'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(_review).onPressed, isNull);
      await tester.pumpWidget(const MaterialApp(home: SizedBox()));
      gate.completeError(StateError('late-callback'));
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
      expect(api.markedIds, isEmpty);
    },
  );

  testWidgets(
    'sync and async callback errors are safe and retryable; supervision is generic only',
    (tester) async {
      final api = FakeRepliesApi();
      var goalCalls = 0;
      var supervisionCalls = 0;
      await showInbox(
        tester,
        api,
        onGoal: (_) async {
          goalCalls++;
          throw StateError('SECRET-GOAL');
        },
        onSupervision: () {
          supervisionCalls++;
          throw StateError('SECRET-SUPERVISION');
        },
      );
      await tester.tap(_goal);
      await tester.pumpAndSettle();
      expect(find.textContaining('未能打开策略草案'), findsOneWidget);
      expect(find.textContaining('SECRET-GOAL'), findsNothing);
      await tester.tap(_goal);
      await tester.pumpAndSettle();
      expect(goalCalls, 2);
      await tester.tap(_supervision);
      await tester.pumpAndSettle();
      expect(supervisionCalls, 1);
      expect(find.textContaining('未能打开监督页'), findsOneWidget);
      expect(find.textContaining('SECRET-SUPERVISION'), findsNothing);
      expect(find.text('可在监督页查看和调整规则。'), findsOneWidget);
      expect(api.markedIds, isEmpty);
    },
  );

  testWidgets(
    'successful navigation callbacks do not mark or consume the reply',
    (tester) async {
      final api = FakeRepliesApi();
      final goals = <String>[];
      var supervisionCalls = 0;
      await showInbox(
        tester,
        api,
        onGoal: goals.add,
        onSupervision: () {
          supervisionCalls++;
        },
      );
      await tester.tap(_goal);
      await tester.pumpAndSettle();
      await tester.tap(_supervision);
      await tester.pumpAndSettle();
      expect(goals, [replyText]);
      expect(supervisionCalls, 1);
      expect(api.markedIds, isEmpty);
      expect(find.text('待查看'), findsOneWidget);
      expect(_error, findsNothing);
    },
  );

  testWidgets(
    'API replacement ignores old write and its finally cannot unblock the new read',
    (tester) async {
      final oldWrite = Completer<ReplyInboxSnapshot>();
      final oldApi = FakeRepliesApi()..mark = (_) => oldWrite.future;
      await showInbox(tester, oldApi);
      await tester.tap(_review);
      await tester.pump();
      final newRead = Completer<ReplyInboxSnapshot>();
      final newApi = FakeRepliesApi()..read = () => newRead.future;
      await tester.pumpWidget(
        MaterialApp(home: NotificationRepliesScreen(api: newApi)),
      );
      oldWrite.complete(inbox(reviewed: true));
      await tester.pump();
      expect(tester.widget<IconButton>(_refresh).onPressed, isNull);
      newRead.complete(inbox(text: '新来源回复'));
      await tester.pumpAndSettle();
      expect(find.text('新来源回复'), findsOneWidget);
      expect(find.text(replyText), findsNothing);
      expect(find.text('待查看'), findsOneWidget);
    },
  );
}
