import 'dart:async';

import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../round/courier_package.dart';
import '../sync/session.dart';
import '../trip/trip.dart';
import '../ui/colors.dart';
import '../ui/outside.dart';
import '../ui/parts.dart';
import '../ui/plates.dart';
import '../ui/sheets.dart';
import '../ui/trip_parts.dart';
import '../ui/type.dart';
import '../ui/wording.dart';
import 'pick_up_screens.dart';

/// The stop the courier goes to now, with its two faces: the road (drawing 30) and the door (34). For ten seconds after
/// a report it shows what was reported and where to next (36).
class RoadPage extends StatefulWidget {
  const RoadPage(this.trip, {this.banner, super.key});

  final TripView trip;
  final Widget? banner;

  @override
  State<RoadPage> createState() => _RoadPageState();
}

class _RoadPageState extends State<RoadPage> {
  /// The stop whose door is shown. Every other stop begins with its road, and a report that is taken back leads to the
  /// door again.
  String? _door;

  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    final trip = widget.trip;
    final stop = trip.current!;
    final report = session.freshReport;
    final atDoor = report == null && _door == stop.id;
    return CourierPage(
      topSpace: 4,
      banner: widget.banner,
      actions: [
        ActionPair(
          main: atDoor
              ? CourierButton(
                  Texts.of(context).delivered,
                  icon: CourierIcon.done,
                  onPressed: () => _askToWhom(context, stop),
                )
              : CourierButton(
                  Texts.of(context).directions,
                  icon: CourierIcon.navigate,
                  onPressed: () {
                    if (report != null) session.goOn();
                    unawaited(openDirections(context, stop.package.customer!.address));
                  },
                ),
          second: _CallButton(stop),
        ),
      ],
      children: [
        TripHeader(
          trip,
          now: session.now,
          onTap: () =>
              unawaited(Navigator.of(context).push<void>(MaterialPageRoute(builder: (_) => const AllStopsPage()))),
        ),
        SizedBox(height: report == null ? 10 : 12),
        if (report != null)
          ..._next(context, report, stop)
        else ...[
          _Faces(door: atDoor, onChosen: (door) => setState(() => _door = door ? stop.id : null)),
          const SizedBox(height: 12),
          if (atDoor) ..._atDoor(context, stop) else ..._onTheRoad(context, stop),
        ],
      ],
    );
  }

  List<Widget> _next(BuildContext context, FreshReport report, Stop stop) {
    final texts = Texts.of(context);
    final customer = stop.package.customer!;
    return [
      FreshReportCard(report),
      const SizedBox(height: 28),
      Lead(widget.trip.ahead.length == 1 ? texts.lastStop : texts.nextStop),
      const SizedBox(height: 12),
      AddressPlate(customer.address),
      ..._floorAndFlat(customer.address),
      const SizedBox(height: 12),
      _NameAndNumber(stop, Type.subtitle),
      const SizedBox(height: 8),
      InfoBox.payment(texts, stop.package.payment),
    ];
  }

  List<Widget> _onTheRoad(BuildContext context, Stop stop) {
    final texts = Texts.of(context);
    final address = stop.package.customer!.address;
    final apart = _hasOwnDoorNumber(address);
    return [
      AddressPlate(address, size: apart ? PlateSize.large : PlateSize.door),
      ..._floorAndFlat(address),
      ..._building(texts, address),
      if (_filled(address.directions) case final directions?) ...[
        const SizedBox(height: 12),
        InfoBox(icon: CourierIcon.location, title: texts.addressNote, value: directions, theirWords: true),
      ],
    ];
  }

  List<Widget> _atDoor(BuildContext context, Stop stop) {
    final texts = Texts.of(context);
    final customer = stop.package.customer!;
    final address = customer.address;
    return [
      AddressPlate(address, size: PlateSize.door),
      if (_hasOwnDoorNumber(address) && _filled(address.flat) == null) ...[
        const SizedBox(height: 12),
        InfoBox(
          icon: CourierIcon.warning,
          tone: Tone.careful,
          title: texts.flatMissing,
          value: texts.flatMissingText,
          valueStyle: Type.textSmall,
        ),
      ],
      ..._building(texts, address),
      const SizedBox(height: 14),
      _NameAndNumber(stop, Type.titleSmall),
      const SizedBox(height: 10),
      InfoBox.payment(texts, stop.package.payment),
      if (_filled(customer.note) case final note?) ...[
        const SizedBox(height: 12),
        InfoBox(icon: CourierIcon.note, title: texts.orderNote, value: note, theirWords: true),
      ],
      if (_filled(address.doorCode) case final code?) ...[
        const SizedBox(height: 12),
        InfoBox(icon: CourierIcon.door, title: texts.doorCode, value: code, theirWords: true, valueStyle: Type.number),
      ],
      const SizedBox(height: 12),
      const Spacer(),
      CourierButton(texts.notDelivered, kind: ButtonKind.text, onPressed: () => _askWhyNot(context, stop)),
    ];
  }

  List<Widget> _building(Texts texts, Address address) {
    final parts = [
      ?_filled(address.building),
      if (_filled(address.entrance) case final entrance?) texts.entrance(theirs(entrance)),
    ];
    return [
      if (parts.isNotEmpty) ...[
        const SizedBox(height: 12),
        InfoBox(icon: CourierIcon.restaurant, title: texts.building, value: parts.join(', ')),
      ],
    ];
  }

  /// Drawings 35 and 46. Forgetting the money is the most expensive mistake, so it stands here once more.
  void _askToWhom(BuildContext context, Stop stop) {
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    final payment = stop.package.payment;
    unawaited(
      showCourierSheet(
        context,
        (sheet) => [
          Lead(texts.toWhom),
          const SizedBox(height: 14),
          if (!payment.isPaid) ...[
            InfoBox.payment(texts, payment, title: collectFirst(texts, payment)),
            const SizedBox(height: 14),
          ],
          for (final (recipient, icon, title) in [
            ('customer', CourierIcon.person, texts.toCustomer),
            ('security_or_doorman', CourierIcon.restaurant, texts.toSecurity),
            ('left_at_door', CourierIcon.door, texts.atTheDoor),
          ]) ...[
            ChoiceRow(
              icon: icon,
              title: title,
              onTap: () {
                Navigator.of(sheet).pop();
                unawaited(session.delivered(stop.id, recipient: recipient));
              },
            ),
            const SizedBox(height: 10),
          ],
          CourierButton(texts.cancel, kind: ButtonKind.text, onPressed: () => Navigator.of(sheet).pop()),
        ],
      ),
    );
  }

  /// Drawing 70.
  void _askWhyNot(BuildContext context, Stop stop) {
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    final calls = widget.trip.notes.calls[stop.id] ?? const [];
    unawaited(
      showCourierSheet(
        context,
        (sheet) => [
          Lead(texts.whyNotDelivered, text: texts.whyNotDeliveredText),
          const SizedBox(height: 14),
          for (final (reason, icon, title, text) in [
            (
              'customer_unreachable',
              CourierIcon.phone,
              texts.customerUnreachable,
              calls.isEmpty
                  ? null
                  : texts.called(
                      calls.length,
                      listed(texts, calls.map((at) => timeOf(DateTime.fromMillisecondsSinceEpoch(at)))),
                    ),
            ),
            ('address_not_found', CourierIcon.location, texts.addressNotFound, null),
            ('customer_declined', CourierIcon.ban, texts.customerDeclined, null),
            ('package_damaged', CourierIcon.package, texts.packageDamaged, null),
          ]) ...[
            ChoiceRow(
              icon: icon,
              title: title,
              text: text,
              onTap: () {
                Navigator.of(sheet).pop();
                unawaited(session.undelivered(stop.id, reason: reason));
              },
            ),
            const SizedBox(height: 10),
          ],
          CourierButton(texts.cancel, kind: ButtonKind.text, onPressed: () => Navigator.of(sheet).pop()),
        ],
      ),
    );
  }
}

