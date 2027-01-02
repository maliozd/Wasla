import 'package:intl/intl.dart';

import '../l10n/texts.dart';
import '../round/courier_package.dart';
import '../trip/trip.dart';
import 'parts.dart';

/// The codes of the contract in the app's own words. A code that is not known here is the general case of its place.

/// "149", "149 and 151", "149, 151 and 152".
String listed(Texts texts, Iterable<String> numbers) {
  final all = [...numbers.map(theirs)];
  if (all.length < 2) return all.firstOrNull ?? '';
  return texts.and(all.sublist(0, all.length - 1).join(', '), all.last);
}

String numbersOf(Texts texts, Iterable<Stop> stops) => listed(texts, stops.map((stop) => stop.number));

/// Turkish lira, the way the language writes numbers.
String money(Texts texts, double amount) {
  final comma = const {'tr', 'ru'}.contains(texts.localeName);
  return theirs('₺${NumberFormat('#,##0.00', comma ? 'tr' : 'en').format(amount)}');
}

String timeOf(DateTime time) => theirs(DateFormat('HH:mm', 'en').format(time.toLocal()));

/// How long ago the customer ordered.
String ageOf(Texts texts, DateTime orderedAt, DateTime now) {
  final minutes = now.difference(orderedAt).inMinutes.clamp(0, 99 * 60);
  return minutes < 100 ? texts.minutes(minutes) : texts.hoursMinutes(minutes ~/ 60, minutes % 60);
}

/// The name of a platform as the restaurant knows it. Null for the restaurant's own order page.
String? platformName(String? platform) => switch (platform) {
  'yemeksepeti' => 'Yemeksepeti',
  'trendyol_go' => 'Trendyol Go',
  _ => null,
};

String? _mealCard(Texts texts, Payment payment) {
  if (payment.method != 'meal_card') return null;
  final name = switch (payment.mealCard) {
    'pluxee' => 'Pluxee',
    'multinet' => 'Multinet',
    'edenred' => 'Edenred',
    'setcard' => 'Setcard',
    'metropol_card' => 'MetropolCard',
    'tokenflex' => 'Tokenflex',
    'paye' => 'Paye',
    'i_wallet' => 'iWallet',
    _ => texts.mealCard,
  };
  return switch (payment.mealCardForm) {
    'card' => texts.formCard(name),
    'code' => texts.formCode(name),
    'mobile' => texts.formMobile(name),
    _ => name,
  };
}

/// One or two words for a list.
String paymentShort(Texts texts, Payment payment) => switch (payment) {
  Payment(toCollect: false, method: 'unknown') => texts.seeReceipt,
  Payment(toCollect: false) => texts.paidOnline,
  Payment(method: 'cash') => texts.atDoorCash,
  Payment(method: 'card') => texts.atDoorCard,
  Payment(method: 'meal_card') => texts.atDoorWith(_mealCard(texts, payment)!),
  _ => texts.collect,
};

/// The heading above an amount to collect.
String collectTitle(Texts texts, Payment payment) => switch (payment.method) {
  'cash' => texts.collectCash,
  'card' => texts.collectCard,
  'meal_card' => texts.collectWith(_mealCard(texts, payment)!),
  _ => texts.collect,
};

String collectFirst(Texts texts, Payment payment) => switch (payment.method) {
  'cash' => texts.firstCash,
  'card' => texts.firstCard,
  _ => texts.firstPayment,
};

/// To whom a package was handed, as the end of a line that begins with the time.
String handedTo(Texts texts, String? recipient) => switch (recipient) {
  'customer' => texts.doneCustomer,
  'security_or_doorman' => texts.doneSecurity,
  'left_at_door' => texts.doneDoor,
  _ => texts.done,
};

/// The comma between the time and what happened at it.
String timed(Texts texts, DateTime? time, String what) =>
    time == null ? what : '${timeOf(time)}${texts.localeName == 'ar' ? '،' : ','} $what';

/// What stands beside a stop's number in the list of the trip.
String stopLine(Texts texts, Stop stop) {
  switch (stop.state) {
    case StopState.given || StopState.leaving || StopState.onTheWay:
      final payment = paymentShort(texts, stop.package.payment);
      // Inside a line it does not begin with a capital. The name of a meal card does.
      final inLine = stop.package.payment.method == 'meal_card'
          ? payment
          : payment.replaceRange(0, 1, payment.substring(0, 1).toLowerCase());
      final name = stop.package.customer?.name.trim() ?? '';
      return [if (name.isNotEmpty) theirs(name), inLine].join(texts.localeName == 'ar' ? '، ' : ', ');
    case StopState.delivered:
      return timed(texts, stop.at, handedTo(texts, stop.recipient));
    case StopState.undelivered || StopState.cancelled || StopState.withdrawn:
      return texts.goesBack;
  }
}
