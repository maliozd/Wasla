import 'dart:async';

import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../trip/trip.dart';
import '../ui/colors.dart';
import '../ui/outside.dart';
import '../ui/parts.dart';
import '../ui/plates.dart';
import '../ui/sheets.dart';
import '../ui/trip_parts.dart';
import '../ui/type.dart';
import '../ui/wording.dart';

/// A message appears by itself, perhaps under a finger that is just coming down.
const _settling = Duration(seconds: 1);

/// What the courier has to read before they go on. The trip stands behind it.
class NoticeOver extends StatelessWidget {
  const NoticeOver(this.notice, {required this.trip, required this.page, super.key});

  final Notice notice;
  final TripView trip;
  final Widget page;

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    return switch (notice) {
      final StoppedNotice notice => StoppedPage(notice, trip: trip),
      final DepartureNotice notice => SheetOver(page: page, children: _departure(context, notice)),
      final ClosedNotice notice => _sheet(
        context,
        texts.closedTitle(theirs(notice.stop.number)),
        texts.closedText(timeOf(notice.stop.at!)),
      ),
      final NotTakenBackNotice notice => _sheet(
        context,
        texts.notTakenBackTitle(theirs(notice.number)),
        texts.notTakenBackText,
      ),
      final NotRecordedNotice notice => _sheet(
        context,
        texts.notRecordedTitle(theirs(notice.number)),
        texts.notRecordedText,
      ),
    };
  }

  Widget _sheet(BuildContext context, String title, String text) =>
      SheetOver(page: page, children: [..._words(context, title, text), ..._goOn(context)]);

  List<Widget> _words(BuildContext context, String title, String text) => [
    Lead(title),
    const SizedBox(height: 10),
    Text(text, style: Type.text.copyWith(color: context.colors.text)),
    const SizedBox(height: 14),
  ];

  List<Widget> _goOn(BuildContext context) => [
    _Read(notice, trip: trip),
    if (_CallRestaurant.possible(context)) ...[const SizedBox(height: 14), const _CallRestaurant()],
  ];

  /// Drawings 106 and 107, and the two cases that were not drawn.
  List<Widget> _departure(BuildContext context, DepartureNotice notice) {
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    final parts = notice.of(notice.worst);
    final numbers = listed(texts, parts.map((part) => part.number));
    final platforms = {for (final part in parts) platformName(part.platform)};
    final platform = platforms.length == 1 ? platforms.single ?? texts.platform : texts.platform;
    final (title, text) = switch (notice.worst) {
      DepartureResult.refused => (texts.refusedTitle(numbers), texts.refusedText(platform)),
      DepartureResult.notPossible => (texts.notPossibleTitle(numbers), texts.notPossibleText),
      DepartureResult.changed => (texts.changedTitle(numbers), texts.changedText),
      DepartureResult.silent || DepartureResult.left => (texts.silentTitle(numbers), texts.silentText(platform)),
    };
    final refused = [for (final part in notice.of(DepartureResult.refused)) part.id];
    final again = [...refused, for (final part in notice.of(DepartureResult.notPossible)) part.id];
    return [
      ..._words(context, title, text),
      if (notice.parts.length > 1) ...[
        Wrap(spacing: 8, runSpacing: 8, children: [for (final part in notice.parts) _ResultChip(part)]),
        const SizedBox(height: 14),
      ],
      if (again.isEmpty)
        ..._goOn(context)
      else ...[
        CourierButton(
          texts.retry,
          icon: CourierIcon.retry,
          settles: _settling,
          onPressed: () => unawaited(() async {
            await session.acknowledge(notice);
            await session.leave(again);
          }()),
        ),
        const SizedBox(height: 14),
        CourierButton(
          trip.ahead.isEmpty ? texts.leaveThere : texts.leaveWithout(numbers),
          kind: ButtonKind.second,
          settles: _settling,
          onPressed: () => unawaited(() async {
            await session.acknowledge(notice);
            // The restaurant hears why. A package that only could not leave now stays this courier's.
            for (final id in refused) {
              await session.refuse(id, reason: 'platform_refused');
            }
          }()),
        ),
      ],
    ];
  }
}

/// The courier has read it and goes on.
class _Read extends StatelessWidget {
  const _Read(this.notice, {required this.trip});

  final Notice notice;
  final TripView trip;

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    final ahead = trip.ahead.length;
    final silent = notice is DepartureNotice && (notice as DepartureNotice).worst == DepartureResult.silent;
    return CourierButton(
      ahead == 0
          ? texts.ok
          : silent
          ? texts.continueWith(ahead)
          : texts.goToNext,
      icon: ahead == 0 ? CourierIcon.done : CourierIcon.navigate,
      settles: _settling,
      onPressed: () => unawaited(AppScope.read(context).session.acknowledge(notice)),
    );
  }
}

