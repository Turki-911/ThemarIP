import 'dart:async';
import 'dart:convert';
import 'package:shared_preferences/shared_preferences.dart';
import '../models/user_model.dart';
import 'sms_service.dart';

class AuthService {
  static const String _tokenKey = 'themarip_user_token';
  static const String _userKey = 'themarip_user_data';
  static const String _onboardingSeenKey = 'themarip_onboarding_seen';

  static Future<void> saveSession(UserModel user) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_tokenKey, user.token);
    await prefs.setString(_userKey, jsonEncode(user.toJson()));
    await prefs.setBool(_onboardingSeenKey, true);
    // Immediately push the permanent token and sender rules to native Android SMS receiver
    unawaited(SmsService.refreshSenders());
  }

  static Future<bool> hasSeenOnboarding() async {
    final prefs = await SharedPreferences.getInstance();
    return prefs.getBool(_onboardingSeenKey) ?? false;
  }

  static Future<void> markOnboardingSeen() async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setBool(_onboardingSeenKey, true);
  }

  static Future<void> resetOnboardingSeen() async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.remove(_onboardingSeenKey);
  }

  static Future<String?> getToken() async {
    final prefs = await SharedPreferences.getInstance();
    return prefs.getString(_tokenKey);
  }

  static Future<UserModel?> getUser() async {
    final prefs = await SharedPreferences.getInstance();
    final rawUser = prefs.getString(_userKey);
    if (rawUser != null) {
      try {
        return UserModel.fromJson(jsonDecode(rawUser));
      } catch (_) {}
    }
    return null;
  }

  static Future<void> clearSession({bool keepBackgroundSms = false}) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.remove(_tokenKey);
    await prefs.remove(_userKey);
    if (!keepBackgroundSms) {
      await prefs.remove(SmsService.askedKey);
      await SmsService.clear();
    }
  }
}
