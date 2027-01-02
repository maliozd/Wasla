// Draws the app's icon from design/app_icon.svg into every size Android and iOS ask for. Run it when the drawing changes:
//
//   flutter test tool/pictures/app_icon.dart
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter_svg/flutter_svg.dart';
import 'package:flutter_test/flutter_test.dart';

const _orange = Color(0xFFE87342);

void main() {
  final drawing = File('design/app_icon.svg').readAsStringSync();
  // The letter alone, without the orange square with its round corners: both systems cut their own corners.
  final letter = drawing.replaceFirst(RegExp(r'<path[^>]*fill="#E87342"/>\n'), '');

  Future<void> draw(WidgetTester tester, String path, int pixels, {required bool round, double scale = 1}) async {
    final key = GlobalKey();
    tester.view
      ..devicePixelRatio = 1
      ..physicalSize = Size.square(pixels.toDouble());
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      RepaintBoundary(
        key: key,
        child: Container(
          color: round ? null : _orange,
          alignment: Alignment.center,
          child: SvgPicture.string(round ? drawing : letter, width: pixels * scale, height: pixels * scale),
        ),
      ),
    );
    await tester.runAsync(() => Future<void>.delayed(const Duration(milliseconds: 50)));
    await tester.pumpAndSettle();
    await tester.runAsync(() async {
      final image = await (key.currentContext!.findRenderObject()! as RenderRepaintBoundary).toImage();
      if (round) {
        final bytes = await image.toByteData(format: ui.ImageByteFormat.png);
        await File(path).writeAsBytes(bytes!.buffer.asUint8List());
      } else {
        final pixels = (await image.toByteData())!.buffer.asUint8List();
        await File(path).writeAsBytes(_opaquePng(pixels, image.width, image.height));
      }
    });
  }

  for (final (density, pixels) in [('mdpi', 48), ('hdpi', 72), ('xhdpi', 96), ('xxhdpi', 144), ('xxxhdpi', 192)]) {
    testWidgets('Android before 8, $density', (tester) async {
      await draw(tester, 'android/app/src/main/res/mipmap-$density/ic_launcher.png', pixels, round: true);
    });
  }

  const set = 'ios/Runner/Assets.xcassets/AppIcon.appiconset';
  final images = (jsonDecode(File('$set/Contents.json').readAsStringSync()) as Map)['images'] as List;
  final sizes = {
    for (final image in images.cast<Map<String, Object?>>())
      image['filename']! as String:
          (double.parse((image['size']! as String).split('x').first) *
                  int.parse((image['scale']! as String).replaceFirst('x', '')))
              .round(),
  };
  for (final MapEntry(key: name, value: pixels) in sizes.entries) {
    testWidgets('iPhone $name', (tester) => draw(tester, '$set/$name', pixels, round: false));
  }
}

/// The App Store takes no icon with an alpha channel, not even an unused one, and Flutter writes no other PNG.
List<int> _opaquePng(Uint8List rgba, int width, int height) {
  List<int> number(int value) => (ByteData(4)..setUint32(0, value)).buffer.asUint8List();
  int checksum(List<int> bytes) {
    var crc = 0xFFFFFFFF;
    for (final byte in bytes) {
      crc ^= byte;
      for (var bit = 0; bit < 8; bit++) {
        crc = crc.isOdd ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
      }
    }
    return crc ^ 0xFFFFFFFF;
  }

  List<int> chunk(String type, List<int> data) {
    final named = [...ascii.encode(type), ...data];
    return [...number(data.length), ...named, ...number(checksum(named))];
  }

  final rows = BytesBuilder();
  for (var y = 0; y < height; y++) {
    rows.addByte(0);
    for (var at = y * width * 4; at < (y + 1) * width * 4; at += 4) {
      rows.add([rgba[at], rgba[at + 1], rgba[at + 2]]);
    }
  }
  return [
    ...[137, 80, 78, 71, 13, 10, 26, 10],
    // Eight bits each of red, green and blue.
    ...chunk('IHDR', [...number(width), ...number(height), 8, 2, 0, 0, 0]),
    ...chunk('IDAT', zlib.encode(rows.takeBytes())),
    ...chunk('IEND', const []),
  ];
}
