import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/notification_replies/notification_replies_models.dart';

import 'notification_replies_fixtures.dart';

void main() {
  test('fixed native whitespace includes BOM/NEL, preserves inner characters and raw ruleId', () {
    final units = [
      ...List.generate(5, (index) => 0x0009 + index),
      0x0020,
      0x0085,
      0x00a0,
      0x1680,
      ...List.generate(11, (index) => 0x2000 + index),
      0x2028,
      0x2029,
      0x202f,
      0x205f,
      0x3000,
      0xfeff,
    ];
    for (final unit in units) {
      final space = String.fromCharCode(unit);
      // The native snapshot must already contain trimmed text. Do not silently rewrite it.
      for (final text in [space, '${space}reply', 'reply$space']) {
        expect(
          () => NotificationReplyEntry.fromMap(entryMap(text: text)),
          throwsFormatException,
        );
      }
      expect(
        () => NotificationReplyEntry.fromMap({...entryMap(), 'ruleId': space}),
        throwsFormatException,
      );
    }
    final text = '首行\u0085中段\ufeff末行';
    final idWithWhitespace = '\ufeff 规则ID\u0085';
    final entry = NotificationReplyEntry.fromMap({
      ...entryMap(text: text),
      'ruleId': idWithWhitespace,
    });
    expect(entry.text, text);
    expect(entry.ruleId, idWithWhitespace);
    // Neither U+180E nor U+200B belongs to the frozen whitespace set.
    expect(
      NotificationReplyEntry.fromMap(entryMap(text: '\u180e\u200b')).text,
      '\u180e\u200b',
    );
  });

  test('isolated UTF16 surrogates are rejected in text and ruleId; valid pairs survive', () {
    final badUnits = [
      [0xd800],
      [0xdc00],
      [0xd800, 0x61],
      [0xdc00, 0xd800],
      [0xd800, 0xd800],
    ];
    for (final units in badUnits) {
      final malformed = String.fromCharCodes(units);
      expect(
        () => NotificationReplyEntry.fromMap(entryMap(text: malformed)),
        throwsFormatException,
      );
      expect(
        () => NotificationReplyEntry.fromMap({
          ...entryMap(),
          'ruleId': malformed,
        }),
        throwsFormatException,
      );
    }
    final pair = String.fromCharCodes([0xd83d, 0xde42]);
    expect(pair, '🙂');
    expect(NotificationReplyEntry.fromMap(entryMap(text: pair)).text, pair);
  });

  test('projection copies source maps/list, freezes entries, and preserves native order', () {
    final first = entryMap(receivedAtMs: 1);
    final last = entryMap(id: secondReplyId, receivedAtMs: 100);
    final raw = <Object?>[first, last];
    final value = ReplyInboxSnapshot.fromMap(inboxMap(raw));
    first['text'] = 'source modified';
    raw.clear();
    expect(value.schemaVersion, 1);
    expect(value.entries.map((entry) => entry.id), [replyId, secondReplyId]);
    expect(value.entries.first.text, replyText);
    expect(() => value.entries.clear(), throwsUnsupportedError);
    expect(() => value.entries[0] = value.entries.last, throwsUnsupportedError);
  });

  test('UTF16 boundaries preserve emoji/combining text without truncation', () {
    final emoji = List.filled(500, '🙂').join();
    final combining = List.filled(500, 'e\u0301').join();
    for (final text in [emoji, combining]) {
      expect(text.length, 1000);
      expect(NotificationReplyEntry.fromMap(entryMap(text: text)).text, text);
      expect(
        () => NotificationReplyEntry.fromMap(entryMap(text: '${text}x')),
        throwsFormatException,
      );
    }
    final ruleId80 = List.filled(40, '🙂').join();
    expect(
      NotificationReplyEntry.fromMap({...entryMap(), 'ruleId': ruleId80})
          .ruleId,
      ruleId80,
    );
    expect(
      () => NotificationReplyEntry.fromMap({
        ...entryMap(),
        'ruleId': '${ruleId80}x',
      }),
      throwsFormatException,
    );
    for (final text in ['', ' \n ', ' text ', 'text\n']) {
      expect(
        () => NotificationReplyEntry.fromMap(entryMap(text: text)),
        throwsFormatException,
      );
    }
  });

  test('strict envelopes reject missing/unknown fields, bad schema, size and duplicate IDs', () {
    final tooMany = List<Object?>.generate(
      51,
      (index) => entryMap(
        id: '10000000-0000-4000-8000-${index.toString().padLeft(12, '0')}',
      ),
    );
    final bad = <Object?>[
      null,
      [],
      {},
      {'entries': []},
      {'schemaVersion': 1},
      {...inboxMap(), 'schemaVersion': 1.0},
      {...inboxMap(), 'schemaVersion': true},
      {...inboxMap(), 'schemaVersion': 2},
      {...inboxMap(), 'extra': null},
      {...inboxMap(), 'entries': '[]'},
      inboxMap([null]),
      inboxMap([entryMap(), entryMap()]),
      inboxMap(tooMany),
    ];
    for (final value in bad) {
      expect(() => ReplyInboxSnapshot.fromMap(value), throwsFormatException);
    }
    expect(ReplyInboxSnapshot.fromMap(inboxMap([])).entries, isEmpty);
    expect(
      ReplyInboxSnapshot.fromMap(inboxMap(tooMany.take(50).toList())).entries,
      hasLength(50),
    );
  });

  test(
    'entry validates UUIDs, integer epoch, text, bool, and every exact key',
    () {
      final invalidUpdates = <Map<String, Object?>>[
        {'id': 'a0000000-0000-4000-8000-000000000001'.toUpperCase()},
        {'id': '$replyId\n'},
        {'id': '123'},
        {'ruleVersion': null},
        {'publicationId': 'not-a-uuid'},
        {'ruleId': ''},
        {'ruleId': ' \t '},
        {'ruleId': 42},
        {'receivedAtMs': -1},
        {'receivedAtMs': 253402300800000},
        {'receivedAtMs': 1.0},
        {'receivedAtMs': true},
        {'text': 5},
        {'reviewed': 'true'},
        {'reviewed': 1},
        {'unexpected': ''},
      ];
      for (final update in invalidUpdates) {
        expect(
          () => NotificationReplyEntry.fromMap({...entryMap(), ...update}),
          throwsFormatException,
        );
      }
      for (final key in entryMap().keys) {
        final missing = entryMap()..remove(key);
        expect(
          () => NotificationReplyEntry.fromMap(missing),
          throwsFormatException,
        );
      }
      expect(
        NotificationReplyEntry.fromMap(entryMap(receivedAtMs: 0)).receivedAtMs,
        0,
      );
      expect(
        NotificationReplyEntry.fromMap(entryMap(receivedAtMs: 253402300799999))
            .receivedAtMs,
        253402300799999,
      );
    },
  );
}
