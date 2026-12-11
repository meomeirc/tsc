using Microsoft.Xna.Framework.Input;
using Keys = Microsoft.Xna.Framework.Input.Keys;

namespace TSC.Input;

/// <summary>
/// Shared single-line text editing state for native and skinned UI fields.
/// Character input may come from the window TextInput event (native menus) or
/// a host-provided keyboard mapper (the chart editor), while all editing logic
/// remains centralized here.
/// </summary>
internal class TextInputController
{
    private static TextInputController? _keyboardFocusOwner;

    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private string _snapshot = string.Empty;
    private readonly Dictionary<Keys, double> _keyRepeatRemaining = new();
    private readonly HashSet<Keys> _keyRepeatHeld = new();
    private readonly HashSet<Keys> _keyRepeatPulses = new();
    private readonly HashSet<Keys> _keyRepeatInitialPulses = new();
    private char? _repeatCharacter;
    private int _repeatCharacterScancode = -1;
    private double _repeatCharacterRemaining;
    private const double KeyRepeatDelaySeconds = 0.32;
    private const double KeyRepeatIntervalSeconds = 0.095;

    public string Text { get; private set; } = string.Empty;
    public int Caret { get; private set; }
    public int Anchor { get; private set; }
    public bool OverwriteMode { get; private set; }
    public bool ReplaceOnNextKey { get; private set; }

    /// <summary>
    /// True while any shared text input owns keyboard focus. KeybindSettings uses
    /// this state to prevent the same keystroke from also activating a menu or
    /// gameplay shortcut.
    /// </summary>
    internal static bool HasKeyboardFocus => _keyboardFocusOwner is not null;

    public bool IsKeyboardFocused => ReferenceEquals(_keyboardFocusOwner, this);

    public void Focus()
    {
        if (ReferenceEquals(_keyboardFocusOwner, this))
            return;

        // Transfer ownership cleanly when the user moves directly between fields.
        // The previous controller must not retain held-key/repeat state that could
        // resume if that field is focused again later.
        _keyboardFocusOwner?.ResetRepeatState();
        _keyboardFocusOwner = this;
        ResetRepeatState();
        KeybindSettings.NotifyTextInputFocusChanged(hasFocus: true);
    }

    public void Blur()
    {
        if (!ReferenceEquals(_keyboardFocusOwner, this))
            return;

        _keyboardFocusOwner = null;
        ResetRepeatState();
        KeybindSettings.NotifyTextInputFocusChanged(hasFocus: false);
    }

    internal static void ClearKeyboardFocus()
    {
        if (_keyboardFocusOwner is null)
            return;

        _keyboardFocusOwner.ResetRepeatState();
        _keyboardFocusOwner = null;
        KeybindSettings.NotifyTextInputFocusChanged(hasFocus: false);
    }

    public bool IsKeyPressed(Keys key) => _keyRepeatPulses.Contains(key);
    public bool IsKeyFirstPressed(Keys key) => _keyRepeatInitialPulses.Contains(key);
    public int SelectionStart => Math.Min(Caret, Anchor);
    public int SelectionEnd => Math.Max(Caret, Anchor);
    public bool HasSelection => SelectionEnd > SelectionStart;

