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
        [FieldOffset(14)] public char Character;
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
