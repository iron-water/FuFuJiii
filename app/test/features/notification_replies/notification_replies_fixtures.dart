import 'package:mindful/features/notification_replies/notification_replies_api.dart';

const replyId = '10000000-0000-4000-8000-000000000001';
const secondReplyId = '10000000-0000-4000-8000-000000000002';
const ruleVersion = '20000000-0000-4000-8000-000000000001';
const publicationId = '30000000-0000-4000-8000-000000000001';
const replyText = '先休息🙂\n<b>保留为原文</b>，不要自动执行';

Map<String, Object?> entryMap({
  String id = replyId,
  String text = replyText,
  bool reviewed = false,
  int receivedAtMs = 1700000000000,
}) => {
  'id': id,
  'ruleId': 'rule-来源-1',
  'ruleVersion': ruleVersion,
  'publicationId': publicationId,
  'receivedAtMs': receivedAtMs,
  'text': text,
  'reviewed': reviewed,
};

Map<String, Object?> inboxMap([List<Object?>? entries]) => {
  'schemaVersion': 1,
  'entries': entries ?? [entryMap()],
};

ReplyInboxSnapshot inbox({bool reviewed = false, String text = replyText}) =>
    ReplyInboxSnapshot.fromMap(
      inboxMap([entryMap(reviewed: reviewed, text: text)]),
    );

class FakeRepliesApi extends NotificationRepliesApi {
  Future<ReplyInboxSnapshot> Function()? read;
  Future<ReplyInboxSnapshot> Function(String id)? mark;
  int reads = 0;
  final markedIds = <String>[];

  @override
  Future<ReplyInboxSnapshot> getSnapshot() async {
    reads++;
    return await (read?.call() ?? Future.value(inbox()));
  }

  @override
  Future<ReplyInboxSnapshot> markReviewed(String id) async {
    markedIds.add(id);
    return await (mark?.call(id) ?? Future.value(inbox(reviewed: true)));
  }
}
