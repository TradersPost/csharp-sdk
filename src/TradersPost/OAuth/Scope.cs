#nullable enable

using System;
using System.Collections.Generic;

namespace TradersPost.OAuth;

/// <summary>A permission an OAuth app asks for and a token carries. A token acts for one account and only within its scopes. An unknown value is kept as it came, so a scope the API adds later still round-trips.</summary>
public readonly struct Scope : IEquatable<Scope>
{
    /// <summary>Reads the account and its connections.</summary>
    public static readonly Scope ReadAccount = new Scope("read:account");

    /// <summary>Reads orders, positions, trades and signals.</summary>
    public static readonly Scope ReadTrading = new Scope("read:trading");

    /// <summary>Changes the configuration: strategies, subscriptions and connections.</summary>
    public static readonly Scope WriteConfig = new Scope("write:config");

    /// <summary>Trades with paper money.</summary>
    public static readonly Scope WriteTradingPaper = new Scope("write:trading:paper");

    /// <summary>Trades with real money: an app asks for it on purpose, it is not one of the <see cref="Defaults"/>.</summary>
    public static readonly Scope WriteTradingLive = new Scope("write:trading:live");

    /// <summary>Streams market data.</summary>
    public static readonly Scope StreamMarket = new Scope("stream:market");

    /// <summary>Streams the events of orders and positions.</summary>
    public static readonly Scope StreamTrading = new Scope("stream:trading");

    /// <summary>The scopes to ask for when the app has no reason to ask for more: everything except trading with real money, which an app asks for on purpose with <see cref="WriteTradingLive"/>.</summary>
    public static IReadOnlyList<Scope> Defaults { get; } = new[] { ReadAccount, ReadTrading, WriteConfig, WriteTradingPaper, StreamMarket, StreamTrading };

    private readonly string? value;

    /// <summary>A scope by its name, such as <c>read:account</c>.</summary>
    /// <param name="value">The name of the scope.</param>
    public Scope(string value)
    {
        this.value = value ?? throw new TradersPostInvalidArgumentException("The name of a scope is required.", nameof(value));
    }

    /// <summary>The name of the scope as the API writes it.</summary>
    public string Value => this.value ?? string.Empty;

    /// <summary>Compares two scopes by name.</summary>
    /// <param name="left">A scope.</param>
    /// <param name="right">Another scope.</param>
    /// <returns>Whether they are the same scope.</returns>
    public static bool operator ==(Scope left, Scope right) => left.Equals(right);

    /// <summary>Compares two scopes by name.</summary>
    /// <param name="left">A scope.</param>
    /// <param name="right">Another scope.</param>
    /// <returns>Whether they are different scopes.</returns>
    public static bool operator !=(Scope left, Scope right) => !left.Equals(right);

    /// <inheritdoc />
    public bool Equals(Scope other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Scope other && this.Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(this.Value);

    /// <inheritdoc />
    public override string ToString() => this.Value;

    internal static string Join(IEnumerable<Scope> scopes)
    {
        var names = new List<string>();

        foreach (var scope in scopes)
        {
            names.Add(scope.Value);
        }

        return string.Join(" ", names);
    }

    internal static IReadOnlyList<Scope> Split(string? list)
    {
        var scopes = new List<Scope>();

        foreach (var name in (list ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            scopes.Add(new Scope(name));
        }

        return scopes;
    }
}
