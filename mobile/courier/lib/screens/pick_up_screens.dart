import 'dart:async';

import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../trip/trip.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/plates.dart';
import '../ui/sheets.dart';
import '../ui/trip_parts.dart';
import '../ui/type.dart';
import '../ui/wording.dart';

/// A package the courier has not answered yet (drawing 12). One at a time.
class OfferedPage extends StatelessWidget {
  const OfferedPage(this.stop, {this.banner, super.key});

  final Stop stop;
  final Widget? banner;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    return CourierPage(
      banner: banner,
      actions: [
        CourierButton(texts.take, icon: CourierIcon.done, onPressed: () => session.take(stop.id)),
        CourierButton(texts.cannotTake, kind: ButtonKind.second, onPressed: () => _refuse(context)),
      ],
      children: [
        const SizedBox(height: 8),
        Row(
          children: [
            const Sign(CourierIcon.bell, size: 30),
            const SizedBox(width: 14),
            Expanded(child: Lead(texts.newDelivery)),
          ],
        ),
        const SizedBox(height: 26),
        if (stop.package.customer case final customer?) AddressPlate(customer.address),
        const SizedBox(height: 20),
        for (final (title, value) in [
          (texts.order, stop.number),
          (texts.inYourTrip, texts.stopPlace(stop.place)),
          (texts.payment, paymentShort(texts, stop.package.payment)),
        ])
          MergeSemantics(
            child: Container(
              padding: const EdgeInsets.symmetric(vertical: 10),
              decoration: BoxDecoration(
                border: Border(bottom: BorderSide(color: colors.line)),
              ),
              child: Row(
                children: [
                  Expanded(
                    flex: 2,
                    child: Text(title, style: Type.text.copyWith(color: colors.textSecondary)),
                  ),
                  const SizedBox(width: 12),
                  Expanded(
                    flex: 3,
                    child: Text(
                      theirs(value),
                      textAlign: TextAlign.end,
                      style: Type.doorSmall.copyWith(color: colors.text),
                    ),
                  ),
                ],
              ),
            ),
          ),
      ],
    );
  }

  /// Drawing 13. Choosing the reason is the answer.
  void _refuse(BuildContext context) {
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    unawaited(
      showCourierSheet(
        context,
        (sheet) => [
          Lead(texts.whyNotTake, text: texts.whyNotTakeText),
          const SizedBox(height: 14),
          for (final (reason, icon, title) in [
            ('on_another_delivery', CourierIcon.trip, texts.onAnotherDelivery),
            ('not_available_now', CourierIcon.clock, texts.notAvailableNow),
            ('vehicle_problem', CourierIcon.warning, texts.vehicleProblem),
            ('far_from_restaurant', CourierIcon.location, texts.farFromRestaurant),
          ]) ...[
            ChoiceRow(
              icon: icon,
              title: title,
              onTap: () {
                Navigator.of(sheet).pop();
                unawaited(session.refuse(stop.id, reason: reason));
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

/// The packages that wait at the restaurant, in the order of the stops (drawings 14 and 19).
class GivenPage extends StatelessWidget {
  const GivenPage(this.trip, {required this.onPickUp, this.banner, super.key});

  final TripView trip;
  final VoidCallback onPickUp;
  final Widget? banner;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final connection = AppScope.of(context).session.connection;
    return CourierPage(
      safeBottom: false,
      banner: banner,
      actions: [CourierButton(texts.takePackages, icon: CourierIcon.package, onPressed: onPickUp)],
      children: [
        Lead(texts.deliveries(trip.given.length)),
        const SizedBox(height: 12),
        StopRow(
          mark: StopMark.now,
          first: true,
          child: Padding(
            padding: const EdgeInsets.only(top: 6, bottom: 20),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                TheirText(connection?.restaurantName ?? '', Type.titleSmall.copyWith(color: colors.text)),
                Text(texts.pickUpHere, style: Type.textSmall.copyWith(color: colors.textSecondary)),
              ],
            ),
          ),
        ),
        for (final stop in trip.given)
          StopRow.stop(texts, colors, stop, now: false, line: theirs(stop.package.customer?.name ?? '')),
      ],
    );
  }
}

/// The courier compares the numbers with the receipts and leaves with what they ticked (drawings 20 to 22, 24 and 25).
/// It stays as it is while the departure is being sent.
class PickUpPage extends StatefulWidget {
  const PickUpPage(this.trip, {required this.onBack, this.banner, super.key});

  final TripView trip;
  final VoidCallback onBack;
  final Widget? banner;

  @override
  State<PickUpPage> createState() => _PickUpPageState();
}

class _PickUpPageState extends State<PickUpPage> {
  final _ticked = <String>{};
  var _order = const <String>[];

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final trip = widget.trip;
    final sending = trip.phase == TripPhase.departing;
    // Nothing moves while it is being sent: the ticked packages are stops by then, and the others are not.
    if (!sending) _order = [for (final stop in trip.given) stop.id];
    final byId = {
      for (final stop in [...trip.departing, ...trip.given]) stop.id: stop,
    };
    final stops = [
      for (final id in {..._order, ...byId.keys}) ?byId[id],
    ];
    bool ticked(Stop stop) => stop.state == StopState.leaving || _ticked.contains(stop.id);
    final leaving = [...stops.where(ticked)];
    final staying = [...stops.where((stop) => !ticked(stop))];
    return PopScope(
      canPop: false,
      onPopInvokedWithResult: (popped, _) {
        if (!popped && !sending) widget.onBack();
      },
      child: CourierPage(
        heading: texts.takePackages,
        banner: widget.banner,
        actions: sending
            ? [CourierButton(texts.sending, onPressed: null)]
            : [
                if (staying.isNotEmpty)
                  Text(
                    leaving.isEmpty ? texts.nothingTicked : texts.staysHere(numbersOf(texts, staying)),
                    textAlign: TextAlign.center,
                    style: Type.textSmall.copyWith(color: colors.textSecondary),
                  )
                else if (leaving.length > 1)
                  CourierButton(
                    texts.changeOrder,
                    kind: ButtonKind.text,
                    icon: CourierIcon.list,
                    onPressed: () => openStopOrder(context, leaving),
                  ),
                CourierButton(
                  leaving.isEmpty ? texts.leave : texts.leaveWith(leaving.length),
                  icon: leaving.isEmpty ? null : CourierIcon.navigate,
                  onPressed: leaving.isEmpty ? null : () => _leave(leaving),
                ),
              ],
        children: [
          Text(texts.tickPackages, style: Type.text.copyWith(color: colors.textSecondary)),
          const SizedBox(height: 12),
          for (final stop in stops) ...[
            TickCard(
              stop,
              ticked: ticked(stop),
              onTap: sending
                  ? null
                  : () => setState(() => _ticked.contains(stop.id) ? _ticked.remove(stop.id) : _ticked.add(stop.id)),
            ),
            const SizedBox(height: 12),
          ],
        ],
      ),
    );
  }

  /// The platform is told at once and nobody can take that back, so this is asked.
  void _leave(List<Stop> stops) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.read(context).session;
    final numbers = numbersOf(texts, stops);
    final told = stops.any((stop) => platformName(stop.package.platform) != null);
    unawaited(
      showCourierSheet(
        context,
        (sheet) => [
          Lead(texts.leaveQuestion(stops.length)),
          const SizedBox(height: 10),
          Text(
            told ? texts.leaveText(numbers) : texts.leaveTextOwn(numbers),
            style: Type.text.copyWith(color: colors.text),
          ),
          const SizedBox(height: 14),
          CourierButton(
            texts.leaving,
            icon: CourierIcon.navigate,
            onPressed: () {
              Navigator.of(sheet).pop();
              unawaited(session.leave([for (final stop in stops) stop.id]));
            },
          ),
          const SizedBox(height: 14),
          CourierButton(texts.cancel, kind: ButtonKind.second, onPressed: () => Navigator.of(sheet).pop()),
        ],
      ),
    );
  }
}

void openStopOrder(BuildContext context, List<Stop> stops) => unawaited(
  Navigator.of(context)
      .push<void>(MaterialPageRoute(builder: (_) => StopOrderPage([for (final stop in stops) stop.id]))),
);

/// Where to first (drawing 23). Buttons and not dragging: it works with a glove and with a screen reader.
class StopOrderPage extends StatefulWidget {
  const StopOrderPage(this.ids, {super.key});

  final List<String> ids;

  @override
  State<StopOrderPage> createState() => _StopOrderPageState();
}

class _StopOrderPageState extends State<StopOrderPage> {
  late final _ids = [...widget.ids];

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    final open = {
      for (final stop in [...session.trip.given, ...session.trip.ahead]) stop.id: stop,
    };
    // A package can be taken back or delivered by the restaurant meanwhile.
    final stops = [for (final id in _ids) ?open[id]];
    return CourierPage(
      heading: texts.stopOrder,
      actions: [
        CourierButton(
          texts.saveOrder,
          icon: CourierIcon.done,
          onPressed: () {
            unawaited(session.setRoute([for (final stop in stops) stop.id]));
            Navigator.of(context).pop();
          },
        ),
      ],
      children: [
        Text(texts.stopOrderText, style: Type.text.copyWith(color: colors.textSecondary)),
        const SizedBox(height: 22),
        for (final (index, stop) in stops.indexed) ...[
          Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    if (stop.package.customer case final customer?) ...[
                      AddressPlate(
                        customer.address,
                        size: PlateSize.medium,
                        state: index == 0 ? PlateState.now : PlateState.next,
                      ),
                      const SizedBox(height: 8),
                    ],
                    Text(
                      [theirs(stop.number), theirs(stop.package.customer?.name ?? '')].join(', '),
                      style: Type.textSmall.copyWith(color: colors.textSecondary),
                    ),
                  ],
                ),
              ),
              const SizedBox(width: 10),
              Column(
                children: [
                  _Arrow(
                    CourierIcon.up,
                    label: texts.moveUp(stop.number),
                    onTap: index == 0 ? null : () => _swap(stop, stops[index - 1]),
                  ),
                  const SizedBox(height: 8),
                  _Arrow(
                    CourierIcon.down,
                    label: texts.moveDown(stop.number),
                    onTap: index == stops.length - 1 ? null : () => _swap(stop, stops[index + 1]),
                  ),
                ],
              ),
            ],
          ),
          const SizedBox(height: 22),
        ],
      ],
    );
  }

  void _swap(Stop a, Stop b) => setState(() {
    final (from, to) = (_ids.indexOf(a.id), _ids.indexOf(b.id));
    _ids[from] = b.id;
    _ids[to] = a.id;
  });
}

class _Arrow extends StatelessWidget {
  const _Arrow(this.icon, {required this.label, required this.onTap});

  final CourierIcon icon;
  final String label;
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final off = onTap == null;
    return Semantics(
      button: true,
      enabled: !off,
      label: label,
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTap: onTap,
        child: Container(
          width: 56,
          height: 52,
          alignment: Alignment.center,
          decoration: BoxDecoration(
            color: off ? colors.muted : colors.raised,
            border: off ? null : Border.all(color: colors.control, width: 1.5),
            borderRadius: BorderRadius.circular(12),
          ),
          child: Sign(icon, color: off ? colors.textSecondary : colors.text),
        ),
      ),
    );
  }
}
