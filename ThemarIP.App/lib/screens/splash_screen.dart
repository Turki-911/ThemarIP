import 'dart:async';
import 'package:flutter/material.dart';
import '../config/api_config.dart';
import '../config/app_theme.dart';
import '../services/auth_service.dart';
import '../services/bank_setup_service.dart';
import '../services/sms_service.dart';

/// App startup router:
/// - If a signed-in account/session exists -> goes straight to the app (never shows Onboarding).
/// - If this device has already completed onboarding / used an account before -> goes to Login.
/// - Only shows Onboarding on first launch when no account exists yet.
class SplashScreen extends StatefulWidget {
  const SplashScreen({super.key});

  @override
  State<SplashScreen> createState() => _SplashScreenState();
}

class _SplashScreenState extends State<SplashScreen> {
  @override
  void initState() {
    super.initState();
    _bootstrap();
  }

  Future<void> _bootstrap() async {
    await ApiConfig.loadSavedHost();
    final token = await AuthService.getToken();
    if (!mounted) return;

    if (token != null && token.isNotEmpty) {
      await AuthService.markOnboardingSeen();
      unawaited(SmsService.refreshSenders());
      if (!mounted) return;
      await BankSetupService.routeAfterAuth(context);
      return;
    }

    final seenOnboarding = await AuthService.hasSeenOnboarding();
    if (!mounted) return;
    Navigator.of(context).pushReplacementNamed(
      seenOnboarding ? '/login' : '/onboarding',
    );
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      backgroundColor: const Color(0xFFF8FAFC),
      body: Center(
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            SizedBox(
              width: 72,
              height: 72,
              child: Image.asset(
                'assets/themarip_logo_transparent.png',
                fit: BoxFit.contain,
                errorBuilder: (_, _, _) => const Icon(
                  Icons.auto_awesome_rounded,
                  color: AppTheme.primaryPurple,
                  size: 48,
                ),
              ),
            ),
            const SizedBox(height: 18),
            const SizedBox(
              width: 24,
              height: 24,
              child: CircularProgressIndicator(
                strokeWidth: 2.5,
                color: AppTheme.primaryPurple,
              ),
            ),
          ],
        ),
      ),
    );
  }
}
