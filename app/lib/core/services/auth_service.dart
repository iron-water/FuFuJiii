/*
 *
 *  * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 *  * Author : Pawan Nagar (https://github.com/akaMrNagar)
 *  *
 *  * This source code is licensed under the GPL-2.0 license license found in the
 *  * LICENSE file in the root directory of this source tree.
 *
 */

import 'package:flutter/foundation.dart';
import 'package:local_auth/local_auth.dart';

/// A service class responsible for authenticating user if needed.
class AuthService {
  /// Private constructor to enforce singleton pattern.
  AuthService._();

  /// Singleton instance of the [AuthService].
  static final AuthService instance = AuthService._();

  /// Auth instance
  final _auth = LocalAuthentication();

  /// Returns `TRUE` if the user verified successfully, otherwise `FALSE`.
  ///
  /// Device credentials (PIN/pattern/password) remain a valid fallback. Returns
  /// `NULL` only when the platform reports that no device authentication can
  /// be used at all.
  Future<bool?> authenticate() async {
    try {
      if (!await _auth.isDeviceSupported()) return null;
      return await _auth.authenticate(
        localizedReason: "解锁 FuFuJiii",
        options: const AuthenticationOptions(
          biometricOnly: false,
          stickyAuth: false,
        ),
      );
    } catch (e) {
      debugPrint("Failed to authenticate : ${e.toString()}");
      return false;
    }
  }
}
