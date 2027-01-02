/// The fields of docs/orders/courier-app-api.md, "Reading". A code the app does not know stays what it is: each screen
/// treats it as the general case of its place. A field the app does not know is not kept.
class CourierRound {
  const CourierRound({required this.trip, required this.packages});

  static const empty = CourierRound(trip: null, packages: []);

  final Trip? trip;
  final List<CourierPackage> packages;

  static CourierRound fromJson(Map<String, Object?> json) => CourierRound(
    trip: _map(json['trip'], Trip.fromJson),
    packages: [for (final item in json['packages']! as List<Object?>) CourierPackage.fromJson(item! as JsonMap)],
  );
}

typedef JsonMap = Map<String, Object?>;

class Trip {
  const Trip({required this.id, required this.startedAt, required this.endedAt});

  final String id;
  final DateTime startedAt;
  final DateTime? endedAt;

  static Trip fromJson(JsonMap json) =>
      Trip(id: json['id']! as String, startedAt: _time(json['startedAt'])!, endedAt: _time(json['endedAt']));

  JsonMap toJson() => {'id': id, 'startedAt': _text(startedAt), 'endedAt': _text(endedAt)};
}

class CourierPackage {
  const CourierPackage({
    required this.id,
    required this.state,
    required this.number,
    required this.platformCodes,
    required this.platform,
    required this.itemCount,
    required this.orderedAt,
    required this.expectedAt,
    required this.assignedAt,
    required this.leftAt,
    required this.departureRefused,
    required this.payment,
    required this.report,
    required this.end,
    required this.customer,
  });

  final String id;

  /// `given`, `on_the_way`, or one of the ends.
  final String state;
  final String number;
  final List<String> platformCodes;
  final String platform;
  final int itemCount;
  final DateTime orderedAt;
  final DateTime? expectedAt;
  final DateTime assignedAt;
  final DateTime? leftAt;
  final bool departureRefused;
  final Payment payment;
  final DoorReport? report;
  final PackageEnd? end;
  final Customer? customer;

  /// The courier has it. Only then does the phone know anything of the customer.
  bool get held => heldStates.contains(state);

  static const heldStates = {'given', 'on_the_way'};

  static CourierPackage fromJson(JsonMap json) {
    final held = heldStates.contains(json['state']);
    return CourierPackage(
      id: json['id']! as String,
      state: json['state']! as String,
      number: json['number']! as String,
      platformCodes: [...?(json['platformCodes'] as List<Object?>?)?.cast<String>()],
      platform: json['platform'] as String? ?? '',
      itemCount: json['itemCount'] as int? ?? 0,
      orderedAt: _time(json['orderedAt'])!,
      expectedAt: _time(json['expectedAt']),
      assignedAt: _time(json['assignedAt'])!,
      leftAt: _time(json['leftAt']),
      departureRefused: json['departureRefused'] as bool? ?? false,
      payment: Payment.fromJson(json['payment']! as JsonMap, held: held),
      report: _map(json['report'], DoorReport.fromJson),
      end: _map(json['end'], PackageEnd.fromJson),
      // Wasla sends neither after the end. The phone does not rely on it.
      customer: held ? _map(json['customer'], Customer.fromJson) : null,
    );
  }

  JsonMap toJson() => {
    'id': id,
    'state': state,
    'number': number,
    'platformCodes': platformCodes,
    'platform': platform,
    'itemCount': itemCount,
    'orderedAt': _text(orderedAt),
    'expectedAt': _text(expectedAt),
    'assignedAt': _text(assignedAt),
    'leftAt': _text(leftAt),
    'departureRefused': departureRefused,
    'payment': payment.toJson(),
    'report': report?.toJson(),
    'end': end?.toJson(),
    'customer': customer?.toJson(),
  };

  CourierPackage withoutCustomer() => fromJson({
    ...toJson(),
    'customer': null,
    'payment': {...payment.toJson(), 'cash': null},
  });
}

class Payment {
  const Payment({
    required this.toCollect,
    required this.method,
    required this.amount,
    required this.mealCard,
    required this.mealCardForm,
    required this.cashGiven,
    required this.cashChange,
  });

  final bool toCollect;
  final String method;

  /// Null when nobody knows it: the courier asks the restaurant.
  final double? amount;
  final String? mealCard;
  final String? mealCardForm;
  final double? cashGiven;
  final double? cashChange;

  /// Nothing to collect is not the same as paid: an order whose payment nobody knows comes that way too. Only an online
  /// payment is known to be made; for the rest the courier looks at the receipt.
  bool get isPaid => !toCollect && method == 'online';

  static Payment fromJson(JsonMap json, {required bool held}) {
    final cash = held ? json['cash'] as JsonMap? : null;
    return Payment(
      toCollect: json['toCollect'] as bool? ?? false,
      method: json['method'] as String? ?? 'unknown',
      amount: _number(json['amount']),
      mealCard: json['mealCard'] as String?,
      mealCardForm: json['mealCardForm'] as String?,
      cashGiven: _number(cash?['given']),
      cashChange: _number(cash?['change']),
    );
  }

