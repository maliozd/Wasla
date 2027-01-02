import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:url_launcher/url_launcher.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/type.dart';
import 'scan_screen.dart';

Future<void> callRestaurant(String phone) =>
    launchUrl(Uri(scheme: 'tel', path: phone.replaceAll(RegExp('[^0-9+]'), '')));

/// The server does not know this phone at the moment (drawings 103 and 104). It may be over in a minute, and then this
/// screen goes away by itself; so it does not say that the restaurant removed the courier.
class NotConnectedScreen extends StatelessWidget {
  const NotConnectedScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final phone = session.connection?.restaurantPhone;
    final address = session.connection?.restaurantAddress;
    final onTheWay = [
      for (final package in session.round.packages)
        if (package.state == 'on_the_way') package.number,
    ];

    if (onTheWay.isEmpty) {
      return CourierPage(
        topSpace: 24,
        actions: [
          CourierButton(texts.scanNewCode, icon: CourierIcon.qr, onPressed: () => ScanScreen.open(context)),
          if (phone != null)
            CourierButton(
              texts.callRestaurant,
              kind: ButtonKind.second,
              icon: CourierIcon.phone,
              onPressed: () => callRestaurant(phone),
            ),
        ],
        children: [
          const SignSquare(CourierIcon.restaurant),
          const SizedBox(height: 20),
          Lead(
            texts.notConnectedTitle,
            text: texts.notConnectedText(theirs(session.connection?.restaurantName ?? 'Wasla')),
          ),
        ],
      );
    }

    return CourierPage(
      topSpace: 24,
      actions: [
        if (phone != null)
          CourierButton(texts.callRestaurant, icon: CourierIcon.phone, onPressed: () => callRestaurant(phone)),
        if (address != null)
          CourierButton(
            texts.directionsToRestaurant,
            kind: ButtonKind.second,
            icon: CourierIcon.route,
            onPressed: () => launchUrl(
              Uri.https('www.google.com', '/maps/search/', {'api': '1', 'query': address}),
              mode: LaunchMode.externalApplication,
            ),
          ),
        CourierButton(texts.packagesLeft, kind: ButtonKind.text, onPressed: session.packagesLeft),
      ],
      children: [
        const SignSquare(CourierIcon.restaurant),
        const SizedBox(height: 20),
        Lead(texts.bringBackTitle, text: texts.bringBackText),
        const SizedBox(height: 36),
        Text(texts.packagesWithYou(onTheWay.length), style: Type.textSmallBold.copyWith(color: colors.text)),
        const SizedBox(height: 10),
        for (var i = 0; i < onTheWay.length; i += 2) ...[
          if (i > 0) const SizedBox(height: 10),
          Row(
            children: [
              Expanded(child: _PackageNumber(onTheWay[i])),
              const SizedBox(width: 10),
              Expanded(child: i + 1 < onTheWay.length ? _PackageNumber(onTheWay[i + 1]) : const SizedBox()),
            ],
          ),
        ],
      ],
    );
  }
}

class _PackageNumber extends StatelessWidget {
  const _PackageNumber(this.number);

  final String number;

  @override
  Widget build(BuildContext context) => Container(
    height: 72,
    padding: const EdgeInsets.symmetric(horizontal: 12),
    alignment: Alignment.center,
    decoration: BoxDecoration(color: context.colors.muted, borderRadius: BorderRadius.circular(12)),
    child: FittedBox(
      fit: BoxFit.scaleDown,
      child: Row(
        children: [
          const Sign(CourierIcon.package, size: 28),
          const SizedBox(width: 10),
          Text(number, style: Type.doorMedium.copyWith(color: context.colors.text)),
        ],
      ),
    ),
  );
}

/// The server no longer speaks with this version (drawing 105). Waiting steps are sent by the new one.
class UpdateScreen extends StatelessWidget {
  const UpdateScreen({super.key});

  /// Where the new version is. An iPhone's address has a number that exists only once the app is in the App Store.
  static Uri? get store => defaultTargetPlatform == TargetPlatform.android
      ? Uri.parse('https://play.google.com/store/apps/details?id=tr.wasla.courier')
      : null;

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    final phone = AppScope.of(context).session.connection?.restaurantPhone;
    return CourierPage(
      topSpace: 24,
      actions: [
        if (store case final store?)
          CourierButton(texts.update, onPressed: () => launchUrl(store, mode: LaunchMode.externalApplication)),
        if (phone != null)
          CourierButton(
            texts.callRestaurant,
            kind: ButtonKind.text,
            icon: CourierIcon.phone,
            onPressed: () => callRestaurant(phone),
          ),
      ],
      children: [
        const SignSquare(CourierIcon.retry),
        const SizedBox(height: 20),
        Lead(texts.updateTitle, text: texts.updateText),
      ],
    );
  }
}