String? _filled(String? text) => text == null || text.trim().isEmpty ? null : text.trim();

bool _hasOwnDoorNumber(Address address) => _filled(address.street) != null && _filled(address.houseNumber) != null;

List<Widget> _floorAndFlat(Address address) => [
  if (_filled(address.floor) != null || _filled(address.flat) != null) ...[
    const SizedBox(height: 6),
    FloorAndFlatPlate(address),
  ],
];

class _Faces extends StatelessWidget {
  const _Faces({required this.door, required this.onChosen});

  final bool door;
  final ValueChanged<bool> onChosen;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    Widget half(CourierIcon icon, String name, {required bool isDoor}) {
      final chosen = isDoor == door;
      final color = chosen ? colors.text : colors.textSecondary;
      return Expanded(
        child: Semantics(
          button: true,
          selected: chosen,
          child: GestureDetector(
            behavior: HitTestBehavior.opaque,
            onTap: () => onChosen(isDoor),
            child: Container(
              constraints: const BoxConstraints(minHeight: 48),
              padding: const EdgeInsets.symmetric(horizontal: 8),
              decoration: BoxDecoration(
                color: chosen ? colors.raised : null,
                border: Border.all(color: chosen ? colors.control : Colors.transparent, width: 1.5),
                borderRadius: BorderRadius.circular(9),
              ),
              child: Row(
                mainAxisAlignment: MainAxisAlignment.center,
                children: [
                  Sign(icon, size: 22, color: color),
                  const SizedBox(width: 8),
                  Flexible(
                    child: Text(name, style: Type.actionSmall.copyWith(color: color)),
                  ),
                ],
              ),
            ),
          ),
        ),
      );
    }

