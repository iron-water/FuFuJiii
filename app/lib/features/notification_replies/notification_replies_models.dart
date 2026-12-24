/// A reply is local text, never a command, a rule update, or an AI result.
class NotificationReplyEntry {
  const NotificationReplyEntry._({
    required this.id,
    required this.ruleId,
    required this.ruleVersion,
    required this.publicationId,
    required this.receivedAtMs,
    required this.text,
    required this.reviewed,
  });

  final String id;
  final String ruleId;
  final String ruleVersion;
  final String publicationId;
  final int receivedAtMs;
  final String text;
  final bool reviewed;

  factory NotificationReplyEntry.fromMap(Object? value) {
    final map = _exactMap(value, const {
      'id',
      'ruleId',
      'ruleVersion',
      'publicationId',
      'receivedAtMs',
      'text',
      'reviewed',
    });
    final id = map['id'];
    final ruleId = map['ruleId'];
    final ruleVersion = map['ruleVersion'];
    final publicationId = map['publicationId'];
    final receivedAtMs = map['receivedAtMs'];
    final text = map['text'];
    final reviewed = map['reviewed'];
    if (!isNotificationReplyId(id) ||
        !isNotificationReplyId(ruleVersion) ||
        !isNotificationReplyId(publicationId) ||
        ruleId is! String ||
        _trimReplyWhitespace(ruleId).isEmpty ||
        ruleId.length > 80 ||
        !_wellFormedUtf16(ruleId) ||
        text is! String ||
        _trimReplyWhitespace(text).isEmpty ||
        text != _trimReplyWhitespace(text) ||
        text.length > 1000 ||
        !_wellFormedUtf16(text) ||
        receivedAtMs is! int ||
        receivedAtMs < 0 ||
        receivedAtMs > 253402300799999 ||
        reviewed is! bool) {
      throw _invalidSnapshot();
    }
    // Dart String.length measures UTF-16 code units, including emoji surrogate pairs.
    // Preserve the native text exactly; malformed/untrimmed values are rejected, never truncated.
    return NotificationReplyEntry._(
      id: id as String,
      ruleId: ruleId,
      ruleVersion: ruleVersion as String,
      publicationId: publicationId as String,
      receivedAtMs: receivedAtMs,
      text: text,
      reviewed: reviewed,
    );
  }
}

/// Strict immutable projection. A malformed response must never become an empty success.
class ReplyInboxSnapshot {
  ReplyInboxSnapshot._(List<NotificationReplyEntry> entries)
    : entries = List<NotificationReplyEntry>.unmodifiable(entries);

  int get schemaVersion => 1;
  final List<NotificationReplyEntry> entries;

  factory ReplyInboxSnapshot.fromMap(Object? value) {
    final map = _exactMap(value, const {'schemaVersion', 'entries'});
    final version = map['schemaVersion'];
    final rawEntries = map['entries'];
    if (version is! int ||
        version != 1 ||
        rawEntries is! List ||
        rawEntries.length > 50) {
      throw _invalidSnapshot();
    }
    final entries = <NotificationReplyEntry>[];
    final ids = <String>{};
    for (final rawEntry in rawEntries) {
      final entry = NotificationReplyEntry.fromMap(rawEntry);
      if (!ids.add(entry.id)) throw _invalidSnapshot();
      entries.add(entry);
    }
    // Native append order is authoritative; a wall-clock change does not justify reordering.
    return ReplyInboxSnapshot._(entries);
  }
}

final _uuid = RegExp(
  r'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$',
);

bool isNotificationReplyId(Object? value) =>
    value is String && _uuid.matchAsPrefix(value)?.end == value.length;

Map<dynamic, dynamic> _exactMap(Object? value, Set<String> keys) {
  if (value is! Map ||
      value.length != keys.length ||
      !value.keys.every(keys.contains)) {
    throw _invalidSnapshot();
  }
  return value;
}

FormatException _invalidSnapshot() => const FormatException('本地回复数据格式无效。');

// Frozen with the native contract, independent of Dart/Kotlin runtime trim semantics.
bool _replyWhitespace(int unit) =>
    (unit >= 0x0009 && unit <= 0x000d) ||
    (unit >= 0x2000 && unit <= 0x200a) ||
    const {
      0x0020,
      0x0085,
      0x00a0,
      0x1680,
      0x2028,
      0x2029,
      0x202f,
      0x205f,
      0x3000,
      0xfeff,
    }.contains(unit);

String _trimReplyWhitespace(String value) {
  var start = 0;
  var end = value.length;
  while (start < end && _replyWhitespace(value.codeUnitAt(start))) {
    start++;
  }
  while (end > start && _replyWhitespace(value.codeUnitAt(end - 1))) {
    end--;
  }
  return value.substring(start, end);
}

bool _wellFormedUtf16(String value) {
  for (var index = 0; index < value.length; index++) {
    final unit = value.codeUnitAt(index);
    if (unit >= 0xd800 && unit <= 0xdbff) {
      if (++index >= value.length) return false;
      final next = value.codeUnitAt(index);
      if (next < 0xdc00 || next > 0xdfff) return false;
    } else if (unit >= 0xdc00 && unit <= 0xdfff) {
      return false;
    }
  }
  return true;
}
