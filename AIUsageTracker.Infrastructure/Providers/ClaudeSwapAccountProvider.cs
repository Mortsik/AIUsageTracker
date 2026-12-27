// <copyright file="ClaudeSwapAccountProvider.cs" company="AIUsageTracker">
// Copyright (c) AIUsageTracker. All rights reserved.
// </copyright>

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AIUsageTracker.Core.Models;
using AIUsageTracker.Core.Providers;
using Microsoft.Extensions.Logging;

namespace AIUsageTracker.Infrastructure.Providers;

/// <summary>
/// Shows the second Claude account managed by claude-swap (cswap) inside WSL.
/// Local patch: the tracker never touches that account's tokens, it only reads "cswap list --json".
/// </summary>
public class ClaudeSwapAccountProvider : ProviderBase
{
    private const int AccountNumber = 2;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    private readonly ILogger<ClaudeSwapAccountProvider> _logger;

    private readonly Func<CancellationToken, Task<string>> _listAccounts;

    public ClaudeSwapAccountProvider(ILogger<ClaudeSwapAccountProvider> logger)
        : this(logger, RunCswapListAsync)
    {
    }

    internal ClaudeSwapAccountProvider(ILogger<ClaudeSwapAccountProvider> logger, Func<CancellationToken, Task<string>> listAccounts)
    {
        this._logger = logger;
        this._listAccounts = listAccounts;
    }

    public static ProviderDefinition StaticDefinition { get; } = new(
        "claude-code-2",
        "Claude Code 2",
        PlanType.Usage,
        isQuotaBased: true)
    {
        SettingsMode = ProviderSettingsMode.AutoDetectedStatus,
        IconAssetName = "anthropic",
        BadgeColorHex = "#FFA500",
        BadgeInitial = "C",
        QuotaWindows = new QuotaWindowDefinition[]
        {
            new(WindowKind.None, "Current Session", ChildProviderId: "claude-code-2.current-session", SettingsLabel: "Current Session (5-hour quota)", DetailName: "Current Session", PeriodDuration: TimeSpan.FromHours(5)),
            new(WindowKind.None, "All Models", ChildProviderId: "claude-code-2.all-models", SettingsLabel: "All Models (7-day combined)", DetailName: "All Models", PeriodDuration: TimeSpan.FromDays(7)),
            new(WindowKind.None, "Fable", ChildProviderId: "claude-code-2.fable", SettingsLabel: "Fable (7-day model quota)", DetailName: "Fable", PeriodDuration: TimeSpan.FromDays(7)),
        },
        FamilyMode = ProviderFamilyMode.FlatWindowCards,
        FlatCardShowProviderPrefix = true,
    };

    /// <inheritdoc/>
    public override ProviderDefinition Definition => StaticDefinition;

    /// <inheritdoc/>
    public override string ProviderId => StaticDefinition.ProviderId;

    /// <inheritdoc/>
    public override async Task<IEnumerable<ProviderUsage>> GetUsageAsync(ProviderConfig config, Action<ProviderUsage>? progressCallback = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        try
        {
            var json = await this._listAccounts(cancellationToken).ConfigureAwait(false);
            return this.Parse(json);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or JsonException or InvalidOperationException or KeyNotFoundException or FormatException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            this._logger.LogWarning(ex, "cswap usage refresh failed");
            return new[] { this.Unavailable("cswap usage refresh failed") };
        }
    }

    internal IReadOnlyList<ProviderUsage> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var account = document.RootElement.GetProperty("accounts").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("number").GetInt32() == AccountNumber);

        if (account.ValueKind != JsonValueKind.Object ||
            !string.Equals(account.GetProperty("usageStatus").GetString(), "ok", StringComparison.Ordinal))
        {
            return new[] { this.Unavailable("cswap has no usage for account 2") };
        }

        var usage = account.GetProperty("usage");
        var results = new List<ProviderUsage>();
        if (usage.TryGetProperty("fiveHour", out var fiveHour))
        {
            results.Add(this.Window(fiveHour, "current-session", "Current Session", TimeSpan.FromHours(5)));
        }

        if (usage.TryGetProperty("sevenDay", out var sevenDay))
        {
            results.Add(this.Window(sevenDay, "all-models", "All Models", TimeSpan.FromDays(7)));
        }

        if (usage.TryGetProperty("scoped", out var scoped))
        {
            foreach (var model in scoped.EnumerateArray())
            {
                var name = model.GetProperty("name").GetString() ?? "Model";
                results.Add(this.Window(model, name.ToLowerInvariant(), name, TimeSpan.FromDays(7)));
            }
        }

        return results.Count > 0 ? results : new[] { this.Unavailable("Usage data unavailable") };
    }

    private static async Task<string> RunCswapListAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-d", "Ubuntu", "-e", "sh", "-c", "exec \"$HOME/.local/bin/cswap\" list --json" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("wsl.exe did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0
                ? output
                : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"cswap exited with code {process.ExitCode}"));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // The process is already gone; the cancellation being propagated matters more.
            Debug.WriteLine(ex.Message);
        }
    }

    private WindowedProviderUsage Window(JsonElement bucket, string cardId, string name, TimeSpan period)
    {
        var percent = bucket.GetProperty("pct").GetDouble();
        return new WindowedProviderUsage
        {
            ProviderId = this.ProviderId,
            ProviderName = this.Definition.DisplayName,
            CardId = cardId,
            GroupId = this.ProviderId,
            Name = name,
            UsedPercent = UsageMath.ClampPercent(percent),
            NextResetTime = bucket.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.String ? resets.GetDateTimeOffset().UtcDateTime : null,
            PeriodDuration = period,
            IsQuotaBased = true,
            PlanType = this.Definition.PlanType,
            IsAvailable = true,
            HttpStatus = 200,
            Description = string.Create(CultureInfo.InvariantCulture, $"{percent:F0}% used"),
        };
    }

    private StatusProviderUsage Unavailable(string description) => new()
    {
        ProviderId = this.ProviderId,
        ProviderName = this.Definition.DisplayName,
        IsAvailable = false,
        State = ProviderUsageState.Unavailable,
        Description = description,
    };
}
