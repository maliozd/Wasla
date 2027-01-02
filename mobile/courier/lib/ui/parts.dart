import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_svg/flutter_svg.dart';
import 'package:intl/intl.dart' hide TextDirection;

import 'colors.dart';
import 'type.dart';

enum CourierIcon {
  appearance,
  back,
  ban,
  bell,
  bringBack,
  cameraOff,
  card,
  cash,
  checkCircle,
  clock,
  device,
  done,
  door,
  down,
  language,
  list,
  location,
  navigate,
  next,
  note,
  offline,
  package,
  person,
  phone,
  qr,
  restaurant,
  retry,
  route,
  signOut,
  trip,
  up,
  warning;

  String get _asset => 'assets/icons/${name.replaceAllMapped(RegExp('[A-Z]'), (m) => '_${m[0]!.toLowerCase()}')}.svg';
}

/// A drawn sign. It never stands alone for a meaning, so a screen reader passes over it.
class Sign extends StatelessWidget {
  const Sign(this.icon, {this.size = 24, this.color, super.key});

  final CourierIcon icon;
  final double size;
  final Color? color;

  /// The signs that point somewhere point the other way in Arabic.
  static const _pointing = {CourierIcon.back, CourierIcon.bringBack, CourierIcon.next, CourierIcon.signOut};

  @override
  Widget build(BuildContext context) => SvgPicture.asset(
    icon._asset,
    width: size,
    height: size,
    matchTextDirection: _pointing.contains(icon),
    excludeFromSemantics: true,
    colorFilter: ColorFilter.mode(color ?? context.colors.text, BlendMode.srcIn),
  );
}

enum ButtonKind { main, second, text }

class CourierButton extends StatefulWidget {
  const CourierButton(
    this.label, {
    required this.onPressed,
    this.kind = ButtonKind.main,
    this.icon,
    this.settles = false,
    this.minHeight,
    super.key,
  });

  final String label;

  /// Null while it cannot be pressed.
  final VoidCallback? onPressed;
  final ButtonKind kind;
  final CourierIcon? icon;

  /// It appears where another button was a moment ago, and what it does cannot be undone. A press meant for the other one
  /// must not reach it, so it takes none for three seconds.
  final bool settles;

  /// Lower inside a card.
  final double? minHeight;

  @override
  State<CourierButton> createState() => _CourierButtonState();
}

class _CourierButtonState extends State<CourierButton> {
  var _down = false;
  late var _settling = widget.settles;
  Timer? _timer;

  @override
  void initState() {
    super.initState();
    if (_settling) _timer = Timer(const Duration(seconds: 3), () => setState(() => _settling = false));
  }

