import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:url_launcher/url_launcher.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../round/courier_package.dart';
import 'colors.dart';
import 'parts.dart';
import 'sheets.dart';
import 'trip_parts.dart';
import 'type.dart';

/// The phone's other apps. A test puts its own in the place of it.
class Outside {
  const Outside();

  static Outside phone = const Outside();

  bool get isIPhone => Platform.isIOS;

  Future<bool> has(Uri address) => canLaunchUrl(address);

  Future<void> open(Uri address) => launchUrl(address, mode: LaunchMode.externalApplication);
}

Future<void> callNumber(String phone) =>
    Outside.phone.open(Uri(scheme: 'tel', path: phone.replaceAll(RegExp('[^0-9+]'), '')));

/// An app that leads the way. Wasla shows the address; turning left and right is theirs.
enum MapApp {
  google('Google Haritalar', 'Google Maps'),
  yandex('Yandex Navigasyon', 'Yandex Navigator'),
  apple('Apple Haritalar', 'Apple Maps');

  const MapApp(this._turkish, this._name);

  final String _turkish;
  final String _name;

  String nameIn(Texts texts) => texts.localeName == 'tr' ? _turkish : _name;

  /// By the point when the platform sent one, otherwise by the written address.
  Uri to(Address address) {
    final (latitude, longitude) = (address.latitude, address.longitude);
    final point = latitude == null || longitude == null ? null : '$latitude,$longitude';
    final where = point ?? address.text;
    return switch (this) {
      google => Uri.https('www.google.com', '/maps/dir/', {'api': '1', 'destination': where, 'travelmode': 'driving'}),
      yandex =>
        point == null
            ? Uri(scheme: 'yandexnavi', host: 'map_search', queryParameters: {'text': where})
            : Uri(
                scheme: 'yandexnavi',
                host: 'build_route_on_map',
                queryParameters: {'lat_to': '$latitude', 'lon_to': '$longitude'},
              ),
      apple => Uri.https('maps.apple.com', '/', {'daddr': where, 'dirflg': 'd'}),
    };
  }

  /// Google is always one of them: without its app it opens in the browser.
  static Future<List<MapApp>> onThisPhone() async => [
    google,
    if (await Outside.phone.has(Uri(scheme: 'yandexnavi', host: 'map_search'))) yandex,
    if (Outside.phone.isIPhone) apple,
  ];
}

/// Opens the way to an address, in the app the courier always uses or the one they choose now (drawing 31).
Future<void> openDirections(BuildContext context, Address address) async {
  final settings = AppScope.read(context).settings;
  final apps = await MapApp.onThisPhone();
  if (!context.mounted) return;
  final usual = apps.length == 1 ? apps.single : apps.where((app) => app == settings.mapApp).firstOrNull;
  if (usual != null) return Outside.phone.open(usual.to(address));
  await showCourierSheet(context, (_) => [_MapChoice(apps: apps, address: address)]);
}

class _MapChoice extends StatefulWidget {
  const _MapChoice({required this.apps, required this.address});

  final List<MapApp> apps;
  final Address address;

  @override
  State<_MapChoice> createState() => _MapChoiceState();
}

class _MapChoiceState extends State<_MapChoice> {
  var _always = true;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Lead(texts.whichApp),
        const SizedBox(height: 14),
        for (final app in widget.apps) ...[
          ChoiceRow(
            icon: CourierIcon.navigate,
            title: app.nameIn(texts),
            onTap: () {
              final settings = AppScope.read(context).settings;
              Navigator.of(context).pop();
              if (_always) unawaited(settings.setMapApp(app));
              unawaited(Outside.phone.open(app.to(widget.address)));
            },
          ),
          const SizedBox(height: 10),
        ],
        MergeSemantics(
          child: GestureDetector(
            behavior: HitTestBehavior.opaque,
            onTap: () => setState(() => _always = !_always),
            child: Padding(
              padding: const EdgeInsets.symmetric(vertical: 8),
              child: Row(
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(texts.alwaysThis, style: Type.text.copyWith(color: colors.text)),
                        Text(texts.alwaysThisText, style: Type.caption.copyWith(color: colors.textSecondary)),
                      ],
                    ),
                  ),
                  const SizedBox(width: 12),
                  Switch.adaptive(
                    value: _always,
                    activeTrackColor: colors.success,
                    onChanged: (always) => setState(() => _always = always),
                  ),
                ],
              ),
            ),
          ),
        ),
        CourierButton(texts.cancel, kind: ButtonKind.text, onPressed: () => Navigator.of(context).pop()),
      ],
    );
  }
}