    return Container(
      padding: const EdgeInsets.all(4),
      decoration: BoxDecoration(color: colors.muted, borderRadius: BorderRadius.circular(12)),
      child: Row(
        children: [
          half(CourierIcon.navigate, texts.road, isDoor: false),
          const SizedBox(width: 4),
          half(CourierIcon.door, texts.door, isDoor: true),
        ],
      ),
    );
  }
}

class _NameAndNumber extends StatelessWidget {
  const _NameAndNumber(this.stop, this.style);

  final Stop stop;
  final TextStyle style;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final name = _filled(stop.package.customer?.name);
    return Row(
      children: [
        Expanded(
          flex: 3,
          child: name == null
              ? Text(Texts.of(context).nameMissing, style: style.copyWith(color: colors.text))
              : TheirText(name, style.copyWith(color: colors.text)),
        ),
        const SizedBox(width: 12),
        Expanded(
          flex: 2,
          child: Align(
            alignment: AlignmentDirectional.centerEnd,
            child: OrderNumber(stop.number, Type.number.copyWith(color: colors.text)),
          ),
        ),
      ],
    );
  }
}

/// Calls the customer, or the restaurant when no number of the customer came (drawing 43).
class _CallButton extends StatelessWidget {
  const _CallButton(this.stop);

  final Stop stop;

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final restaurant = session.connection?.restaurantPhone;
    final customer = stop.package.customer;
    final phone = _filled(customer?.phone);
    if (phone == null) {
      return restaurant == null
          ? const SizedBox()
          : SquareButton(
              texts.restaurant,
              icon: CourierIcon.restaurant,
              onPressed: () => unawaited(callNumber(restaurant)),
            );
    }
    return SquareButton(
      texts.call,
      icon: CourierIcon.phone,
      onPressed: () => unawaited(
        // Drawing 33.
        showCourierSheet(context, (sheet) {
          final name = _filled(customer?.name);
          final code = _filled(customer?.callCode);
          return [
            Lead(
              name == null ? texts.willCallCustomer : texts.willCall(theirs(name)),
              text: code == null ? theirs(phone) : texts.platformNumber(theirs(phone)),
            ),
            const SizedBox(height: 14),
            if (code != null) ...[
              InfoBox(
                icon: CourierIcon.phone,
                title: texts.callCode,
                value: code,
                theirWords: true,
                valueStyle: Type.doorMedium,
              ),
              const SizedBox(height: 14),
            ],
            CourierButton(
              texts.call,
              icon: CourierIcon.phone,
              onPressed: () {
                Navigator.of(sheet).pop();
                unawaited(session.calledCustomer(stop.id));
                unawaited(callNumber(phone));
              },
            ),
            const SizedBox(height: 14),
            if (restaurant != null) ...[
              CourierButton(
                texts.callRestaurant,
                kind: ButtonKind.second,
                icon: CourierIcon.restaurant,
                onPressed: () {
                  Navigator.of(sheet).pop();
                  unawaited(callNumber(restaurant));
                },
              ),
              const SizedBox(height: 8),
            ],
            CourierButton(texts.cancel, kind: ButtonKind.text, onPressed: () => Navigator.of(sheet).pop()),
          ];
        }),
      ),
    );
  }
}

