using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    readonly List<Button> replyKeys = new();
    int replyIndex = 11;
    bool replyLatin;
    int savedKey = 11;
    bool savedLatin;
    bool ReplyKeyboardOpen => ThreadKeyboard.Visibility == Visibility.Visible;

    static void EditGameText(TextBox field, int key, bool latin)
    {
        if (key == 46)
        {
            if (field.SelectionLength == 0 && field.CaretIndex > 0)
            {
                int end = field.CaretIndex;
                int first = StringInfo.ParseCombiningCharacters(field.Text[..end])[^1];
                field.Select(first, end - first);
            }
            int position = field.SelectionStart;
            field.SelectedText = "";
            field.Select(position, 0);
            return;
        }
        if (field.Text.Length - field.SelectionLength >= field.MaxLength) return;
        int at = field.SelectionStart;
        field.SelectedText = key == 45 ? " " : (latin ? QuickLatin : QuickRussian)[key].ToString();
        field.Select(at + 1, 0);
    }

    void ToggleReplyKeyboard(object sender, RoutedEventArgs e) => ShowReplyKeyboard(!ReplyKeyboardOpen);

    void ShowReplyKeyboard(bool show, bool focus = true)
    {
        bool filter = threadId is null;
        if (show && (!chatPanelOpen || !filter && ThreadInput.IsReadOnly)) return;
        if (filter && ReplyKeyboardOpen != show)
        {
            // Searching for a name should not move the cursor or change the language
            // of the keyboard that the player was using for a reply.
            (savedKey, replyIndex) = (replyIndex, savedKey);
            (savedLatin, replyLatin) = (replyLatin, savedLatin);
            ChatsFooter.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }
        ThreadKeyboard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        QuickHighlight(filter ? ChatSearchType : ReplyType, show);
        if (show && replyKeys.Count == 0)
        {
            for (int i = 0; i < 48; i++)
            {
                int key = i;
                var button = QuickControl("", () => TypeReplyKey(key));
                button.GotKeyboardFocus += (_, _) => replyIndex = key;
                button.Padding = new Thickness(0);
                button.FontSize = i < 44 ? 14 : 12;
                button.Margin = new Thickness(1.5);
                button.Height = i < 44 ? 29 : 32;
                (i < 44 ? ReplyLetters : ReplySpecials).Children.Add(button);
                replyKeys.Add(button);
            }
            replyKeys[45].Content = "Пробел";
            replyKeys[46].Content = "Стереть";
            replyKeys[47].Content = "Готово";
            QuickHighlight(replyKeys[47], true);
        }
        if (show) PaintReplyKeys();
        if (!filter) UpdateThreadActions();
        if (!focus) return;
        if (show) replyKeys[replyIndex].Focus();
        else if (filter)
        {
            if (SelectedChat == null) ConsoleChatSearch.Focus();
            else FocusChatList();
        }
        else if (SendThreadReply.IsEnabled) SendThreadReply.Focus();
        else ThreadInput.Focus();
    }

    void PaintReplyKeys()
    {
        string keys = replyLatin ? QuickLatin : QuickRussian;
        for (int i = 0; i < keys.Length; i++) replyKeys[i].Content = char.ToUpperInvariant(keys[i]).ToString();
        replyKeys[44].Content = replyLatin ? "Русский" : "English";
    }

    void TypeReplyKey(int key)
    {
        var target = threadId is null ? ConsoleChatSearch : ThreadInput;
        if (!ReplyKeyboardOpen || target.IsReadOnly) return;
        switch (key)
        {
            case 44: replyLatin = !replyLatin; PaintReplyKeys(); break;
            case 47: ShowReplyKeyboard(false); break;
            default:
                EditGameText(target, key, replyLatin);
                target.ScrollToEnd();
                break;
        }
    }

    bool HandleReplyPad(int pressed, ushort buttons)
    {
        if (!IsChatPanelActive) return false;
        if ((pressed & 0x8000) != 0)
        {
            ShowReplyKeyboard(!ReplyKeyboardOpen);
            return true;
        }
        if (!ReplyKeyboardOpen)
        {
            if (threadId is null)
            {
                if ((pressed & 0x1000) == 0 || !ConsoleChatSearch.IsKeyboardFocusWithin) return false;
                ShowReplyKeyboard(true);
                return true;
            }
            if ((pressed & 0x300) != 0)
            {
                if ((pressed & 0x100) != 0) ThreadScroll.PageUp(); else ThreadScroll.PageDown();
                return true;
            }
            // A short field can sit entirely left of the attachment actions,
            // so spatial focus search alone can jump past the tray.
            if ((buttons & 0xf) == 1 && ThreadInput.IsKeyboardFocusWithin && ThreadRemoveAttachment.IsVisible)
            {
                if (DirectionReady(pressed))
                {
                    if (ThreadAttachmentMode.IsVisible && ThreadAttachmentMode.IsEnabled) ThreadAttachmentMode.Focus();
                    else if (ThreadAttachmentRetry.IsVisible && ThreadAttachmentRetry.IsEnabled) ThreadAttachmentRetry.Focus();
                    else ThreadRemoveAttachment.Focus();
                }
                return true;
            }
            if ((buttons & 0xf) == 2 && ThreadAttachmentTray.IsKeyboardFocusWithin)
            {
                if (DirectionReady(pressed)) ThreadInput.Focus();
                return true;
            }
            if ((pressed & 0x1000) == 0 || !ThreadInput.IsKeyboardFocusWithin) return false;
            ShowReplyKeyboard(true);
            return true;
        }

        if ((pressed & 0x300) != 0) TypeReplyKey(44);
        else if ((pressed & 0x4000) != 0) TypeReplyKey(46);
        else if ((pressed & 0x1000) != 0) TypeReplyKey(replyIndex);
        else
        {
            int direction = buttons & 0xf;
            long now = Environment.TickCount64;
            if (direction != 0 && ((pressed & 0xf) != 0 || now >= nextDirection))
            {
                nextDirection = now + ((pressed & 0xf) == 0 ? 125 : 350);
                replyIndex = GameKeyNeighbor(replyIndex, direction);
                replyKeys[replyIndex].Focus();
            }
        }
        return true;
    }
}
