import 'dart:async';

import 'package:flutter/material.dart';
import 'package:mobile_scanner/mobile_scanner.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../sync/session.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/type.dart';
import 'connect_screens.dart';

/// The camera on the restaurant's QR code (drawing 04). Dark by day too, so that the picture is easy to see. Nothing is
/// recorded; the picture never leaves the phone.
class ScanScreen extends StatefulWidget {
  const ScanScreen({this.camera, super.key});

  /// Only the tests and the pictures put something else in the camera's place.
  final Widget? camera;

  static Future<void> open(BuildContext context, {bool replace = false}) {
    final route = MaterialPageRoute<void>(builder: (_) => const ScanScreen());
    return replace ? Navigator.of(context).pushReplacement(route) : Navigator.of(context).push(route);
  }

  @override
  State<ScanScreen> createState() => _ScanScreenState();
}

class _ScanScreenState extends State<ScanScreen> {
  /// What the QR code of a courier begins with (docs/orders/couriers.md).
  static const _prefix = 'WASLA-KURYE:';

  late final MobileScannerController? _camera = widget.camera == null
      ? MobileScannerController(formats: const [BarcodeFormat.qrCode])
      : null;
  CodeFailure? _failure;
  String? _refused;
  var _asking = false;
  var _cameraOff = false;

  @override
  void dispose() {
    unawaited(_camera?.dispose());
    super.dispose();
  }

  Future<void> _seen(BarcodeCapture capture) async {
    final code = capture.barcodes.firstOrNull?.rawValue;
    // The same code stays in the picture: it is asked about once.
    if (code == null || _asking || code == _refused) return;
    if (!code.startsWith(_prefix)) {
      // Somebody else's QR code, of a menu or a payment. What stands in it is nobody's business, so it is not sent.
      setState(() => _failure = CodeFailure.invalid);
      return;
    }
    setState(() {
      _asking = true;
      _failure = null;
    });
    CodeFailure? failure;
    try {
      final owner = await AppScope.read(context).session.lookAt(code);
      if (!mounted) return;
      await CodeOwnerScreen.open(context, owner);
      _refused = code;
    } on CodeRefused catch (refused) {
      failure = refused.failure;
      // Without an answer the next look may have one.
      _refused = failure == CodeFailure.noAnswer ? null : code;
      if (failure == CodeFailure.noAnswer) await Future<void>.delayed(const Duration(seconds: 2));
    }
    if (!mounted) return;
    setState(() {
      _asking = false;
      _failure = failure;
    });
  }

  @override
  Widget build(BuildContext context) => Theme(
    data: courierTheme(Brightness.dark),
    child: Builder(
      builder: (context) {
        final colors = context.colors;
        final texts = Texts.of(context);
        return CourierPage(
          heading: texts.scanCode,
          actions: [
            CourierButton(
              texts.typeCode,
              kind: ButtonKind.second,
              onPressed: () =>
                  Navigator.of(context)
                      .pushReplacement(MaterialPageRoute<void>(builder: (_) => const TypeCodeScreen())),
            ),
          ],
          children: [
            const Spacer(),
            if (_cameraOff) ...[
              const SignSquare(CourierIcon.cameraOff),
              const SizedBox(height: 20),
              Lead(texts.cameraOffTitle, text: texts.cameraOffText),
            ] else ...[
              Center(
                child: SizedBox.square(
                  dimension: 270,
                  child: Stack(
                    fit: StackFit.expand,
                    children: [
                      Padding(
                        padding: const EdgeInsets.all(10),
                        child: ClipRRect(borderRadius: BorderRadius.circular(12), child: _picture(colors)),
                      ),
                      CustomPaint(painter: _Corners(colors.text)),
                    ],
                  ),
                ),
              ),
              const SizedBox(height: 28),
              Semantics(
                liveRegion: true,
                child: Text(
                  _failure == null ? texts.scanHint : codeFailureText(texts, _failure!),
                  textAlign: TextAlign.center,
                  style: Type.text.copyWith(color: _failure == null ? colors.text : colors.danger),
                ),
              ),
            ],
            const Spacer(flex: 2),
          ],
        );
      },
    ),
  );

  Widget _picture(CourierColors colors) =>
      widget.camera ??
      MobileScanner(
        controller: _camera,
        onDetect: _seen,
        placeholderBuilder: (_) => ColoredBox(color: colors.muted),
        errorBuilder: (_, _) {
          WidgetsBinding.instance.addPostFrameCallback((_) {
            if (mounted && !_cameraOff) setState(() => _cameraOff = true);
          });
          return ColoredBox(color: colors.muted);
        },
      );
}

class _Corners extends CustomPainter {
  const _Corners(this.color);

  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    final paint = Paint()
      ..style = PaintingStyle.stroke
      ..strokeWidth = 4
      ..strokeCap = StrokeCap.butt
      ..color = color;
    final edge = RRect.fromRectAndRadius((Offset.zero & size).deflate(2), const Radius.circular(20));
    const arm = 60.0;
    for (final corner in [
      Offset.zero,
      Offset(size.width - arm, 0),
      Offset(0, size.height - arm),
      Offset(size.width - arm, size.height - arm),
    ]) {
      canvas
        ..save()
        ..clipRect(corner & const Size.square(arm))
        ..drawRRect(edge, paint)
        ..restore();
    }
  }

  @override
  bool shouldRepaint(_Corners old) => old.color != color;
}
