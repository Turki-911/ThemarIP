import 'dart:async';
import 'package:dio/dio.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:shared_preferences/shared_preferences.dart';
import '../config/api_config.dart';
import 'alert_service.dart';
import 'auth_service.dart';

class TransactionNotification {
  final String id;
  final String userId;
  final String transactionId;
  final String title;
  final String message;
  final DateTime createdAt;
  final bool isRead;

  TransactionNotification({
    required this.id,
    required this.userId,
    required this.transactionId,
    required this.title,
    required this.message,
    required this.createdAt,
    required this.isRead,
  });

  factory TransactionNotification.fromJson(Map<String, dynamic> json) {
    return TransactionNotification(
      id: json['id']?.toString() ?? '',
      userId: json['userId']?.toString() ?? '',
      transactionId: json['transactionId']?.toString() ?? '',
      title: json['title']?.toString() ?? 'New Transaction Detected',
      message: json['message']?.toString() ?? '',
      createdAt: json['createdAt'] != null
          ? (DateTime.tryParse(json['createdAt'].toString())?.toLocal() ?? DateTime.now())
          : DateTime.now(),
      isRead: json['isRead'] == true || json['isRead'] == 1,
    );
  }

  TransactionNotification copyWith({bool? isRead}) {
    return TransactionNotification(
      id: id,
      userId: userId,
      transactionId: transactionId,
      title: title,
      message: message,
      createdAt: createdAt,
      isRead: isRead ?? this.isRead,
    );
  }

  String get timeAgo {
    final diff = DateTime.now().difference(createdAt);
    if (diff.inSeconds < 60) return 'Just now';
    if (diff.inMinutes < 60) return '${diff.inMinutes}m ago';
    if (diff.inHours < 24) return '${diff.inHours}h ago';
    if (diff.inDays == 1) return 'Yesterday';
    if (diff.inDays < 7) return '${diff.inDays}d ago';
    return '${createdAt.day}/${createdAt.month}';
  }
}

class TransactionNotificationService {
  static const MethodChannel _channel = MethodChannel('themarip/notifications');
  static const String _prefEnabledKey = 'themarip_tx_notifications_enabled';
  static final Set<String> _shownLocalTxIds = <String>{};

  static bool get _isAndroid =>
      !kIsWeb && defaultTargetPlatform == TargetPlatform.android;

  static Future<Dio?> _authedDio() async {
    final token = await AuthService.getToken();
    if (token == null || token.isEmpty) return null;
    return Dio(BaseOptions(
      baseUrl: ApiConfig.baseUrl,
      connectTimeout: const Duration(seconds: 8),
      receiveTimeout: const Duration(seconds: 8),
      headers: {
        'Accept': 'application/json',
        'Authorization': 'Bearer $token',
      },
    ));
  }

  /// Fetch stored SMS transaction notifications for the signed-in user.
  static Future<List<TransactionNotification>> fetchHistory({int take = 50}) async {
    try {
      final dio = await _authedDio();
      if (dio == null) return [];
      final res = await dio.get('/notifications', queryParameters: {'take': take});
      if (res.statusCode == 200 && res.data is List) {
        return (res.data as List)
            .map((e) => TransactionNotification.fromJson(e as Map<String, dynamic>))
            .toList();
      }
    } catch (e) {
      debugPrint('TransactionNotificationService.fetchHistory error: $e');
    }
    return [];
  }

  static Future<bool> markAsRead(String notificationId) async {
    try {
      final dio = await _authedDio();
      if (dio == null) return false;
      final res = await dio.post('/notifications/$notificationId/read');
      return res.statusCode == 200;
    } catch (e) {
      debugPrint('TransactionNotificationService.markAsRead error: $e');
      return false;
    }
  }

  static Future<bool> markAllAsRead() async {
    try {
      final dio = await _authedDio();
      if (dio == null) return false;
      final res = await dio.post('/notifications/mark-all-read');
      return res.statusCode == 200;
    } catch (e) {
      debugPrint('TransactionNotificationService.markAllAsRead error: $e');
      return false;
    }
  }

  /// Register an FCM device token with the backend (for external push delivery).
  static Future<void> registerDeviceToken(String fcmToken, {bool enabled = true}) async {
    if (fcmToken.trim().isEmpty) return;
    try {
      final dio = await _authedDio();
      if (dio == null) return;
      final platform = kIsWeb
          ? 'web'
          : (defaultTargetPlatform == TargetPlatform.iOS ? 'ios' : 'android');
      await dio.post('/notifications/device-token', data: {
        'token': fcmToken.trim(),
        'platform': platform,
        'enabled': enabled,
      });
    } catch (e) {
      debugPrint('TransactionNotificationService.registerDeviceToken error: $e');
    }
  }

  static Future<bool> isEnabled() async {
    final prefs = await SharedPreferences.getInstance();
    final local = prefs.getBool(_prefEnabledKey) ?? true;
    if (_isAndroid) {
      try {
        final nativeEnabled = await _channel.invokeMethod<bool>('isEnabled');
        if (nativeEnabled != null) return nativeEnabled;
      } catch (_) {}
    }
    return local;
  }

  static Future<void> setEnabled(bool enabled) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setBool(_prefEnabledKey, enabled);
    if (_isAndroid) {
      try {
        await _channel.invokeMethod('setEnabled', {'enabled': enabled});
      } catch (_) {}
    }
    try {
      final dio = await _authedDio();
      await dio?.post('/notifications/preferences', data: {'enabled': enabled});
    } catch (e) {
      debugPrint('TransactionNotificationService.setEnabled sync notice: $e');
    }
  }

  static Future<bool> requestPermission() async {
    if (_isAndroid) {
      try {
        return await _channel.invokeMethod<bool>('requestPermission') == true;
      } catch (_) {
        return false;
      }
    }
    return true;
  }

  /// Shows a deduplicated local notification when a new SMS transaction is detected while the app is active.
  static Future<void> showLocalNotification({
    required String transactionId,
    required String title,
    required String body,
  }) async {
    if (transactionId.isEmpty || _shownLocalTxIds.contains(transactionId)) return;
    if (!await isEnabled()) return;
    _shownLocalTxIds.add(transactionId);

    if (_isAndroid) {
      try {
        await _channel.invokeMethod('showLocalNotification', {
          'transactionId': transactionId,
          'title': title,
          'body': body,
        });
        return;
      } catch (e) {
        debugPrint('TransactionNotificationService.showLocalNotification android error: $e');
      }
    }
    AlertService.notifyPlatform(title, body);
  }

  /// Listens for taps on OS notifications (both cold-start and background-resume).
  static void listenForNotificationTaps(void Function(String transactionId) onTap) {
    if (!_isAndroid) return;
    _channel.setMethodCallHandler((call) async {
      if (call.method == 'onNotificationTap') {
        final txId = call.arguments?.toString();
        if (txId != null && txId.isNotEmpty) {
          onTap(txId);
        }
      }
    });
    _channel.invokeMethod<String>('getInitialTransactionId').then((txId) {
      if (txId != null && txId.isNotEmpty) {
        onTap(txId);
      }
    }).catchError((_) {});
  }
}
