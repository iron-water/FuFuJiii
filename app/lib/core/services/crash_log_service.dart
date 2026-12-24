// ignore_for_file: empty_catches

/*
 *
 *  * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 *  * Author : Pawan Nagar (https://github.com/akaMrNagar)
 *  *
 *  * This source code is licensed under the GPL-2.0 license license found in the
 *  * LICENSE file in the root directory of this source tree.
 *
 */

import 'package:drift/drift.dart';
import 'package:flutter_animate/flutter_animate.dart';
import 'package:mindful/core/database/app_database.dart';
import 'package:mindful/core/services/drift_db_service.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/core/utils/date_time_utils.dart';

/// A service class responsible for logging Crashes in the Isar database.
class CrashLogService {
  /// Private constructor to enforce singleton pattern.
  CrashLogService._();

  /// Singleton instance of the [CrashLogService].
  static CrashLogService instance = CrashLogService._();

  /// Load logs from native side and insert them to drift db then clear them on native side
  /// Must be called after initializing [MethodChannelService] and [DriftDbService]
  Future<void> loadLogsFromNativeToDriftDb() async {
    try {
      /// Load logs
      final nativeLogs =
          await MethodChannelService.instance.getNativeCrashLogs();

      if (nativeLogs.isEmpty) return;

      /// Insert logs to db
      await DriftDbService.instance.driftDb.dynamicRecordsDao
          .insertCrashLogs(nativeLogs);

      /// Clear logs on native side
      await MethodChannelService.instance.clearNativeCrashLogs();

      /// Remove logs older than 1 month from db
      await DriftDbService.instance.driftDb.dynamicRecordsDao
          .removeCrashLogOlderThanDate(dateToday.subtract(30.days));
    } catch (e) {}
  }

  /// Create a [CrashLog] object from the provided information and stores it in the database
  ///
  /// 这是全局未捕获异常的最后一站：初始化期 [MethodChannelService.deviceInfo] 还是
  /// 未赋值的 late 字段、数据库也可能尚未就绪，任何二次抛出都会让崩溃收集自身雪崩，
  /// 并丢掉原始堆栈。因此版本号取安全值，整体失败静默放弃。
  void recordCrashError(String error, String stackTrace) async {
    try {
      final crashLog = CrashLogsTableCompanion.insert(
        appVersion: Value(_appVersionOrFallback()),
        error: Value(error),
        stackTrace: Value(stackTrace),
        timeStamp: Value(DateTime.now()),
      );

      await DriftDbService.instance.driftDb.dynamicRecordsDao
          .insertCrashLog(crashLog);
    } catch (_) {
      // Deliberately ignored: never let crash reporting throw during a crash.
    }
  }

  String _appVersionOrFallback() {
    try {
      return MethodChannelService.instance.deviceInfo.mindfulVersion;
    } catch (_) {
      return 'unknown_during_init';
    }
  }
}