/// What was just reported, and the one chance to take it back (drawings 36, 63 and 71).
class FreshReportCard extends StatelessWidget {
  const FreshReportCard(this.report, {super.key});

  final FreshReport report;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final number = theirs(report.stop.number);
    final restaurant = session.connection?.restaurantPhone;
    final (tone, icon, title, text) = switch (report) {
      FreshReport(delivered: false) => (
        Tone.careful,
        CourierIcon.bringBack,
        texts.comesBack(number),
        texts.comesBackText,
      ),
      _ when session.failed => (Tone.neutral, CourierIcon.device, texts.saved(number), texts.savedText),
      _ => (
        Tone.good,
        CourierIcon.checkCircle,
        texts.deliveredTitle(number),
        timed(texts, report.pressedAt, handedTo(texts, report.recipient)),
      ),
    };
    Widget button(String label, VoidCallback onPressed) => Expanded(
      child: CourierButton(label, kind: ButtonKind.second, minHeight: 52, onPressed: onPressed),
    );
    return Container(
      padding: const EdgeInsets.all(16),
      decoration: BoxDecoration(color: tone.background(colors), borderRadius: BorderRadius.circular(12)),
      child: Column(
        children: [
          // Apart from the buttons, or a screen reader would read and press it as one.
          Semantics(
            container: true,
            liveRegion: true,
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Sign(icon, size: 30, color: tone.text(colors)),
                const SizedBox(width: 12),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(title, style: Type.subtitle.copyWith(color: tone.text(colors))),
                      Text(text, style: Type.textSmall.copyWith(color: colors.text)),
                    ],
                  ),
                ),
              ],
            ),
          ),
          const SizedBox(height: 12),
          Row(
            children: [
              button(texts.undo, () => unawaited(session.takeBack(report.stop.id, operationId: report.operationId))),
              if (!report.delivered && restaurant != null) ...[
                const SizedBox(width: 8),
                button(texts.callRestaurant, () => unawaited(callNumber(restaurant))),
              ],
            ],
          ),
        ],
      ),
    );
  }
}

/// Every stop of the trip, the ones that are over included (drawing 38).
class AllStopsPage extends StatelessWidget {
  const AllStopsPage({super.key});

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final trip = session.trip;
    return CourierPage(
      heading: texts.tabTrip,
      headingEnd: texts.stopsLeft(trip.ahead.length),
      actions: [
        if (trip.ahead.length > 1)
          CourierButton(
            texts.changeOrderShort,
            kind: ButtonKind.second,
            icon: CourierIcon.list,
            onPressed: () => openStopOrder(context, trip.ahead),
          ),
      ],
      children: [
        for (final (index, stop) in trip.stops.indexed)
          StopRow.stop(
            texts,
            colors,
            stop,
            now: stop.id == trip.current?.id,
            first: index == 0,
            line: stopLine(texts, stop),
          ),
        Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Container(
              width: 28,
              height: 28,
              alignment: Alignment.center,
              decoration: BoxDecoration(color: colors.plate, borderRadius: BorderRadius.circular(6)),
              child: Sign(CourierIcon.restaurant, size: 20, color: colors.plateText),
            ),
            const SizedBox(width: 12),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  TheirText(session.connection?.restaurantName ?? '', Type.subtitle.copyWith(color: colors.text)),
                  Text(texts.endOfTrip, style: Type.textSmall.copyWith(color: colors.textSecondary)),
                ],
              ),
            ),
          ],
        ),
      ],
    );
  }
}

