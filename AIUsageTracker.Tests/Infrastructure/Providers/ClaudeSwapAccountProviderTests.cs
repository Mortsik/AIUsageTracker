// <copyright file="ClaudeSwapAccountProviderTests.cs" company="AIUsageTracker">
// Copyright (c) AIUsageTracker. All rights reserved.
// </copyright>

using AIUsageTracker.Core.Interfaces;
using AIUsageTracker.Core.Models;
using AIUsageTracker.Core.Providers;
using AIUsageTracker.Infrastructure.Extensions;
using AIUsageTracker.Infrastructure.Providers;
using AIUsageTracker.Monitor.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIUsageTracker.Tests.Infrastructure.Providers;

public class ClaudeSwapAccountProviderTests
{
    private readonly ClaudeSwapAccountProvider _provider = new(NullLogger<ClaudeSwapAccountProvider>.Instance);

    [Fact]
    public void Parse_SecondAccount_ReturnsOneCardPerWindow()
    {
        const string Json = """
            {"schemaVersion":1,"accounts":[
              {"number":1,"usageStatus":"ok","usage":{"sevenDay":{"pct":99.0}}},
              {"number":2,"usageStatus":"ok","usage":{
                "fiveHour":{"pct":25.0,"resetsAt":"2026-12-27T15:10:00+00:00"},
                "sevenDay":{"pct":3.0,"resetsAt":"2027-01-03T05:00:00+00:00"},
                "scoped":[{"name":"Fable","pct":0.0,"resetsAt":"2027-01-03T05:00:00+00:00"}]}}]}
            """;

        var cards = this._provider.Parse(Json).Cast<WindowedProviderUsage>().ToList();

        Assert.Equal(new[] { "current-session", "all-models", "fable" }, cards.Select(card => card.CardId), StringComparer.Ordinal);
        Assert.Equal(25.0, cards[0].UsedPercent);
        Assert.Equal(new DateTime(2026, 12, 27, 15, 10, 0, DateTimeKind.Utc), cards[0].NextResetTime);
        Assert.All(cards, card => Assert.Equal("claude-code-2", card.ProviderId));
    }

    [Theory]
    [InlineData("""{"accounts":[{"number":1,"usageStatus":"ok","usage":{}}]}""")]
    [InlineData("""{"accounts":[{"number":2,"usageStatus":"token_expired"}]}""")]
    public void Parse_NoUsableSecondAccount_ReturnsUnavailable(string json)
    {
        var card = Assert.Single(this._provider.Parse(json));

        Assert.False(card.IsAvailable);
    }

    [Fact]
    public async Task GetUsageAsync_CommandOutput_IsParsedIntoCardsAsync()
    {
        const string Json = """{"accounts":[{"number":2,"usageStatus":"ok","usage":{"fiveHour":{"pct":7.0,"resetsAt":null}}}]}""";

        var card = Assert.IsType<WindowedProviderUsage>(Assert.Single(await RunAsync(_ => Task.FromResult(Json))));

        Assert.Equal(7.0, card.UsedPercent);
        Assert.Null(card.NextResetTime);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("garbage")]
    public async Task GetUsageAsync_CommandFails_ReturnsUnavailableAsync(string failure)
    {
        var card = Assert.Single(await RunAsync(_ => failure switch
        {
            "exit" => Task.FromException<string>(new InvalidOperationException("cswap exited with code 1")),
            "missing" => Task.FromException<string>(new System.ComponentModel.Win32Exception(2)),
            "timeout" => Task.FromException<string>(new OperationCanceledException()),
            _ => Task.FromResult("not json"),
        }));

        Assert.False(card.IsAvailable);
    }

    [Fact]
    public async Task GetUsageAsync_CallerCancels_PropagatesAsync()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(token => Task.FromCanceled<string>(token), cancellation.Token));
    }

    private static Task<IEnumerable<ProviderUsage>> RunAsync(Func<CancellationToken, Task<string>> listAccounts, CancellationToken cancellationToken = default)
    {
        var provider = new ClaudeSwapAccountProvider(NullLogger<ClaudeSwapAccountProvider>.Instance, listAccounts);
        var config = new ProviderConfig { ProviderId = "claude-code-2", ApiKey = "wsl-cswap" };
        return provider.GetUsageAsync(config, cancellationToken: cancellationToken);
    }

    [Fact]
    public void StandardRegistration_DiscoversProviderAndCatalogEntry()
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton(new HttpClient()).AddProvidersFromAssembly().BuildServiceProvider();
        var descriptors = new ServiceCollection().AddProvidersFromAssembly();

        Assert.Contains(descriptors, descriptor => descriptor.ImplementationType == typeof(ClaudeSwapAccountProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<ClaudeSwapAccountProvider>(services));
        Assert.Equal("claude-code-2", ProviderMetadataCatalog.GetProviderOwnerId("claude-code-2.fable"));
    }

    [Theory]
    [InlineData("wsl-cswap", 1)]
    [InlineData("", 0)]
    public void ScheduledRefresh_SelectsProviderOnlyWithPlaceholderKey(string apiKey, int expected)
    {
        var select = typeof(ProviderRefreshService).GetMethod(
            "SelectActiveRefreshConfigs",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var configs = new[] { new ProviderConfig { ProviderId = "claude-code-2", ApiKey = apiKey } };

        var selected = (IList<ProviderConfig>)select.Invoke(null, new object?[] { configs, false, null, Array.Empty<string>() })!;

        Assert.Equal(expected, selected.Count);
    }
}
