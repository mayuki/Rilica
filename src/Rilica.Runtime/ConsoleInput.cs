using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>What waits in a console of Windows to be read, which is every key that went down or up, and what the mouse did.</summary>
internal static class ConsoleInput
{
    /// <summary><c>INPUT_RECORD</c> with what it has of a key (<c>KEY_EVENT_RECORD</c>).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    public struct Event
    {
        public const ushort Key = 1;

        [FieldOffset(0)] public ushort Kind;
        [FieldOffset(4)] public int IsDown;
        [FieldOffset(8)] public ushort Count;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(14)] public char Character;
        [FieldOffset(16)] public uint State;
    }

    /// <summary>What a key types: nothing by most that is told of keys.</summary>
    /// <param name="count">How often: a key that is held down may be told of once for several times.</param>
    public static char? CharacterOf(in Event one, out int count)
    {
        const int Back = 8, Menu = 0x12, Space = 0x20, Two = 0x32;
        const uint Alt = 3, Control = 0xc;
        count = Math.Max((int)one.Count, 1);
        bool isDown = one.IsDown != 0, hasControl = (one.State & Control) != 0;
        return one switch
        {
            { Kind: not Event.Key } => null,

            // (a character that no key has is told of as if somebody had typed its number: it is there once Alt goes up)
            { Character: not '\0' } when !isDown => one.VirtualKey == Menu ? one.Character : null,
            _ when !isDown => null,

            // (a console has these two the other way round than a terminal, unless it was told to be one)
            { VirtualKey: Back, Character: '\b' } when !hasControl => '\u007f',
            { VirtualKey: Back, Character: '\u007f' } when hasControl => '\b',
            { Character: not '\0' } => one.Character,

            // (Ctrl+Space and Ctrl+2, which type a character that is none to a console)
            { VirtualKey: Space or Two } when hasControl && (one.State & Alt) == 0 => '\0',
            _ => null,
        };
    }

    /// <summary>
    /// Whether a read would give something at once. A console gives nothing of a line until Enter has ended it, unless it
    /// was told to give each character.
    /// </summary>
    public static bool IsEnough(ReadOnlySpan<Event> events, bool givesLines)
    {
        foreach (ref readonly var one in events)
        {
            if (one is { Kind: Event.Key, IsDown: not 0 } && (givesLines ? one.Character == '\r' : one.Character != '\0'))
            {
                return true;
            }
        }

        return false;
    }
}
