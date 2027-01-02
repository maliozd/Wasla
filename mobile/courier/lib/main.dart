import 'package:flutter/material.dart';

void main() => runApp(const CourierApp());

/// An empty start: the folder builds and is checked before anything is in it.
class CourierApp extends StatelessWidget {
  const CourierApp({super.key});

  @override
  Widget build(BuildContext context) => const MaterialApp(title: 'Wasla Kurye', home: Scaffold());
}