    public void Begin(string text, bool selectAll = false)
    {
        Text = text ?? string.Empty;
        _snapshot = Text;
        Caret = Text.Length;
        Anchor = selectAll ? 0 : Caret;
        OverwriteMode = false;
        ReplaceOnNextKey = false;
        ResetRepeatState();
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>Synchronizes host-owned field state without discarding edit history
    /// when the text already matches the controller's current value.</summary>
    public void SynchronizeState(string text, int caret, int anchor, bool replaceOnNextKey = false)
    {
        text ??= string.Empty;
        if (!string.Equals(Text, text, StringComparison.Ordinal))
        {
            Text = text;
            _snapshot = text;
            _undo.Clear();
            _redo.Clear();
        }
        Caret = Math.Clamp(caret, 0, Text.Length);
        Anchor = Math.Clamp(anchor, 0, Text.Length);
        ReplaceOnNextKey = replaceOnNextKey;
    }

    /// <summary>Records a text change made by a specialized host operation
    /// (for example inserting BBCode around a selection).</summary>
    public void RecordExternalChange(string oldText, string newText, int caret, int anchor)
    {
        oldText ??= string.Empty;
        newText ??= string.Empty;
        if (!string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            PushUndo(oldText);
            _redo.Clear();
        }
        Text = newText;
        Caret = Math.Clamp(caret, 0, Text.Length);
        Anchor = Math.Clamp(anchor, 0, Text.Length);
        ReplaceOnNextKey = false;
    }

    public void ClearHistory()
    {
        _undo.Clear();
        _redo.Clear();
    }

    public void ResetKeyboardState() => ResetRepeatState();

    public void Commit()
    {
        _snapshot = Text;
        ReplaceOnNextKey = false;
        ResetRepeatState();
        _undo.Clear();
        _redo.Clear();
        Blur();
    }

    public void Cancel()
    {
        Text = _snapshot;
        Caret = Anchor = Text.Length;
        OverwriteMode = false;
        ReplaceOnNextKey = false;
        ResetRepeatState();
        _undo.Clear();
        _redo.Clear();
        Blur();
    }

    public void SetCaret(int index, bool extendSelection)
    {
        Caret = Math.Clamp(index, 0, Text.Length);
        if (!extendSelection) Anchor = Caret;
    }

    public void HandleCharacter(char character, Func<string, char, bool>? allowCharacter = null)
    {
        if (character == '\0' || char.IsControl(character)) return;

        // OS text-input events and polled key events share the same focus owner.
        // This also protects fields that receive printable characters before
        // their next HandleKeyDown update.
        Focus();

        // MonoGame normally forwards OS text-repeat events. Keep one consistent
        // repeat cadence ourselves when a single physical key is held, and ignore
        // duplicate OS repeat characters for that same held key.
        var nonModifierDown = PhysicalKeyboard.DownScancodes()
            .Where(scan => !PhysicalKeyboard.IsModifier(scan) && scan != 57)
            .ToArray();
        var sourceScan = nonModifierDown.Length == 1 ? nonModifierDown[0] : -1;
        if (sourceScan >= 0 && _repeatCharacter == character &&
            _repeatCharacterScancode == sourceScan && PhysicalKeyboard.IsDown(sourceScan))
        {
            return;
        }

        InsertText(character.ToString(), allowCharacter);
        if (sourceScan >= 0)
        {
            _repeatCharacter = character;
            _repeatCharacterScancode = sourceScan;
            _repeatCharacterRemaining = KeyRepeatDelaySeconds;
        }
        else
        {
            ClearCharacterRepeat();
        }
    }

    public bool HandleKeyDown(KeyboardState keyboard, KeyboardState previous,
        Func<string, char, bool>? allowCharacter = null, double deltaSeconds = 1.0 / 60.0,
        Func<char?>? typedCharacterProvider = null, bool processTextCharacterRepeat = true)
    {
        // A controller that is actively receiving keyboard edits owns those
        // keystrokes before any menu/gameplay keybinds are queried later in the
        // same update.
        Focus();
        UpdateKeyRepeats(keyboard, deltaSeconds);
        if (processTextCharacterRepeat)
            UpdateCharacterRepeat(deltaSeconds, allowCharacter);
        bool Pressed(Keys key) => _keyRepeatPulses.Contains(key);
        bool FirstPressed(Keys key) => _keyRepeatInitialPulses.Contains(key);
        var ctrl = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var alt = keyboard.IsKeyDown(Keys.LeftAlt) || keyboard.IsKeyDown(Keys.RightAlt);
        var start = SelectionStart;
        var end = SelectionEnd;

        if (FirstPressed(Keys.Insert) && !ctrl && !shift && !alt)
        {
            OverwriteMode = !OverwriteMode;
            ReplaceOnNextKey = false;
            return true;
        }

        if (shift && !ctrl && !alt && Pressed(Keys.Delete))
        {
            if (HasSelection)
            {
                WriteClipboard(Text[start..end]);
                ReplaceRange(start, end, string.Empty, recordUndo: true);
            }
            ReplaceOnNextKey = false;
            return true;
        }
        if (shift && !ctrl && !alt && Pressed(Keys.Insert))
        {
            InsertText(ReadClipboard(), allowCharacter);
            return true;
        }

        if (ctrl && !alt)
        {
            if (Pressed(Keys.A))
            {
                Anchor = 0;
                Caret = Text.Length;
                ReplaceOnNextKey = false;
                return true;
            }
            if (Pressed(Keys.C) || Pressed(Keys.Insert))
            {
                if (HasSelection) WriteClipboard(Text[start..end]);
                return true;
            }
            if (Pressed(Keys.X) || (shift && Pressed(Keys.Delete)))
            {
                if (HasSelection)
                {
                    WriteClipboard(Text[start..end]);
                    ReplaceRange(start, end, string.Empty, recordUndo: true);
                }
                ReplaceOnNextKey = false;
                return true;
            }
            if (Pressed(Keys.V))
            {
                InsertText(ReadClipboard(), allowCharacter);
                return true;
            }
            if (Pressed(Keys.Z) && !shift)
            {
                Undo();
                ReplaceOnNextKey = false;
                return true;
            }
            if (Pressed(Keys.Y) || (Pressed(Keys.Z) && shift))
            {
                Redo();
                ReplaceOnNextKey = false;
                return true;
            }
        }

        if (!alt && (Pressed(Keys.Left) || Pressed(Keys.Right)))
        {
            var left = Pressed(Keys.Left);
            if (!shift && HasSelection)
                Caret = left ? start : end;
            else
                Caret = ctrl ? MoveByWord(Text, Caret, left) : Math.Clamp(Caret + (left ? -1 : 1), 0, Text.Length);
            if (!shift) Anchor = Caret;
            ReplaceOnNextKey = false;
            return true;
        }
        if (Pressed(Keys.Home) || Pressed(Keys.End))
        {
            Caret = Pressed(Keys.Home) ? 0 : Text.Length;
            if (!shift) Anchor = Caret;
            ReplaceOnNextKey = false;
            return true;
        }
        if (Pressed(Keys.Back) || Pressed(Keys.Delete))
        {
            if (HasSelection)
                ReplaceRange(start, end, string.Empty, recordUndo: true);
            else if (Pressed(Keys.Back) && Caret > 0)
            {
                var from = ctrl ? MoveByWord(Text, Caret, true) : Caret - 1;
                ReplaceRange(from, Caret, string.Empty, recordUndo: true);
            }
            else if (Pressed(Keys.Delete) && Caret < Text.Length)
            {
                var to = ctrl ? MoveByWord(Text, Caret, false) : Caret + 1;
                ReplaceRange(Caret, to, string.Empty, recordUndo: true);
            }
            ReplaceOnNextKey = false;
            return true;
        }

        if (ctrl || alt)
        {
            ReplaceOnNextKey = false;
            return false;
        }
        if (typedCharacterProvider is not null && typedCharacterProvider() is { } typedCharacter)
        {
            InsertText(typedCharacter.ToString(), allowCharacter);
            return true;
        }
        return false;
    }

    private void UpdateKeyRepeats(KeyboardState keyboard, double deltaSeconds)
    {
        _keyRepeatPulses.Clear();
        _keyRepeatInitialPulses.Clear();
        deltaSeconds = Math.Clamp(deltaSeconds, 0.0, 0.25);
        var down = keyboard.GetPressedKeys().ToHashSet();

        foreach (var released in _keyRepeatHeld.Where(key => !down.Contains(key)).ToArray())
        {
            _keyRepeatHeld.Remove(released);
            _keyRepeatRemaining.Remove(released);
        }

        foreach (var key in down)
        {
            if (_keyRepeatHeld.Add(key))
            {
                _keyRepeatRemaining[key] = KeyRepeatDelaySeconds;
                _keyRepeatPulses.Add(key);
                _keyRepeatInitialPulses.Add(key);
                continue;
            }

            var remaining = _keyRepeatRemaining.TryGetValue(key, out var stored)
                ? stored - deltaSeconds
                : KeyRepeatDelaySeconds - deltaSeconds;
            if (remaining <= 0.0)
            {
                _keyRepeatPulses.Add(key);
                remaining += KeyRepeatIntervalSeconds;
                if (remaining <= 0.0)
                    remaining = KeyRepeatIntervalSeconds;
            }
            _keyRepeatRemaining[key] = remaining;
        }
    }

    private void UpdateCharacterRepeat(double deltaSeconds, Func<string, char, bool>? allowCharacter)
    {
        if (_repeatCharacter is not { } character || _repeatCharacterScancode < 0)
            return;
        var downScancodes = PhysicalKeyboard.DownScancodes();
        var nonModifierDown = downScancodes
            .Where(scan => !PhysicalKeyboard.IsModifier(scan) && scan != 57)
            .ToArray();
        var shortcutModifierDown = downScancodes.Any(scan => scan is 224 or 226 or 227 or 228 or 230 or 231);
        if (!PhysicalKeyboard.IsDown(_repeatCharacterScancode) || shortcutModifierDown ||
            nonModifierDown.Length != 1 || nonModifierDown[0] != _repeatCharacterScancode)
        {
            ClearCharacterRepeat();
            return;
        }

        _repeatCharacterRemaining -= Math.Clamp(deltaSeconds, 0.0, 0.25);
        if (_repeatCharacterRemaining <= 0.0)
        {
            InsertText(character.ToString(), allowCharacter);
            _repeatCharacterRemaining += KeyRepeatIntervalSeconds;
            if (_repeatCharacterRemaining <= 0.0)
                _repeatCharacterRemaining = KeyRepeatIntervalSeconds;
        }
    }

    private void ClearCharacterRepeat()
    {
        _repeatCharacter = null;
        _repeatCharacterScancode = -1;
        _repeatCharacterRemaining = 0.0;
    }

    private void ResetRepeatState()
    {
        _keyRepeatRemaining.Clear();
        _keyRepeatHeld.Clear();
        _keyRepeatPulses.Clear();
        _keyRepeatInitialPulses.Clear();
        ClearCharacterRepeat();
    }

    private void InsertText(string inserted, Func<string, char, bool>? allowCharacter)
    {
        if (string.IsNullOrEmpty(inserted)) return;
        var original = Text;
        var start = SelectionStart;
        var end = SelectionEnd;
        var hadSelection = end > start;
        var replacingExistingText = hadSelection || ReplaceOnNextKey;
        if (ReplaceOnNextKey && !hadSelection)
        {
            start = 0;
            end = Text.Length;
            hadSelection = end > start;
        }
        var acceptedAny = false;
        foreach (var character in inserted)
        {
            if (char.IsControl(character)) continue;
            var candidateBase = hadSelection ? Text.Remove(start, end - start) : Text;
            if (!(allowCharacter?.Invoke(candidateBase, character) ?? true)) continue;
            if (hadSelection)
            {
                Text = Text.Remove(start, end - start);
                Caret = Anchor = start;
                end = start;
                hadSelection = false;
            }
            if (OverwriteMode && !replacingExistingText && Caret < Text.Length)
                Text = Text.Remove(Caret, 1);
            Text = Text.Insert(Caret, character.ToString());
            Caret++;
            Anchor = Caret;
            acceptedAny = true;
        }
        ReplaceOnNextKey = false;
        if (acceptedAny && !string.Equals(original, Text, StringComparison.Ordinal))
        {
            PushUndo(original);
            _redo.Clear();
        }
    }

    private void PushUndo(string text)
    {
        _undo.Push(text);
        if (_undo.Count <= 100) return;
        var recent = _undo.Take(100).Reverse().ToArray();
        _undo.Clear();
        foreach (var entry in recent) _undo.Push(entry);
    }

    private void ReplaceRange(int start, int end, string replacement, bool recordUndo)
    {
        start = Math.Clamp(start, 0, Text.Length);
        end = Math.Clamp(end, start, Text.Length);
        var old = Text;
        var next = Text.Remove(start, end - start).Insert(start, replacement);
        if (string.Equals(old, next, StringComparison.Ordinal)) return;
        if (recordUndo)
        {
            PushUndo(old);
            _redo.Clear();
        }
        Text = next;
        Caret = Anchor = start + replacement.Length;
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(Text);
        Text = _undo.Pop();
        Caret = Anchor = Text.Length;
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(Text);
        Text = _redo.Pop();
        Caret = Anchor = Text.Length;
    }

    private static int MoveByWord(string text, int caret, bool backwards)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';
        if (backwards)
        {
            while (caret > 0 && char.IsWhiteSpace(text[caret - 1])) caret--;
            if (caret > 0 && Word(text[caret - 1]))
                while (caret > 0 && Word(text[caret - 1])) caret--;
            else if (caret > 0) caret--;
        }
        else
        {
            while (caret < text.Length && char.IsWhiteSpace(text[caret])) caret++;
            if (caret < text.Length && Word(text[caret]))
                while (caret < text.Length && Word(text[caret])) caret++;
            else if (caret < text.Length) caret++;
        }
        return caret;
    }

    private static string ReadClipboard()
    {
        try { return System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : string.Empty; }
        catch { return string.Empty; }
    }

    private static void WriteClipboard(string text)
    {
        try { if (!string.IsNullOrEmpty(text)) System.Windows.Forms.Clipboard.SetText(text); }
        catch { }
    }
}
