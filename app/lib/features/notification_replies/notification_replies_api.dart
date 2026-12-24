import 'package:flutter/services.dart';

import 'notification_replies_models.dart';

export 'notification_replies_models.dart';

/// No cache, local persistence, background subscription, or network in the Flutter client.
/// Subclass to inject a fake into NotificationRepliesScreen.
class NotificationRepliesApi {
  NotificationRepliesApi({MethodChannel? channel})
    : _channel = channel ?? const MethodChannel('fufujiii.notificationReplies.v1');

  final MethodChannel _channel;

  Future<ReplyInboxSnapshot> getSnapshot() async => ReplyInboxSnapshot.fromMap(
    await _channel.invokeMethod<Object?>('getSnapshot'),
  );

  Future<ReplyInboxSnapshot> markReviewed(String id) async {
    if (!isNotificationReplyId(id)) {
      throw ArgumentError('回复 ID 无效。');
    }
    final snapshot = ReplyInboxSnapshot.fromMap(
      await _channel.invokeMethod<Object?>('markReviewed', {'id': id}),
    );
    // A valid envelope alone is not confirmation that this particular write succeeded.
    if (!snapshot.entries.any((entry) => entry.id == id && entry.reviewed)) {
      throw const FormatException('原生接口未确认已查看状态。');
    }
    return snapshot;
  }
}