class _CallRestaurant extends StatelessWidget {
  const _CallRestaurant();

  static bool possible(BuildContext context) => AppScope.of(context).session.connection?.restaurantPhone != null;

  @override
  Widget build(BuildContext context) => CourierButton(
    Texts.of(context).callRestaurant,
    kind: ButtonKind.second,
    icon: CourierIcon.phone,
    onPressed: () => unawaited(callNumber(AppScope.read(context).session.connection!.restaurantPhone!)),
  );
}

class _ResultChip extends StatelessWidget {
  const _ResultChip(this.part);

  final DeparturePart part;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final (tone, icon, text) = switch (part.result) {
      DepartureResult.left => (Tone.good, CourierIcon.done, texts.chipLeft),
      DepartureResult.silent => (Tone.careful, CourierIcon.clock, texts.chipSilent),
      DepartureResult.changed => (Tone.bad, CourierIcon.ban, texts.chipGone),
      DepartureResult.notPossible || DepartureResult.refused => (Tone.bad, CourierIcon.warning, texts.chipFailed),
    };
    return MergeSemantics(
      child: Container(
        constraints: const BoxConstraints(minWidth: 108, maxWidth: 220),
        padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 10),
        decoration: BoxDecoration(color: tone.background(colors), borderRadius: BorderRadius.circular(12)),
        child: IntrinsicWidth(
          child: Column(
            children: [
              Row(
                mainAxisAlignment: MainAxisAlignment.center,
                children: [
                  Flexible(child: OrderNumber(part.number, Type.number.copyWith(color: tone.text(colors)))),
                  const SizedBox(width: 8),
                  Sign(icon, size: 22, color: tone.text(colors)),
                ],
              ),
              const SizedBox(height: 2),
              Text(
                text,
                textAlign: TextAlign.center,
                style: Type.captionBold.copyWith(color: tone.text(colors)),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

/// The stop is off while the courier has the package (drawing 68). The whole screen: nobody may ride there any more.
class StoppedPage extends StatelessWidget {
  const StoppedPage(this.notice, {required this.trip, super.key});

  final StoppedNotice notice;
  final TripView trip;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final number = theirs(notice.stop.number);
    final next = trip.current?.package.customer;
    return CourierPage(
      topSpace: 4,
      actions: [
        _Read(notice, trip: trip),
        if (_CallRestaurant.possible(context)) const _CallRestaurant(),
      ],
      children: [
        TripHeader(trip, now: AppScope.of(context).session.now),
        const SizedBox(height: 12),
        Semantics(
          liveRegion: true,
          child: Container(
            padding: const EdgeInsets.all(20),
            decoration: BoxDecoration(color: colors.dangerBackground, borderRadius: BorderRadius.circular(12)),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Sign(CourierIcon.ban, size: 40, color: colors.danger),
                const SizedBox(height: 10),
                Text(
                  notice.stop.state == StopState.cancelled
                      ? texts.cancelledTitle(number)
                      : texts.takenBackTitle(number),
                  style: Type.title.copyWith(color: colors.danger),
                ),
                const SizedBox(height: 10),
                Text(notice.reported ? texts.afterReport : texts.dontGo, style: Type.text.copyWith(color: colors.text)),
              ],
            ),
          ),
        ),
        if (next != null) ...[
          const SizedBox(height: 18),
          Text(texts.nextStop, style: Type.subtitle.copyWith(color: colors.text)),
          const SizedBox(height: 16),
          AddressPlate(next.address, size: PlateSize.medium, state: PlateState.next),
        ],
      ],
    );
  }
}

/// Packages that left the list before they left the restaurant (drawing 69). It goes by itself: there is nothing to do.
class GoneStrip extends StatefulWidget {
  const GoneStrip(this.numbers, {required this.onRead, super.key});

  final List<String> numbers;
  final VoidCallback onRead;

  @override
  State<GoneStrip> createState() => _GoneStripState();
}

class _GoneStripState extends State<GoneStrip> {
  late final Timer _timer;

  @override
  void initState() {
    super.initState();
    _timer = Timer(const Duration(seconds: 30), () => widget.onRead());
  }

  @override
  void dispose() {
    _timer.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    return Strip(
      tone: Tone.bad,
      icon: CourierIcon.ban,
      title: texts.goneTitle(listed(texts, widget.numbers)),
      text: texts.goneText,
      onTap: widget.onRead,
    );
  }
}
