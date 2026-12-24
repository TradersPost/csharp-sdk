#nullable enable

using System;
using System.Runtime.CompilerServices;

namespace TradersPost;

/// <summary>Checks the delegates a caller gives the SDK that answer nothing.</summary>
internal static class Callbacks
{
    /// <summary>The callback, refused when it is (or holds) an <c>async void</c> one: the SDK cannot await it, and what it throws later ends the process.</summary>
    internal static T? Synchronous<T>(T? callback, string name)
        where T : Delegate
    {
        foreach (var one in callback?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            if (one.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            {
                throw new ArgumentException(name + " takes a synchronous callback, not an async one: the SDK cannot await it, and an exception in it would end the process.", name);
            }
        }

        return callback;
    }
}
