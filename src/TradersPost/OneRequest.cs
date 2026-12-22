#nullable enable

using System;
using System.Net.Http;

namespace TradersPost.Client;

/// <summary>Keeps one call one request.</summary>
internal partial class ApiClient
{
    // .NET sends a request that has no content again by itself when a reused connection dies before the answer (a cancel, a close), and the
    // SDK never repeats a write: an empty content, which the wire reads the same, stops it.
    partial void InterceptRequest(HttpRequestMessage req)
    {
        if (req.Method != HttpMethod.Get && req.Method != HttpMethod.Head && req.Method != HttpMethod.Options)
        {
            req.Content ??= new ByteArrayContent(Array.Empty<byte>());
        }
    }
}