  @override
  void dispose() {
    _timer?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final main = widget.kind == ButtonKind.main;
    final off = widget.onPressed == null || _settling;
    final foreground = off
        ? colors.textSecondary
        : main
        ? colors.actionText
        : colors.text;
    return Semantics(
      button: true,
      enabled: !off,
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTap: off ? null : widget.onPressed,
        onTapDown: off ? null : (_) => setState(() => _down = true),
        onTapUp: (_) => setState(() => _down = false),
        onTapCancel: () => setState(() => _down = false),
        child: Container(
          constraints: BoxConstraints(
            minHeight: widget.minHeight ?? (widget.kind == ButtonKind.text ? 48 : 64),
            minWidth: double.infinity,
          ),
          padding: const EdgeInsets.symmetric(horizontal: 20, vertical: 8),
          decoration: BoxDecoration(
            color: switch (widget.kind) {
              ButtonKind.main || ButtonKind.second when off => colors.muted,
              ButtonKind.main => _down ? colors.actionPressed : colors.action,
              ButtonKind.second => _down ? colors.muted : colors.raised,
              ButtonKind.text => _down ? colors.muted : null,
            },
            border: widget.kind == ButtonKind.second && !off ? Border.all(color: colors.control, width: 1.5) : null,
            borderRadius: BorderRadius.circular(12),
          ),
          child: Row(
            mainAxisAlignment: MainAxisAlignment.center,
            children: [
              if (widget.icon case final icon?) ...[Sign(icon, color: foreground), const SizedBox(width: 12)],
              Flexible(
                child: Text(
                  widget.label,
                  textAlign: TextAlign.center,
                  style: (main ? Type.action : Type.actionSmall).copyWith(color: foreground),
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

/// A screen: what there is to read, and below it what there is to do. With large text the upper part scrolls.
class CourierPage extends StatelessWidget {
  const CourierPage({
    required this.children,
    this.actions = const [],
    this.heading,
    this.headingEnd,
    this.banner,
    this.topSpace = 8,
    this.safeBottom = true,
    super.key,
  });

  final List<Widget> children;
  final List<Widget> actions;

  /// The title beside the way back.
  final String? heading;

  /// A few words at the other end of the title's line.
  final String? headingEnd;
  final Widget? banner;
  final double topSpace;

  /// False where the tabs are below.
  final bool safeBottom;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final night = Theme.of(context).brightness == Brightness.dark;
    return AnnotatedRegion(
      value: night ? SystemUiOverlayStyle.light : SystemUiOverlayStyle.dark,
      child: Scaffold(
        backgroundColor: colors.screen,
        body: SafeArea(
          bottom: safeBottom,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              ?banner,
              if (heading case final heading?) _Heading(heading, end: headingEnd),
              Expanded(
                child: CustomScrollView(
                  slivers: [
                    SliverPadding(
                      padding: EdgeInsets.fromLTRB(20, topSpace, 20, 16),
                      sliver: SliverFillRemaining(
                        hasScrollBody: false,
                        child: Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: children),
                      ),
                    ),
                  ],
                ),
              ),
              if (actions.isNotEmpty)
                Container(
                  decoration: BoxDecoration(
                    border: Border(top: BorderSide(color: colors.line)),
                  ),
                  padding: const EdgeInsets.fromLTRB(20, 12, 20, 12),
                  child: Column(
                    children: [
                      for (final (index, action) in actions.indexed) ...[
                        if (index > 0) const SizedBox(height: 8),
                        action,
                      ],
                    ],
                  ),
                ),
            ],
          ),
        ),
      ),
    );
  }
}

class _Heading extends StatelessWidget {
  const _Heading(this.title, {this.end});

  final String title;
  final String? end;

  @override
  Widget build(BuildContext context) => Padding(
    padding: const EdgeInsetsDirectional.fromSTEB(8, 4, 20, 4),
    child: Row(
      children: [
        Semantics(
          button: true,
          label: MaterialLocalizations.of(context).backButtonTooltip,
          child: GestureDetector(
            behavior: HitTestBehavior.opaque,
            onTap: () => Navigator.of(context).maybePop(),
            child: const SizedBox(width: 48, height: 48, child: Center(child: Sign(CourierIcon.back))),
          ),
        ),
        const SizedBox(width: 4),
        Expanded(
          child: Semantics(
            header: true,
            child: Text(title, style: Type.titleSmall.copyWith(color: context.colors.text)),
          ),
        ),
        if (end case final end?) ...[
          const SizedBox(width: 12),
          Expanded(
            child: Text(
              end,
              textAlign: TextAlign.end,
              style: Type.textSmallBold.copyWith(color: context.colors.text),
            ),
          ),
        ],
      ],
    ),
  );
}

/// A title and the sentence under it.
class Lead extends StatelessWidget {
  const Lead(this.title, {this.text, super.key});

  final String title;
  final String? text;

  @override
  Widget build(BuildContext context) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      Semantics(
        header: true,
        child: Text(title, style: Type.title.copyWith(color: context.colors.text)),
      ),
      if (text case final text?) ...[
        const SizedBox(height: 8),
        Text(text, style: Type.text.copyWith(color: context.colors.textSecondary)),
      ],
    ],
  );
}

class WaslaLogo extends StatelessWidget {
  const WaslaLogo({super.key});

  @override
  Widget build(BuildContext context) => Align(
    alignment: AlignmentDirectional.centerStart,
    child: SvgPicture.asset('assets/logo.svg', width: 132, height: 50, semanticsLabel: 'Wasla'),
  );
}

/// The dark square with a sign, above a message that fills the screen.
class SignSquare extends StatelessWidget {
  const SignSquare(this.icon, {super.key});

  final CourierIcon icon;

  @override
  Widget build(BuildContext context) => Align(
    alignment: AlignmentDirectional.centerStart,
    child: Container(
      width: 64,
      height: 64,
      alignment: Alignment.center,
      decoration: BoxDecoration(color: context.colors.plate, borderRadius: BorderRadius.circular(6)),
      child: Sign(icon, size: 34, color: context.colors.plateText),
    ),
  );
}

/// One line of a list: a sign, what it is, and how it stands now.
class CourierRow extends StatelessWidget {
  const CourierRow({required this.icon, required this.title, required this.onTap, this.value, super.key});

  final CourierIcon icon;
  final String title;
  final String? value;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    return MergeSemantics(
      child: Semantics(
        button: true,
        child: GestureDetector(
          behavior: HitTestBehavior.opaque,
          onTap: onTap,
          child: Container(
            constraints: const BoxConstraints(minHeight: 64),
            padding: const EdgeInsets.symmetric(vertical: 10),
            decoration: BoxDecoration(
              border: Border(bottom: BorderSide(color: colors.line)),
            ),
            child: Row(
              children: [
                Sign(icon),
                const SizedBox(width: 14),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      Text(title, style: Type.text.copyWith(color: colors.text)),
                      if (value case final value?)
                        Text(value, style: Type.caption.copyWith(color: colors.textSecondary)),
                    ],
                  ),
                ),
                const SizedBox(width: 14),
                const Sign(CourierIcon.next),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

/// A name or an address, written by somebody else. It keeps the direction of its own letters, also on an Arabic screen:
/// "No:52 K:1" turned around is another address, and "Deniz K." became ".Deniz K".
class TheirText extends StatelessWidget {
  const TheirText(this.text, this.style, {super.key, this.lines});

  final String text;
  final TextStyle style;
  final int? lines;

  @override
  Widget build(BuildContext context) => Text(
    text,
    style: style,
    maxLines: lines,
    overflow: lines == null ? null : TextOverflow.ellipsis,
    textDirection: Bidi.detectRtlDirectionality(text) ? TextDirection.rtl : TextDirection.ltr,
    textAlign: Directionality.of(context) == TextDirection.rtl ? TextAlign.right : TextAlign.left,
  );
}

/// The same inside a sentence of the app.
String theirs(String text) => '\u2068$text\u2069';