/// Every stop is over (drawings 37 and 72): what the courier brings to the restaurant.
class TripOverPage extends StatelessWidget {
  const TripOverPage(this.trip, {this.banner, super.key});

  final TripView trip;
  final Widget? banner;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final connection = session.connection;
    final report = session.freshReport;
    final address = _filled(connection?.restaurantAddress);
    final back = trip.comingBack;
    final cash = _Taken(trip.delivered, 'cash');
    final card = _Taken(trip.delivered, 'card');
    final gap = [const SizedBox(height: 12)];
    return CourierPage(
      topSpace: 4,
      banner: banner,
      actions: [
        CourierButton(
          back.isEmpty ? texts.atRestaurant : texts.gaveBack(back.length),
          icon: back.isEmpty ? CourierIcon.restaurant : CourierIcon.done,
          // Nothing brings the trip back after it.
          settles: const Duration(seconds: 3),
          onPressed: () => unawaited(session.closeTrip()),
        ),
        if (address != null)
          CourierButton(
            texts.directions,
            kind: ButtonKind.second,
            icon: CourierIcon.navigate,
            onPressed: () => unawaited(openDirections(context, Address(text: address))),
          ),
      ],
      children: [
        TripHeader(trip, now: session.now),
        ...gap,
        if (report != null) ...[FreshReportCard(report), const SizedBox(height: 20)],
        Lead(
          texts.tripOver,
          text: [
            if (trip.delivered.isNotEmpty) texts.deliveredCount(trip.delivered.length),
            if (back.isNotEmpty) texts.comingBackCount(back.length),
          ].join(' '),
        ),
        if (address != null) ...[
          const SizedBox(height: 14),
          AddressPlate(Address(text: address, area: connection?.restaurantName)),
        ],
        if (back.isNotEmpty) ...[
          const SizedBox(height: 14),
          InfoBox(
            icon: CourierIcon.package,
            tone: Tone.careful,
            title: texts.toGiveBack,
            value: numbersOf(texts, back),
            valueStyle: back.length == 1 ? Type.doorMedium : Type.number,
          ),
        ],
        if (cash.any) ...[
          const SizedBox(height: 14),
          InfoBox(
            icon: CourierIcon.cash,
            tone: Tone.careful,
            title: texts.cashToHandIn,
            value: money(texts, cash.sum),
            valueStyle: Type.number,
          ),
          const SizedBox(height: 8),
          Text(
            texts.fromOrder(cash.known.length, numbersOf(texts, cash.known)),
            style: Type.textSmall.copyWith(color: colors.textSecondary),
          ),
        ],
        if (card.any) ...[
          const SizedBox(height: 14),
          InfoBox(
            icon: CourierIcon.card,
            title: texts.cardTaken,
            value: money(texts, card.sum),
            valueStyle: Type.number,
          ),
        ],
        if ([...cash.unknown, ...card.unknown] case final unknown when unknown.isNotEmpty) ...[
          const SizedBox(height: 14),
          Text(
            texts.amountMissing(numbersOf(texts, unknown)),
            style: Type.textSmall.copyWith(color: colors.textSecondary),
          ),
        ],
      ],
    );
  }
}

/// The money of one kind that was taken at the doors. Whoever closed the order, this courier had the package.
class _Taken {
  _Taken(List<Stop> delivered, String method)
    : _stops = [
        for (final stop in delivered)
          if (stop.package.payment.toCollect && stop.package.payment.method == method) stop,
      ];

  final List<Stop> _stops;

  List<Stop> get known => [..._stops.where((stop) => stop.package.payment.amount != null)];
  List<Stop> get unknown => [..._stops.where((stop) => stop.package.payment.amount == null)];
  bool get any => known.isNotEmpty;
  double get sum => known.fold(0, (sum, stop) => sum + stop.package.payment.amount!);
}
