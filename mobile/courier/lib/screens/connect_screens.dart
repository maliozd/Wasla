import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../sync/session.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/type.dart';
import 'scan_screen.dart';

/// The first screen of a phone that belongs to no restaurant yet (drawing 01).
class ConnectScreen extends StatelessWidget {
  const ConnectScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    return CourierPage(
      actions: [
        CourierButton(texts.scanCode, icon: CourierIcon.qr, onPressed: () => ScanScreen.open(context)),
        CourierButton(texts.typeCode, kind: ButtonKind.second, onPressed: () => TypeCodeScreen.open(context)),
      ],
      children: [
        const WaslaLogo(),
        const SizedBox(height: 28),
        Lead(texts.connectTitle, text: texts.connectText),
        const SizedBox(height: 28),
        Expanded(
          child: Center(
            child: Container(
              width: 200,
              height: 200,
              alignment: Alignment.center,
              decoration: BoxDecoration(color: context.colors.muted, borderRadius: BorderRadius.circular(20)),
              child: const Sign(CourierIcon.qr, size: 112),
            ),
          ),
        ),
      ],
    );
  }
}

String codeFailureText(Texts texts, CodeFailure failure) => switch (failure) {
  CodeFailure.invalid => texts.codeInvalid,
  CodeFailure.tooManyTyped => texts.codeTooManyTyped,
  CodeFailure.tooMany => texts.codeTooMany,
  CodeFailure.noAnswer => texts.codeNoAnswer,
  CodeFailure.appTooOld => texts.updateText,
};

/// The six digits under the QR code (drawings 05 and 73). The phone's own number keys type them.
class TypeCodeScreen extends StatefulWidget {
  const TypeCodeScreen({super.key});

  static Future<void> open(BuildContext context) =>
      Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => const TypeCodeScreen()));

  @override
  State<TypeCodeScreen> createState() => _TypeCodeScreenState();
}

class _TypeCodeScreenState extends State<TypeCodeScreen> {
  static const _length = 6;

  final _code = TextEditingController();
  final _focus = FocusNode();
  CodeFailure? _failure;
  var _asking = false;

  @override
  void dispose() {
    _code.dispose();
    _focus.dispose();
    super.dispose();
  }

  Future<void> _changed(String code) async {
    setState(() => _failure = null);
    if (code.length < _length || _asking) return;
    setState(() => _asking = true);
    CodeFailure? failure;
    try {
      final owner = await AppScope.read(context).session.lookAt(code);
      if (!mounted) return;
      await CodeOwnerScreen.open(context, owner);
      if (!mounted) return;
      // Back from there: this was not the right restaurant.
      _code.clear();
    } on CodeRefused catch (refused) {
      failure = refused.failure;
    }
    if (!mounted) return;
    setState(() {
      _asking = false;
      _failure = failure;
    });
    _focus.requestFocus();
  }

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    return CourierPage(
      heading: texts.typeTitle,
      children: [
        Text(texts.typeText, style: Type.text.copyWith(color: colors.textSecondary)),
        const SizedBox(height: 24),
        Stack(
          children: [
            ExcludeSemantics(
              child: Directionality(
                textDirection: TextDirection.ltr,
                child: Row(
                  children: [
                    for (var i = 0; i < _length; i++) ...[
                      if (i > 0) const SizedBox(width: 10),
                      Expanded(
                        child: _DigitCell(
                          i < _code.text.length ? _code.text[i] : '',
                          current: i == _code.text.length,
                          wrong: _failure != null,
                        ),
                      ),
                    ],
                  ],
                ),
              ),
            ),
            // The real field lies over the boxes and shows nothing: one field for the keys, pasting and screen readers.
            Positioned.fill(
              child: Semantics(
                label: texts.codeField,
                child: TextField(
                  controller: _code,
                  focusNode: _focus,
                  autofocus: true,
                  readOnly: _asking,
                  onChanged: _changed,
                  onTap: () {
                    if (_failure == null) return;
                    _code.clear();
                    setState(() => _failure = null);
                  },
                  keyboardType: TextInputType.number,
                  autofillHints: const [AutofillHints.oneTimeCode],
                  inputFormatters: [FilteringTextInputFormatter.digitsOnly, LengthLimitingTextInputFormatter(_length)],
                  showCursor: false,
                  enableInteractiveSelection: false,
                  expands: true,
                  maxLines: null,
                  style: const TextStyle(color: Colors.transparent, fontSize: 1),
                  decoration: const InputDecoration(border: InputBorder.none, contentPadding: EdgeInsets.zero),
                ),
              ),
            ),
          ],
        ),
        if (_failure case final failure?) ...[
          const SizedBox(height: 10),
          Semantics(
            liveRegion: true,
            child: Text(codeFailureText(texts, failure), style: Type.textSmallBold.copyWith(color: colors.danger)),
          ),
        ],
        const SizedBox(height: 24),
        CourierButton(
          texts.scanInstead,
          kind: ButtonKind.second,
          icon: CourierIcon.qr,
          onPressed: () => ScanScreen.open(context, replace: true),
        ),
      ],
    );
  }
}

