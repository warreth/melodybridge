using System.Security.Cryptography;
using System.Text;
using MelodyBridge.Infrastructure.Services;

namespace MelodyBridge.Server.Services;

/// <summary>
/// The key that protects /api/v1: the environment variable wins (Docker
/// Compose sets it), the settings row is the in-app alternative. Values
/// are compared in constant time and are never logged.
/// </summary>
public sealed class ApiKeyStore
{
    public const string SettingKey = "api_key";
    public const string EnvironmentVariable = "MELODYBRIDGE_API_KEY";

    private readonly SettingsStore _settings;

    public ApiKeyStore(SettingsStore settings) => _settings = settings;

    /// <summary>True when an environment key is present, the source a page shows.</summary>
    public static bool EnvironmentKeyConfigured
        => !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>The active key, environment first.</summary>
    public async Task<string?> GetKeyAsync(CancellationToken ct = default)
    {
        var environment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(environment)) return environment.Trim();
        var stored = await _settings.GetAsync(SettingKey, "", ct);
        return string.IsNullOrWhiteSpace(stored) ? null : stored.Trim();
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default)
        => await GetKeyAsync(ct) is not null;

    /// <summary>Creates a new random key and stores it. Returns the key once,
    /// for the copy button; later reads only see it through GetKeyAsync.</summary>
    public async Task<string> GenerateAsync(CancellationToken ct = default)
    {
        var key = "mb_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await _settings.SetAsync(SettingKey, key, ct);
        return key;
    }

    public Task ClearAsync(CancellationToken ct = default)
        => _settings.SetAsync(SettingKey, "", ct);

    /// <summary>Fixed-time comparison; false when either side is empty.</summary>
    public static bool IsValid(string? expected, string? provided)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(provided))
            return false;
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }
}
