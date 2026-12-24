using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using TradersPost.Model;
using Xunit;

namespace TradersPost.Contract.Tests;

// A model returned from ASP.NET Core is written by System.Text.Json; the SDK reads and writes it with Newtonsoft. The two must agree.
public class ModelJsonTests
{
    private const string OrderJson = """{"id":"ord_1","connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","symbol":"AAPL","asset_class":"us_equity","side":"buy","instruction":"buy","type":"limit","status":"brand_new_status","quantity":"10","filled_quantity":"0","limit_price":"190.45","time_in_force":"day","created_at":"2026-01-02T15:04:05Z"}""";

    private static readonly JsonSerializerOptions[] Options =
    {
        new JsonSerializerOptions(),
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, WriteIndented = true },
    };

    private static readonly Newtonsoft.Json.JsonSerializerSettings Legacy = new Newtonsoft.Json.JsonSerializerSettings
    {
        ConstructorHandling = Newtonsoft.Json.ConstructorHandling.AllowNonPublicDefaultConstructor,
    };

    [Fact]
    public void AModelIsWrittenWithTheSameNamesAndValuesByBothSerializersWhateverTheOptions()
    {
        var order = Newtonsoft.Json.JsonConvert.DeserializeObject<Order>(OrderJson, Legacy)!;
        var expected = JToken.Parse(order.ToJson());

        Assert.Equal("brand_new_status", order.Status.Value);
        Assert.Equal("ord_1", (string?)expected["id"]);

        foreach (var options in Options)
        {
            var written = JToken.Parse(JsonSerializer.Serialize(order, options));

            Assert.True(JToken.DeepEquals(expected, written), "System.Text.Json wrote\n" + written + "\nbut Newtonsoft wrote\n" + expected);
        }
    }

    [Fact]
    public void AModelIsReadWithTheSameValuesByBothSerializersAndAnOpenEnumKeepsAValueItDoesNotKnow()
    {
        var viaNewtonsoft = Newtonsoft.Json.JsonConvert.DeserializeObject<Order>(OrderJson, Legacy)!;

        foreach (var options in Options)
        {
            var viaSystem = JsonSerializer.Deserialize<Order>(OrderJson, options)!;

            Assert.Equal(viaNewtonsoft.ToJson(), viaSystem.ToJson());
            Assert.Equal("ord_1", viaSystem.Id);
            Assert.Equal(OrderSide.Buy, viaSystem.Side);
            Assert.Equal("brand_new_status", viaSystem.Status.Value);
            Assert.False(viaSystem.Status.IsKnown);
            Assert.Equal(new DateTimeOffset(2026, 1, 2, 15, 4, 5, TimeSpan.Zero), viaSystem.CreatedAt);
        }
    }

    [Fact]
    public void AnOpenEnumIsAStringUnderSystemTextJsonAlone()
    {
        Assert.Equal("\"buy\"", JsonSerializer.Serialize(OrderSide.Buy));
        Assert.Equal("future", JsonSerializer.Deserialize<OrderSide>("\"future\"").Value);
        Assert.Equal("{\"side\":\"sell\"}", JsonSerializer.Serialize(new { side = OrderSide.Sell }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.Null(JsonSerializer.Deserialize<OrderSide?>("null"));
    }

    [Fact]
    public void AnUnknownEnumValueIsKeptAndWrittenBackUnchangedByBothSerializers()
    {
        var order = JsonSerializer.Deserialize<Order>(OrderJson)!;

        Assert.False(order.Status.IsKnown);
        Assert.Equal("brand_new_status", order.Status.Value);
        Assert.Equal("brand_new_status", (string?)JToken.Parse(order.ToJson())["status"]);
        Assert.Equal("brand_new_status", (string?)JToken.Parse(JsonSerializer.Serialize(order))["status"]);

        var input = new CreateOrderInput(symbol: "AAPL", side: new OrderSide("future_side"), orderType: OrderType.Limit);

        Assert.Equal("future_side", (string?)JToken.Parse(input.ToJson())["side"]);
        Assert.Equal("future_side", (string?)JToken.Parse(JsonSerializer.Serialize(input))["side"]);
        Assert.Equal(new OrderSide("future_side"), JsonSerializer.Deserialize<OrderSide>("\"future_side\""));
    }

    [Theory]
    [InlineData("0.3", "0.3")]
    [InlineData("0.1", "0.1")]
    [InlineData("1.50", "1.50")]
    [InlineData("-12.000", "-12.000")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    [InlineData("-0.0", "0")]
    public void ADecimalAmountIsWrittenAsTheExactPlainDecimalString(string text, string expected)
    {
        var input = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit) { QuantityDecimal = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture) };

        Assert.Equal(expected, input.Quantity);
        Assert.Equal(expected, (string?)JToken.Parse(input.ToJson())["quantity"]);
        Assert.Equal(expected, (string?)JToken.Parse(JsonSerializer.Serialize(input))["quantity"]);
        Assert.DoesNotContain("quantity_decimal", input.ToJson());
        Assert.DoesNotContain("QuantityDecimal", JsonSerializer.Serialize(input));
    }

    [Fact]
    public void ArithmeticOnDecimalsKeepsEveryDigitWhereADoubleDoesNot()
    {
        var input = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit) { LimitPriceDecimal = 0.1m + 0.2m };

        Assert.Equal("0.3", input.LimitPrice);
        Assert.Equal(0.3m, input.LimitPriceDecimal);
        Assert.NotEqual("0.3", (0.1 + 0.2).ToString(System.Globalization.CultureInfo.InvariantCulture));

        input.LimitPriceDecimal = null;
        Assert.Null(input.LimitPrice);
        Assert.Null(input.LimitPriceDecimal);
        Assert.Equal(JTokenType.Null, JToken.Parse(input.ToJson())["limit_price"]!.Type); // a null that was set is sent, as a clear
    }

    [Fact]
    public void TheWrapperTypesOfTheDryRunOperationsAreNotPartOfThePublicSurface()
    {
        var exported = typeof(TradersPostClient).Assembly.GetExportedTypes().Select(type => type.Name).ToList();

        Assert.DoesNotContain(exported, name => name.EndsWith("Written", StringComparison.Ordinal) || name.EndsWith("Previewed", StringComparison.Ordinal) || name.EndsWith("Outcome", StringComparison.Ordinal));
        Assert.Contains("TradersPostClient", exported);
        Assert.Contains("Order", exported);
    }

    [Fact]
    public void EveryPublicTypeTheFacadeWritesHasAFileOfItsOwn()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);

        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "src", "TradersPost", "Resources")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var directory = Path.Combine(root!.FullName, "src", "TradersPost");
        var files = Directory.GetFiles(Path.Combine(directory, "Resources"), "*.cs").Concat(Directory.GetFiles(Path.Combine(directory, "Decimals"), "*.cs")).Append(Path.Combine(directory, "TradersPostClient.cs")).Append(Path.Combine(directory, "ITradersPostClient.cs"));

        foreach (var file in files)
        {
            var types = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"^public (?:abstract |sealed |static |readonly |partial )*(?:class|interface|struct|enum) (\w+)", System.Text.RegularExpressions.RegexOptions.Multiline);

            Assert.True(types.Count == 1, Path.GetFileName(file) + " has " + types.Count + " public types");
        }
    }

    [Fact]
    public void ANullReadBySystemTextJsonIsStillSentToClearTheField()
    {
        var input = JsonSerializer.Deserialize<UpdateStrategyInput>("""{"name":"Renamed","strike_count":null}""")!;

        Assert.True(input.ShouldSerializeStrikeCount());
        Assert.Contains("\"strike_count\":null", JsonSerializer.Serialize(input));
    }

    [Fact]
    public void AnInputWithAnOptionalValueSetByNameWritesItAndLeavesTheOthersOut()
    {
        var input = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit) { Quantity = "10", LimitPrice = "190.45" };

        var written = JObject.Parse(JsonSerializer.Serialize(input));

        Assert.Equal(new[] { "limit_price", "order_type", "quantity", "side", "symbol" }, written.Properties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal("190.45", (string?)written["limit_price"]);
        Assert.True(JToken.DeepEquals(JToken.Parse(input.ToJson()), written));
    }
}
