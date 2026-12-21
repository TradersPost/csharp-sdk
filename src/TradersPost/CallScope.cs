#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace TradersPost;

/// <summary>
/// Hands the per-call options of a facade method to the transport that sends the request, without a parameter on the generated classes: the method makes the call inside
/// the scope, the transport reads it before its first await, and the scope is gone when the method has started the call.
/// </summary>
internal static class CallScope
{
    private static readonly AsyncLocal<TradersPostRequestOptions?> Options = new AsyncLocal<TradersPostRequestOptions?>();

    internal static TradersPostRequestOptions? Current => Options.Value;

    internal static Task<T> Run<T>(TradersPostRequestOptions? options, Func<Task<T>> start)
    {
        var previous = Options.Value;
        Options.Value = options;

        try
        {
            return start();
        }
        finally
        {
            Options.Value = previous;
        }
    }
}
