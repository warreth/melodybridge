using MelodyBridge.Infrastructure.Services;

namespace MelodyBridge.Server.Services;

/// <summary>
/// The explicit permission that lets the v1 API return the shared
/// media-server credential. The environment variable is for controlled
/// Docker setups; the setting is the Advanced-page switch.
/// </summary>
public static class ApiCredentialExport
{
    public const string SettingKey = "api_allow_credential_export";
    public const string EnvironmentVariable = "MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT";

    public static bool EnvironmentAllows
        => bool.TryParse(
               Environment.GetEnvironmentVariable(EnvironmentVariable),
               out var enabled)
           && enabled;

    public static async Task<bool> IsAllowedAsync(
        SettingsStore settings, CancellationToken ct = default)
        => EnvironmentAllows
           || await settings.GetBoolAsync(SettingKey, false, ct);
}
