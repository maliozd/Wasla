import 'package:flutter/material.dart';

import 'colors.dart';

/// What comes up from below: a short handle, and what there is to choose.
class SheetBody extends StatelessWidget {
  const SheetBody({required this.children, super.key});

  final List<Widget> children;

  @override
  Widget build(BuildContext context) => SafeArea(
    top: false,
    child: SingleChildScrollView(
      padding: const EdgeInsets.fromLTRB(20, 10, 20, 12),
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Center(
            child: Container(
              width: 44,
              height: 5,
              decoration: BoxDecoration(color: context.colors.control, borderRadius: BorderRadius.circular(3)),
            ),
          ),
          const SizedBox(height: 18),
          ...children,
        ],
      ),
    ),
  );
}

const _top = BorderRadius.vertical(top: Radius.circular(20));

Future<void> showCourierSheet(BuildContext context, List<Widget> Function(BuildContext sheet) content) =>
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      backgroundColor: context.colors.screen,
      shape: const RoundedRectangleBorder(borderRadius: _top),
      builder: (sheet) => SheetBody(children: content(sheet)),
    );

/// A sheet that is there because of what happened and not because of a press. It goes when the courier has answered it,
/// and it is there again after the app was closed.
class SheetOver extends StatelessWidget {
  const SheetOver({required this.page, required this.children, super.key});

  final Widget page;
  final List<Widget> children;

  @override
  Widget build(BuildContext context) => Stack(
    children: [
      Positioned.fill(child: ExcludeSemantics(child: page)),
      const Positioned.fill(child: ModalBarrier(dismissible: false, color: Color(0x8C000000))),
      Positioned.fill(
        child: SafeArea(
          bottom: false,
          child: Align(
            alignment: Alignment.bottomCenter,
            child: Material(
              color: context.colors.screen,
              borderRadius: _top,
              clipBehavior: Clip.antiAlias,
              child: SheetBody(children: children),
            ),
          ),
        ),
      ),
    ],
  );
}
