import 'dart:convert';

/// What only the phone knows of a trip: the courier's own order of the stops and what they have seen already. Ids, order
/// numbers and times, nothing of a customer. It lives as long as the list of packages it belongs to.
class TripNotes {
  const TripNotes({
    this.taken = const {},
    this.route = const [],
    this.told = const {},
    this.closed = const {},
    this.calls = const {},
    this.gone = const {},
  });

  /// Packages the courier said "I take it" to. Nobody is told; the server only knows a refusal.
  final Set<String> taken;

  /// The courier's own order of the stops, the first one first.
  final List<String> route;

  /// Packages whose end, made by somebody else, the courier has read about.
  final Set<String> told;

  /// Packages of a trip the courier has finished with "I'm at the restaurant".
  final Set<String> closed;

  /// When the courier called a customer, by the phone's ordinary clock.
  final Map<String, List<int>> calls;

  /// Packages that were given and then left the list before they left the restaurant: their numbers by their ids. The
  /// server no longer sends them, so the phone cannot say who took them back.
  final Map<String, String> gone;

  static TripNotes fromJson(String text) {
    final json = jsonDecode(text) as Map<String, Object?>;
    List<String> ids(String name) => (json[name]! as List<Object?>).cast<String>();
    return TripNotes(
      taken: ids('taken').toSet(),
      route: ids('route'),
      told: ids('told').toSet(),
      closed: ids('closed').toSet(),
      calls: {
        for (final MapEntry(:key, :value) in (json['calls']! as Map<String, Object?>).entries)
          key: (value! as List<Object?>).cast<int>(),
      },
      gone: (json['gone']! as Map<String, Object?>).cast<String, String>(),
    );
  }

  String toJson() => jsonEncode({
    'taken': [...taken],
    'route': route,
    'told': [...told],
    'closed': [...closed],
    'calls': calls,
    'gone': gone,
  });

  TripNotes copyWith({
    Set<String>? taken,
    List<String>? route,
    Set<String>? told,
    Set<String>? closed,
    Map<String, List<int>>? calls,
    Map<String, String>? gone,
  }) => TripNotes(
    taken: taken ?? this.taken,
    route: route ?? this.route,
    told: told ?? this.told,
    closed: closed ?? this.closed,
    calls: calls ?? this.calls,
    gone: gone ?? this.gone,
  );

  /// Without the packages that are no longer in the list.
  TripNotes only(Set<String> listed) => copyWith(
    taken: taken.intersection(listed),
    route: [...route.where(listed.contains)],
    told: told.intersection(listed),
    closed: closed.intersection(listed),
    calls: {
      for (final MapEntry(:key, :value) in calls.entries)
        if (listed.contains(key)) key: value,
    },
  );
}