  JsonMap toJson() => {
    'toCollect': toCollect,
    'method': method,
    'amount': amount,
    'mealCard': mealCard,
    'mealCardForm': mealCardForm,
    'cash': cashGiven == null && cashChange == null ? null : {'given': cashGiven, 'change': cashChange},
  };
}

/// A report at the door that can still be taken back, or is about to be recorded.
class DoorReport {
  const DoorReport({
    required this.operationId,
    required this.kind,
    required this.recipient,
    required this.reason,
    required this.reportedAt,
    required this.undoUntil,
  });

  final String operationId;
  final String kind;
  final String? recipient;
  final String? reason;
  final DateTime reportedAt;
  final DateTime undoUntil;

  static DoorReport fromJson(JsonMap json) => DoorReport(
    operationId: json['operationId']! as String,
    kind: json['kind']! as String,
    recipient: json['recipient'] as String?,
    reason: json['reason'] as String?,
    reportedAt: _time(json['reportedAt'])!,
    undoUntil: _time(json['undoUntil'])!,
  );

  JsonMap toJson() => {
    'operationId': operationId,
    'kind': kind,
    'recipient': recipient,
    'reason': reason,
    'reportedAt': _text(reportedAt),
    'undoUntil': _text(undoUntil),
  };
}

class PackageEnd {
  const PackageEnd({required this.at, required this.by, required this.recipient, required this.reason});

  final DateTime at;
  final String by;
  final String? recipient;
  final String? reason;

  static PackageEnd fromJson(JsonMap json) => PackageEnd(
    at: _time(json['at'])!,
    by: json['by'] as String? ?? '',
    recipient: json['recipient'] as String?,
    reason: json['reason'] as String?,
  );

  JsonMap toJson() => {'at': _text(at), 'by': by, 'recipient': recipient, 'reason': reason};
}

class Customer {
  const Customer({
    required this.name,
    required this.phone,
    required this.callCode,
    required this.note,
    required this.address,
  });

  final String name;
  final String? phone;
  final String? callCode;
  final String? note;
  final Address address;

  static Customer fromJson(JsonMap json) => Customer(
    name: json['name'] as String? ?? '',
    phone: json['phone'] as String?,
    callCode: json['callCode'] as String?,
    note: json['note'] as String?,
    address: Address.fromJson(json['address']! as JsonMap),
  );

  JsonMap toJson() => {'name': name, 'phone': phone, 'callCode': callCode, 'note': note, 'address': address.toJson()};
}

class Address {
  const Address({
    required this.text,
    this.street,
    this.houseNumber,
    this.building,
    this.entrance,
    this.floor,
    this.flat,
    this.area,
    this.mainArea,
    this.city,
    this.postcode,
    this.directions,
    this.doorCode,
    this.latitude,
    this.longitude,
  });

  /// The whole address on one line, always there. Trendyol Go sends nothing else; it is shown as it is, never split.
  final String text;
  final String? street;
  final String? houseNumber;
  final String? building;
  final String? entrance;
  final String? floor;
  final String? flat;
  final String? area;
  final String? mainArea;
  final String? city;
  final String? postcode;
  final String? directions;
  final String? doorCode;
  final double? latitude;
  final double? longitude;

  static Address fromJson(JsonMap json) {
    final location = json['location'] as JsonMap?;
    return Address(
      text: json['text'] as String? ?? '',
      street: json['street'] as String?,
      houseNumber: json['houseNumber'] as String?,
      building: json['building'] as String?,
      entrance: json['entrance'] as String?,
      floor: json['floor'] as String?,
      flat: json['flat'] as String?,
      area: json['area'] as String?,
      mainArea: json['mainArea'] as String?,
      city: json['city'] as String?,
      postcode: json['postcode'] as String?,
      directions: json['directions'] as String?,
      doorCode: json['doorCode'] as String?,
      latitude: _number(location?['latitude']),
      longitude: _number(location?['longitude']),
    );
  }

  JsonMap toJson() => {
    'text': text,
    'street': street,
    'houseNumber': houseNumber,
    'building': building,
    'entrance': entrance,
    'floor': floor,
    'flat': flat,
    'area': area,
    'mainArea': mainArea,
    'city': city,
    'postcode': postcode,
    'directions': directions,
    'doorCode': doorCode,
    'location': latitude == null || longitude == null ? null : {'latitude': latitude, 'longitude': longitude},
  };
}

T? _map<T>(Object? json, T Function(JsonMap) read) => json == null ? null : read(json as JsonMap);

DateTime? _time(Object? text) => text == null ? null : DateTime.parse(text as String).toUtc();

String? _text(DateTime? time) => time?.toUtc().toIso8601String();

double? _number(Object? number) => (number as num?)?.toDouble();
