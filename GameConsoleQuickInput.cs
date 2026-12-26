using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    const string QuickRussian = "1234567890-" + "йцукенгшщзх" + "фывапролджэ" + "ячсмитьбюёъ";
    const string QuickLatin = "1234567890-" + "qwertyuiop+" + "asdfghjkl:." + "zxcvbnm_&'/";
    readonly List<Button> quickKeys = new();
    int quickKeyIndex = 11;
    bool quickLatin;

    void ToggleQuickKeys(object sender, RoutedEventArgs e) => SetQuickKeys(!quickEditing);

    void SetQuickKeys(bool show)
    {
        if (!QuickOpen) return;
        quickEditing = show;
        QuickKeyboard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        QuickHighlight(QuickType, show);
        SyncQuickWidgets();
        FitQuick();
        if (show)
        {
            if (quickKeys.Count == 0) BuildQuickKeys();
            FocusQuickKey();
        }
        else FocusQuickResult();
    }

    void BuildQuickKeys()
    {
        for (int i = 0; i < 48; i++)
        {
            int key = i;
            var button = QuickControl("", () => TypeQuickKey(key));
            button.GotKeyboardFocus += (_, _) => quickKeyIndex = key;
            button.Padding = new Thickness(0);
            button.FontSize = i < 44 ? 17 : 14;
            button.Margin = new Thickness(3);
            if (i < 44) QuickLetters.Children.Add(button);
            else
            {
                Grid.SetColumn(button, i - 44);
                QuickSpecials.Children.Add(button);
            }
            quickKeys.Add(button);
        }
        quickKeys[45].Content = "Пробел";
        quickKeys[46].Content = "Стереть";
        quickKeys[47].Content = "Готово";
        QuickHighlight(quickKeys[47], true);
        PaintQuickKeys();
    }

    void PaintQuickKeys()
    {
        string keys = quickLatin ? QuickLatin : QuickRussian;
        for (int i = 0; i < keys.Length; i++) quickKeys[i].Content = char.ToUpperInvariant(keys[i]).ToString();
        quickKeys[44].Content = quickLatin ? "Русский" : "English";
    }

    void FocusQuickKey()
    {
        if (quickEditing && IsConsoleForeground) quickKeys[quickKeyIndex].Focus();
    }

    void TypeQuickKey(int key)
    {
        if (!quickEditing) return;
        switch (key)
        {
            case 44: quickLatin = !quickLatin; PaintQuickKeys(); break;
            case 47: SetQuickKeys(false); break;
            default: EditGameText(QuickSearch, key, quickLatin); break;
        }
    }

    bool QuickBackAction()
    {
        if (!QuickOpen) return false;
        if (quickEditing) SetQuickKeys(false);
        else CloseQuick();
        return true;
    }

    static int GameKeyNeighbor(int i, int direction)
    {
        if (direction is 4 or 8)
        {
            int size = i < 44 ? 11 : 4;
            int first = i < 44 ? i / 11 * 11 : 44;
            i = first + (i - first + (direction == 4 ? -1 : 1) + size) % size;
        }
        else if (direction == 1)
            i = i >= 44 ? new[] { 33, 37, 40, 43 }[i - 44] : i < 11 ? i + 33 : i - 11;
        else if (direction == 2)
            i = i >= 44 ? new[] { 0, 4, 7, 10 }[i - 44] :
                i < 33 ? i + 11 : i < 35 ? 44 : i < 40 ? 45 : i < 42 ? 46 : 47;
        return i;
    }

    void NavigateQuickKeys(int direction)
    {
        quickKeyIndex = GameKeyNeighbor(quickKeyIndex, direction);
        FocusQuickKey();
    }

    bool NavigateQuick(int direction)
    {
        if (quickEditing) { NavigateQuickKeys(direction); return true; }
        if (MoveQuickShelf(direction)) return true;
        if (!QuickGrid.IsKeyboardFocusWithin)
        {
            if (direction != 2 || quickCards.Count == 0) return false;
            FocusQuickResult();
            return true;
        }
        if (quickQuery != null) return true;
        int next = quickIndex + (direction switch { 1 => -QuickGrid.Columns, 2 => QuickGrid.Columns, 4 => -1, 8 => 1, _ => 0 });
        if (next < 0 && direction == 1) { ((Button)QuickTabs.Children[quickTab]).Focus(); return true; }
        next = Math.Clamp(next, 0, Math.Max(0, quickMatches.Length - 1));
        quickIndex = next;
        if (quickIndex / quickCapacity != quickPage) DrawQuickPage(true);
        else FocusQuickResult();
        return true;
    }

    bool HandleQuickKeyboard(KeyEventArgs e)
    {
        if (!QuickOpen) return false;
        if (e.Key == Key.Escape) { if (!e.IsRepeat) QuickBackAction(); return true; }
        if (e.Key == Key.I && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!e.IsRepeat && !quickEditing) ToggleQuickWidgets(this, e);
            return true;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            QuickSearch.Focus();
            QuickSearch.SelectAll();
            return true;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return false;
        if (e.Key == Key.PageDown || e.Key == Key.PageUp)
        {
            MoveQuickPage(e.Key == Key.PageDown ? 1 : -1);
            return true;
        }
        if (e.Key == Key.Enter && QuickSearch.IsKeyboardFocused)
        {
            if (!e.IsRepeat)
            {
                if (quickEditing) SetQuickKeys(false);
                else FocusQuickResult();
            }
            return true;
        }
        if (e.Key == Key.Insert && QuickGrid.IsKeyboardFocusWithin && quickQuery is null &&
            quickIndex < quickMatches.Length)
        {
            if (!e.IsRepeat) PinQuick(quickMatches[quickIndex]);
            return true;
        }
        if (QuickSearch.IsKeyboardFocused && e.Key is Key.Left or Key.Right) return false;
        int direction = e.Key switch { Key.Up => 1, Key.Down => 2, Key.Left => 4, Key.Right => 8, _ => 0 };
        return direction != 0 && NavigateQuick(direction);
    }

    void HandleQuickPad(int pressed, ushort buttons)
    {
        if ((pressed & 0x8000) != 0) { SetQuickKeys(!quickEditing); return; }
        if ((pressed & 0x300) != 0)
        {
            if (quickEditing) TypeQuickKey(44);
            else SelectQuickTab(quickTab + ((pressed & 0x100) != 0 ? -1 : 1));
            return;
        }
        if ((pressed & 0x4000) != 0)
        {
            if (quickEditing) TypeQuickKey(46);
            else if (quickQuery is null && quickIndex < quickMatches.Length) PinQuick(quickMatches[quickIndex]);
            return;
        }
        if ((pressed & 0x10) != 0)
        {
            if (quickEditing) TypeQuickKey(45);
            else ToggleQuickWidgets(this, new RoutedEventArgs());
            return;
        }
        int page = pressed & (GameController.LT | GameController.RT);
        if (!quickEditing && page != 0)
        {
            if (page == GameController.LT) MoveQuickPage(-1);
            if (page == GameController.RT) MoveQuickPage(1);
            return;
        }
        if ((pressed & 0x1000) != 0)
        {
            if (quickEditing) TypeQuickKey(quickKeyIndex);
            else if (QuickVolumeFocused) AuraMute.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (Keyboard.FocusedElement is ButtonBase { IsEnabled: true } button && QuickLayer.IsKeyboardFocusWithin)
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else SetQuickKeys(true);
            return;
        }
        int direction = buttons & 15;
        if (direction is not (1 or 2 or 4 or 8)) return;
        long now = Environment.TickCount64;
        if ((pressed & 15) == 0 && now < nextDirection) return;
        nextDirection = now + ((pressed & 15) == 0 ? 120 : 340);
        if (QuickVolumeFocused && AdjustMusicOnController(AuraVolume, direction)) return;
        if (!NavigateQuick(direction) && Keyboard.FocusedElement is UIElement focused)
            focused.MoveFocus(new TraversalRequest(direction switch
            {
                1 => FocusNavigationDirection.Up, 2 => FocusNavigationDirection.Down,
                4 => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right
            }));
    }
}
