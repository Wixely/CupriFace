using CupriFace.Interaction;

namespace CupriFace;

public sealed partial class CupriDocument
{
    /// <summary>
    /// Whether plain arrows may leave single-line text and password fields.
    /// <see cref="TextInputNavigationMode.Edit"/> by default. TV and controller-oriented apps can
    /// select <see cref="TextInputNavigationMode.NavigateAtBoundary"/> to leave with Up/Down, or
    /// with Left/Right at the start/end of the text when no selection remains.
    ///
    /// <para>Keyboard moves respect <see cref="KeyboardNavigation"/> and
    /// <see cref="ArrowKeyNavigation"/>; controller keys use spatial navigation. Up/Down falls back
    /// to the previous/next control if no spatial target exists. This fallback follows Tab order
    /// and wraps within the current focus scope. Left/Right does not wrap.</para>
    ///
    /// <para>Modified arrows, numeric and multiline fields, active suggestions and the key that
    /// commits an IME composition stay with the editor. Registered shortcuts take precedence.</para>
    /// </summary>
    public TextInputNavigationMode TextInputNavigation { get; set; } = TextInputNavigationMode.Edit;

    private bool TryNavigateTextInput(EditKey key, KeyMods mods, out bool handled)
    {
        handled = false;
        if (TextInputNavigation != TextInputNavigationMode.NavigateAtBoundary || _focusKey is null
            || _focusMultiline || _focusNumeric || mods != KeyMods.None
            || key is not (EditKey.Left or EditKey.Right or EditKey.Up or EditKey.Down)
            || FocusedListbox() is { Count: > 0 }) return false;

        var value = FocusedValue();
        var caret = Math.Clamp(_caret, 0, value.Length);
        var anchor = Math.Clamp(_selAnchor, 0, value.Length);
        var direction = key switch
        {
            EditKey.Up => NavigationDirection.Up,
            EditKey.Down => NavigationDirection.Down,
            EditKey.Left when caret == 0 && anchor == 0 => NavigationDirection.Left,
            EditKey.Right when caret == value.Length && anchor == value.Length => NavigationDirection.Right,
            _ => (NavigationDirection?)null,
        };
        if (direction is not { } target) return false;

        if (!FromPad && KeyboardNavigation != InputRoute.Navigate)
        {
            Note(InputAction.Swallowed);
            handled = KeyboardNavigation == InputRoute.Consume;
            return true;
        }
        if (!FromPad && ArrowKeyNavigation == NavigationMode.Disabled)
        {
            Note(InputAction.Swallowed);
            return true;
        }

        var step = key is EditKey.Up or EditKey.Left ? -1 : 1;
        // A newly opened scope starts at index zero; an explicitly focused editor may be elsewhere.
        EnsureLaidOut();
        if (FocusedNode()?.Element is { } field && FocusableIndexOf(field) is var index && index >= 0)
            _kbIndex = index;

        if (!FromPad && ArrowKeyNavigation == NavigationMode.Sequential)
        {
            if (key is EditKey.Left or EditKey.Right
                && (_kbIndex + step < 0 || _kbIndex + step >= Focusables().Count)) return true;
            handled = MoveFocus(step);
        }
        else
        {
            // A wide field's off-centre action can lie outside the spatial direction cone.
            handled = MoveFocusCore(target);
            if (handled) return true;
            if (key is EditKey.Up or EditKey.Down) handled = MoveFocus(step);
        }
        if (handled) Note(InputAction.Navigate, CurrentFocusNode() is { } node ? ControlName(node) : null);
        return true;
    }
}
