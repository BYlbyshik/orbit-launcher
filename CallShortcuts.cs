using System;

namespace Orbit;

readonly record struct CallShortcut
{
    internal const int Control = 0x100;
    internal const int Alt = 0x200;
    internal const int Shift = 0x400;
    const int ModifierMask = Control | Alt | Shift;

    readonly int value;

    CallShortcut(int value) => this.value = value;

    internal int Key => value & 0xFF;
    internal int Modifiers => value & ModifierMask;

    internal static CallShortcut Parse(int value)
    {
        if (value < 0 || (value & ~(0xFF | ModifierMask)) != 0) return default;
        int key = value & 0xFF;
        int modifiers = value & ModifierMask;
        bool supported = key == 0x20 || key is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x60 and <= 0x69
            or >= 0x70 and <= 0x87;
        return supported && !(key == 0x73 && (modifiers & Alt) != 0) ? new(value) : default;
    }

    internal bool Accepts(int modifiers) =>
        Modifiers == 0 ? (modifiers & (Control | Alt)) == 0 : Modifiers == modifiers;
}

sealed class CallShortcutInput
{
    CallShortcut talk, mute;
    bool paused;
    bool talkArmed, muteArmed;
    bool talking, mutePressed;

    internal bool Active => !paused && (talk.Key != 0 || mute.Key != 0);

    internal bool Configure(CallShortcut nextTalk, CallShortcut nextMute, bool suspend, Func<int, bool> isDown)
    {
        if (nextTalk == nextMute) nextMute = default;
        if (talk == nextTalk && mute == nextMute && paused == suspend) return false;
        talk = nextTalk;
        mute = nextMute;
        paused = suspend;
        talkArmed = talk.Key == 0 || !isDown(talk.Key);
        muteArmed = mute.Key == 0 || !isDown(mute.Key);
        bool released = talking;
        talking = mutePressed = false;
        return released;
    }

    internal (bool Changed, bool Talking, bool ToggleMute) Read(Func<int, bool> isDown)
    {
        if (!Active) return default;
        int modifiers = (isDown(0x11) ? CallShortcut.Control : 0) |
            (isDown(0x12) ? CallShortcut.Alt : 0) | (isDown(0x10) ? CallShortcut.Shift : 0);
        bool reserved = isDown(0x5B) || isDown(0x5C);
        bool talkDown = talk.Key != 0 && isDown(talk.Key);
        bool muteDown = mute.Key != 0 && isDown(mute.Key);
        bool talkMatches = !reserved && talk.Accepts(modifiers);
        bool muteMatches = !reserved && mute.Accepts(modifiers);
        if (!talkDown) talkArmed = true;
        else if (!talkMatches) talkArmed = false;
        if (!muteDown) muteArmed = true;
        else if (!muteMatches) muteArmed = false;
        bool nextTalk = talkArmed && talkDown && talkMatches;
        bool nextMute = muteArmed && muteDown && muteMatches;
        if (talk.Key == mute.Key && nextTalk && nextMute)
        {
            if (mute.Modifiers != 0) nextTalk = talkArmed = false;
            else nextMute = muteArmed = false;
        }
        bool toggle = nextMute && !mutePressed;
        bool changed = nextTalk != talking || toggle;
        talking = nextTalk;
        // A held physical key can toggle only once, even if a modifier is released and pressed again.
        mutePressed = nextMute || mutePressed && muteDown;
        return (changed, talking, toggle);
    }
}
