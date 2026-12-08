using OrderMonitor.Core;
using OrderMonitor.Infrastructure;

namespace OrderMonitor.Tests;

public class CalculatorTests
{
    private readonly OrderCalculator _calculator = new();

    [Fact]
    public void Subtracts_both_ends_and_own_orders_in_between()
    {
        var r = _calculator.Calculate("PED-001000", "PED-001010", ["PED-001000", "PED-001004", "PED-001004", "PED-001010", "X-001005"], 100);
        Assert.True(r.IsReliable);
        Assert.Equal(10, r.Difference);
        Assert.Equal(8, r.Estimate);
    }

    [Fact]
    public void Accepts_growth_in_digits_without_padding() =>
        Assert.Equal(1, _calculator.Calculate("999", "1001", [], 100).Estimate);

    [Theory]
    [InlineData("PED-0010", "WEB-0020")]
    [InlineData("PED-0020", "PED-0010")]
    [InlineData("PED-0010", "PED-0010")]
    [InlineData("PED-0010", "PED-00020")]
    [InlineData("PED-0010", "PED-9999")]
    [InlineData("abc", "def")]
    public void Refuses_unreliable_sequences(string previous, string current)
    {
        var r = _calculator.Calculate(previous, current, [], 100);
        Assert.False(r.IsReliable);
        Assert.Null(r.Estimate);
        Assert.NotNull(r.Reason);
    }
}

public sealed class StorageTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("om-test").FullName;

    [Fact]
    public async Task Records_survive_reopening()
    {
        var path = Path.Combine(_directory, "db.sqlite");
        await new SqliteExecutionRepository(path).AddAsync(new() { Identifier = "PED-1", Status = ExecutionStatus.Success, OrderTotal = 74.90m });
        var record = Assert.Single(await new SqliteExecutionRepository(path).GetAllAsync());
        Assert.Equal("PED-1", record.Identifier);
        Assert.Equal(74.90m, record.OrderTotal);
    }

    [Fact]
    public void Loads_shipping_code_from_existing_settings()
    {
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, """{"Settings":{"Store":{"PneuStoreShippingMethod":"Entrega padrão"}}}""");
        Assert.Equal("Entrega padrão", new SettingsStore(path).Load().Store.PneuStoreShippingMethod);
    }

    public void Dispose() => Directory.Delete(_directory, true);
}

