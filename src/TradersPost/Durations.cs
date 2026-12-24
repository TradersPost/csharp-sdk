#nullable enable

using System;

namespace TradersPost;

/// <summary>Keeps a caller's duration within what a timer takes: a longer one throws, or overflows into no wait at all.</summary>
internal static class Durations
{
    /// <summary>The longest wait of a timer here, about 24 days.</summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(int.MaxValue);

    internal static TimeSpan Bounded(TimeSpan value) => value > Longest ? Longest : value;
}
