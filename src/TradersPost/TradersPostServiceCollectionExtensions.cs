#nullable enable

using System;
using TradersPost;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the TradersPost client with dependency injection.</summary>
public static class TradersPostServiceCollectionExtensions
{
    /// <summary>
    /// Registers one <see cref="ITradersPostClient"/> for the whole application (the client is safe to share and is disposed with the container).
    /// <paramref name="configure"/> sets the options; the token is read from <c>TRADERSPOST_TOKEN</c> when it does not.
    /// </summary>
    public static IServiceCollection AddTradersPost(this IServiceCollection services, Action<TradersPostClientOptions>? configure = null)
    {
        Callbacks.Synchronous(configure, nameof(configure));

        return AddTradersPost(services, configure == null ? null : (_, options) => configure(options));
    }

    /// <summary>
    /// Registers one <see cref="ITradersPostClient"/> for the whole application, with the options set by <paramref name="configure"/> from the services:
    /// <c>(services, options) =&gt; options.HttpClient = services.GetRequiredService&lt;IHttpClientFactory&gt;().CreateClient("traderspost")</c> (register that client with a primary handler
    /// whose <c>AllowAutoRedirect</c> is false).
    /// </summary>
    public static IServiceCollection AddTradersPost(this IServiceCollection services, Action<IServiceProvider, TradersPostClientOptions>? configure)
    {
        if (services == null)
        {
            throw new TradersPostInvalidArgumentException("The service collection is required.", nameof(services));
        }

        Callbacks.Synchronous(configure, nameof(configure));

        return services.AddSingleton<ITradersPostClient>(provider =>
        {
            var options = new TradersPostClientOptions();
            configure?.Invoke(provider, options);

            return new TradersPostClient(options);
        });
    }
}
