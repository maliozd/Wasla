import 'package:flutter/material.dart';

import '../app.dart';
import '../connection/connection_store.dart';
import '../l10n/texts.dart';
import '../trip/trip.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/type.dart';
import 'account_screen.dart';
import 'blocked_screens.dart';
import 'connect_screens.dart';
import 'trip_screen.dart';

/// Shows the one screen that fits how the phone stands with its restaurant.
class HomeScreen extends StatefulWidget {
  const HomeScreen({super.key});

  @override
  State<HomeScreen> createState() => _HomeScreenState();
}

class _HomeScreenState extends State<HomeScreen> {
  var _tab = 0;
  var _pickingUp = false;
  Object? _urgent;

  /// What the courier opened from here makes room for something they must see now.
  void _makeRoomFor(Object? urgent) {
    if (urgent == _urgent) return;
    _urgent = urgent;
    if (urgent == null) return;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) Navigator.of(context).popUntil((route) => route.isFirst);
    });
  }

  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    if (!session.started) return ColoredBox(color: context.colors.screen);
    final notice = session.signedIn ? session.trip.notices.firstOrNull?.key : null;
    _makeRoomFor(session.obstacle ?? notice);
    if (session.obstacle == Obstacle.appTooOld) return const UpdateScreen();
    if (!session.signedIn) {
      _tab = 0;
      return const ConnectScreen();
    }
    if (session.obstacle == Obstacle.notConnected) return const NotConnectedScreen();
    final phase = session.trip.phase;
    if (!const {TripPhase.offered, TripPhase.given, TripPhase.departing}.contains(phase)) _pickingUp = false;
    // From the new package to the end of the trip there is one thing to do, and it has the whole screen.
    final busy = _pickingUp || notice != null || !const {TripPhase.waiting, TripPhase.given}.contains(phase);
    if (notice != null || const {TripPhase.departing, TripPhase.road}.contains(phase)) _tab = 0;
    final covered = busy && _tab == 0;
    return Column(
      children: [
        Expanded(
          child: IndexedStack(
            index: _tab,
            children: [
              TripScreen(pickingUp: _pickingUp, onPickUp: (pickingUp) => setState(() => _pickingUp = pickingUp)),
              const AccountScreen(),
            ],
          ),
        ),
        if (!covered) _Tabs(chosen: _tab, onChosen: (tab) => setState(() => _tab = tab)),
      ],
    );
  }
}

class _Tabs extends StatelessWidget {
  const _Tabs({required this.chosen, required this.onChosen});

  final int chosen;
  final ValueChanged<int> onChosen;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    return Material(
      color: colors.screen,
      child: SafeArea(
        top: false,
        child: Row(
          children: [
            for (final (index, (icon, name)) in [
              (CourierIcon.trip, texts.tabTrip),
              (CourierIcon.person, texts.tabAccount),
            ].indexed)
              Expanded(
                child: Semantics(
                  button: true,
                  selected: index == chosen,
                  child: GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: () => onChosen(index),
                    child: Container(
                      constraints: const BoxConstraints(minHeight: 64),
                      padding: const EdgeInsets.only(top: 6, bottom: 6),
                      decoration: BoxDecoration(
                        border: Border(
                          top: BorderSide(
                            color: index == chosen ? colors.text : colors.line,
                            width: index == chosen ? 3 : 1,
                          ),
                        ),
                      ),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Sign(icon, color: index == chosen ? colors.text : colors.textSecondary),
                          const SizedBox(height: 4),
                          Text(
                            name,
                            style: Type.captionBold.copyWith(
                              color: index == chosen ? colors.text : colors.textSecondary,
                            ),
                          ),
                        ],
                      ),
                    ),
                  ),
                ),
              ),
          ],
        ),
      ),
    );
  }
}
