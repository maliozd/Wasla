import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../round/courier_package.dart';
import '../sync/session.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/plates.dart';
import '../ui/type.dart';

/// What the courier has now: nothing yet (drawing 11), the packages, or why they cannot be shown (60 and 61).
class TripScreen extends StatefulWidget {
  const TripScreen({super.key});

  @override
  State<TripScreen> createState() => _TripScreenState();
}

class _TripScreenState extends State<TripScreen> {
  var _lastListOpened = false;

  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    final texts = Texts.of(context);
    if (!session.readNow && !_lastListOpened) {
      // On the way nobody has to ask for the address first.
      final onTheWay = session.round.packages.any((package) => package.state == 'on_the_way');
      if (!onTheWay) return session.failed ? _failed(session, texts) : const _Loading();
    }
    final held = [
      for (final package in session.round.packages)
        if (package.held) package,
    ];
    return CourierPage(
      safeBottom: false,
      banner: session.failed ? const _Offline() : null,
      children: [
        _Restaurant(session),
        const SizedBox(height: 16),
        if (held.isEmpty) ...[
          EmptyPlate(texts.emptyPlate),
          const SizedBox(height: 16),
          Lead(texts.waitingTitle, text: texts.waitingText),
        ] else ...[
          Lead(texts.packagesTitle),
          const SizedBox(height: 16),
          for (final package in held) _Package(package),
        ],
      ],
    );
  }

  Widget _failed(Session session, Texts texts) {
    final readAt = session.readAt;
    return CourierPage(
      safeBottom: false,
      actions: [
        CourierButton(texts.retry, icon: CourierIcon.retry, onPressed: session.retry),
        if (readAt != null)
          CourierButton(
            texts.openLastList,
            kind: ButtonKind.second,
            onPressed: () => setState(() => _lastListOpened = true),
          ),
      ],
      children: [
        _Restaurant(session),
        const SizedBox(height: 76),
        const Align(alignment: AlignmentDirectional.centerStart, child: Sign(CourierIcon.offline, size: 44)),
        const SizedBox(height: 16),
        Lead(
          texts.loadFailedTitle,
          text: readAt == null
              ? texts.loadFailedText
              : texts.loadFailedTextWithList(
                  MaterialLocalizations.of(context)
                      .formatTimeOfDay(TimeOfDay.fromDateTime(readAt), alwaysUse24HourFormat: true),
                ),
        ),
      ],
    );
  }
}

class _Restaurant extends StatelessWidget {
  const _Restaurant(this.session);

  final Session session;

  @override
  Widget build(BuildContext context) => Container(
    constraints: const BoxConstraints(minHeight: 48),
    alignment: AlignmentDirectional.centerStart,
    child: Text(session.connection?.restaurantName ?? '', style: Type.titleSmall.copyWith(color: context.colors.text)),
  );
}

class _Package extends StatelessWidget {
  const _Package(this.package);

  final CourierPackage package;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    return Padding(
      padding: const EdgeInsets.only(bottom: 20),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (package.customer case final customer?) ...[
            AddressPlate(
              customer.address,
              size: PlateSize.medium,
              state: package.state == 'on_the_way' ? PlateState.now : PlateState.next,
            ),
            const SizedBox(height: 10),
          ],
          Row(
            children: [
              Expanded(
                child: Text(package.customer?.name ?? '', style: Type.textSmallBold.copyWith(color: colors.text)),
              ),
              Semantics(
                label: Texts.of(context).packageNumber(package.number),
                excludeSemantics: true,
                child: Text(package.number, style: Type.number.copyWith(color: colors.text)),
              ),
            ],
          ),
        ],
      ),
    );
  }
}

class _Offline extends StatelessWidget {
  const _Offline();

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final waiting = AppScope.of(context).session.waiting;
    return Semantics(
      liveRegion: true,
      child: Container(
        color: colors.warningBackground,
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 10),
        child: Row(
          children: [
            Sign(CourierIcon.offline, color: colors.warning),
            const SizedBox(width: 12),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(texts.offlineTitle, style: Type.textSmallBold.copyWith(color: colors.warning)),
                  Text(
                    waiting == 0 ? texts.offlineText : texts.offlineWaiting(waiting),
                    style: Type.caption.copyWith(color: colors.text),
                  ),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}

/// The shape of what is coming. It stands still: a phone in the sun on a handlebar has enough that moves.
class _Loading extends StatelessWidget {
  const _Loading();

  @override
  Widget build(BuildContext context) {
    final color = context.colors.muted;
    Widget bar(double height, {double? width}) => Align(
      alignment: AlignmentDirectional.centerStart,
      child: Container(
        height: height,
        width: width,
        decoration: BoxDecoration(color: color, borderRadius: BorderRadius.circular(6)),
      ),
    );
    return Semantics(
      label: Texts.of(context).loading,
      child: CourierPage(
        safeBottom: false,
        topSpace: 19,
        children: [
          bar(26, width: 190),
          const SizedBox(height: 33),
          bar(30, width: 210),
          for (var i = 0; i < 3; i++) ...[
            const SizedBox(height: 22),
            Row(
              children: [
                Expanded(child: bar(84)),
                const SizedBox(width: 6),
                SizedBox(width: 80, child: bar(84)),
              ],
            ),
            const SizedBox(height: 10),
            bar(18, width: 170),
          ],
        ],
      ),
    );
  }
}
