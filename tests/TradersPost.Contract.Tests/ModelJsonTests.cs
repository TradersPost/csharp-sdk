using System;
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
    public void AnInputWithAnOptionalValueSetByNameWritesItAndLeavesTheOthersOut()
    {
        var input = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderTypeValue.Limit) { Quantity = "10", LimitPrice = "190.45" };

        var written = JObject.Parse(JsonSerializer.Serialize(input));

        Assert.Equal(new[] { "limit_price", "order_type", "quantity", "side", "symbol" }, written.Properties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal("190.45", (string?)written["limit_price"]);
        Assert.True(JToken.DeepEquals(JToken.Parse(input.ToJson()), written));
    }
}