class _DigitCell extends StatelessWidget {
  const _DigitCell(this.digit, {required this.current, required this.wrong});

  final String digit;
  final bool current;
  final bool wrong;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final filled = digit.isNotEmpty;
    return Container(
      height: 64,
      alignment: Alignment.center,
      decoration: BoxDecoration(
        color: wrong ? colors.dangerBackground : colors.raised,
        borderRadius: BorderRadius.circular(12),
        border: Border.all(
          color: wrong
              ? colors.danger
              : filled || current
              ? colors.text
              : colors.control,
          width: wrong || current ? 2.5 : 1.5,
        ),
      ),
      child: Text(
        digit,
        textScaler: TextScaler.noScaling,
        style: Type.number.copyWith(color: wrong ? colors.danger : colors.text),
      ),
    );
  }
}

/// Whose code it is, before anything is decided (drawing 02). Until "connect" nothing has changed anywhere.
class CodeOwnerScreen extends StatefulWidget {
  const CodeOwnerScreen(this.owner, {super.key});

  final CodeOwner owner;

  static Future<void> open(BuildContext context, CodeOwner owner) =>
      Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => CodeOwnerScreen(owner)));

  @override
  State<CodeOwnerScreen> createState() => _CodeOwnerScreenState();
}

class _CodeOwnerScreenState extends State<CodeOwnerScreen> {
  CodeFailure? _failure;
  var _asking = false;

  Future<void> _connect() async {
    setState(() {
      _asking = true;
      _failure = null;
    });
    try {
      await AppScope.read(context).session.connect(widget.owner);
      if (mounted) Navigator.of(context).popUntil((route) => route.isFirst);
    } on CodeRefused catch (refused) {
      if (!mounted) return;
      setState(() {
        _asking = false;
        _failure = refused.failure;
      });
    }
  }

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    return CourierPage(
      actions: [
        CourierButton(texts.connect, onPressed: _asking ? null : _connect),
        CourierButton(
          texts.notMine,
          kind: ButtonKind.text,
          onPressed: _asking ? null : () => Navigator.of(context).pop(),
        ),
      ],
      children: [
        const WaslaLogo(),
        const SizedBox(height: 24),
        Lead(texts.hello(theirs(widget.owner.courierName)), text: texts.helloText),
        const SizedBox(height: 24),
        Container(
          padding: const EdgeInsets.all(20),
          decoration: BoxDecoration(color: colors.muted, borderRadius: BorderRadius.circular(12)),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const Sign(CourierIcon.restaurant, size: 32),
              const SizedBox(height: 6),
              TheirText(widget.owner.restaurantName, Type.titleSmall.copyWith(color: colors.text)),
            ],
          ),
        ),
        if (_failure case final failure?) ...[
          const SizedBox(height: 16),
          Semantics(
            liveRegion: true,
            child: Text(codeFailureText(texts, failure), style: Type.textSmallBold.copyWith(color: colors.danger)),
          ),
        ],
      ],
    );
  }
}
