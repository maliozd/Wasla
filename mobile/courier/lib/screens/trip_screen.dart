import 'dart:async';

import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../sync/session.dart';
import '../trip/trip.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/plates.dart';
import '../ui/trip_parts.dart';
import '../ui/type.dart';
import 'notice_screens.dart';
import 'pick_up_screens.dart';
import 'road_screens.dart';

/// What the courier has to do now, or why it cannot be shown (drawings 60 and 61).
class TripScreen extends StatefulWidget {
  const TripScreen({required this.pickingUp, required this.onPickUp, super.key});

  /// The courier is comparing the packages with the receipts.
  final bool pickingUp;
  final ValueChanged<bool> onPickUp;

  @override
  State<TripScreen> createState() => _TripScreenState();
}

class _TripScreenState extends State<TripScreen> {
  var _lastListOpened = false;

  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    final texts = Texts.of(context);
    final trip = session.trip;
    // On the way nobody has to ask for the address first.
    if (!session.readNow && !_lastListOpened && trip.stops.isEmpty) {
      return session.failed ? _failed(session, texts) : const _Loading();
    }
    // One at a time: without internet the courier hears nothing new anyway.
    final banner = session.failed
        ? const _Offline()
        : trip.newOnes > 0 && trip.stops.isNotEmpty
        ? Strip(
            tone: Tone.news,
            icon: CourierIcon.package,
            title: texts.newAtRestaurant(trip.newOnes),
            text: texts.newAtRestaurantText,
          )
        : trip.notes.gone.isNotEmpty && trip.stops.isEmpty && trip.notices.isEmpty
        ? GoneStrip(
            [...trip.notes.gone.values],
            key: ValueKey(trip.notes.gone.keys.join()),
            onRead: () => unawaited(session.acknowledgeGone()),
          )
        : null;
    final page = _page(trip, session, texts, banner);
    return switch (trip.notices.firstOrNull) {
      final notice? => NoticeOver(notice, key: ValueKey(notice.key), trip: trip, page: page),
      null => page,
    };
  }

  Widget _page(TripView trip, Session session, Texts texts, Widget? banner) {
    if (trip.phase == TripPhase.departing || widget.pickingUp && trip.stops.isEmpty && trip.given.isNotEmpty) {
      return PickUpPage(trip, banner: banner, onBack: () => widget.onPickUp(false));
    }
    return switch (trip.phase) {
      TripPhase.offered => OfferedPage(trip.offered!, key: ValueKey(trip.offered!.id), banner: banner),
      TripPhase.given => GivenPage(
        trip,
        banner: banner,
        onPickUp: () {
          if (trip.notes.gone.isNotEmpty) unawaited(session.acknowledgeGone());
          widget.onPickUp(true);
        },
      ),
      TripPhase.road => RoadPage(trip, banner: banner),
      TripPhase.over => TripOverPage(trip, banner: banner),
      TripPhase.waiting || TripPhase.departing => CourierPage(
        safeBottom: false,
        banner: banner,
        children: [
          _Restaurant(session),
          const SizedBox(height: 16),
          EmptyPlate(texts.emptyPlate),
          const SizedBox(height: 16),
          Lead(texts.waitingTitle, text: texts.waitingText),
        ],
      ),
    };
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
    child: TheirText(session.connection?.restaurantName ?? '', Type.titleSmall.copyWith(color: context.colors.text)),
  );
}

class _Offline extends StatelessWidget {
  const _Offline();

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    final waiting = AppScope.of(context).session.waiting;
    return Strip(
      tone: Tone.careful,
      icon: CourierIcon.offline,
      title: texts.offlineTitle,
      text: waiting == 0 ? texts.offlineText : texts.offlineWaiting(waiting),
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
