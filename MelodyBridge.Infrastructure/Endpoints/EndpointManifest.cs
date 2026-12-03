using System.Security.Cryptography;
using System.Text.Json;

namespace MelodyBridge.Infrastructure.Endpoints;

/// <summary>
/// The unsigned manifest: plugin id -> endpoint key -> value. It carries
/// endpoints only, never capabilities or code, so a new plugin can start
/// reading it without a manifest release and a listed plugin can change
/// one URL without an app release.
/// </summary>
public sealed record EndpointManifest(
    int Schema,
    DateTimeOffset? Updated,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Plugins)
{
    public const int CurrentSchema = 1;

    public static EndpointManifest? Parse(ReadOnlyMemory<byte> payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("schema", out var schemaElement)
                || schemaElement.ValueKind != JsonValueKind.Number
                || !schemaElement.TryGetInt32(out var schema)
                || schema < 1
                || schema > CurrentSchema)
                return null;

            DateTimeOffset? updated = null;
            if (doc.RootElement.TryGetProperty("updated", out var updatedElement)
                && updatedElement.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(
                    updatedElement.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var parsedUpdated))
                updated = parsedUpdated;

            if (!doc.RootElement.TryGetProperty("plugins", out var pluginsElement)
                || pluginsElement.ValueKind != JsonValueKind.Object)
                return null;

            var plugins = new Dictionary<string, IReadOnlyDictionary<string, string>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var plugin in pluginsElement.EnumerateObject())
            {
                if (plugin.Value.ValueKind != JsonValueKind.Object) continue;

                var endpoints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var endpoint in plugin.Value.EnumerateObject())
                {
                    if (endpoint.Value.ValueKind != JsonValueKind.String) continue;
                    var value = endpoint.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(value)) endpoints[endpoint.Name] = value;
                }

                if (endpoints.Count > 0) plugins[plugin.Name] = endpoints;
            }

            return new EndpointManifest(schema, updated, plugins);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Verifies the signed envelope around a manifest. The payload is the exact
/// unsigned file; the signature covers those bytes, so re-serializing the
/// JSON in the app can never invalidate a good signature.
/// </summary>
public static class EndpointManifestVerifier
{
    /// <summary>
    /// The ECDSA P-256 public key, base64 SubjectPublicKeyInfo (SPKI). The
    /// matching private key lives only in the repository secret used by the
    /// signing workflow.
    /// </summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQ/PteJrZkaye8bGt7UCDViGbwW/5WQrNZ6f8dPNpmOOX/7NONG14shhBdxbqdoY6YnBxUVUQiSEMYLF0ubL4Dg==";

    public static bool TryVerify(
        ReadOnlyMemory<byte> envelope,
        out EndpointManifest? manifest,
        out string? error)
        => TryVerify(envelope, PublicKeyBase64, out manifest, out error);

    internal static bool TryVerify(
        ReadOnlyMemory<byte> envelope,
        string publicKeyBase64,
        out EndpointManifest? manifest,
        out string? error)
    {
        manifest = null;
        error = null;

        try
        {
            using var doc = JsonDocument.Parse(envelope);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "the signed manifest is not a JSON object";
                return false;
            }

            if (!doc.RootElement.TryGetProperty("payload", out var payloadElement)
                || payloadElement.ValueKind != JsonValueKind.String)
            {
                error = "the signed manifest has no payload";
                return false;
            }

            if (!doc.RootElement.TryGetProperty("signature", out var signatureElement)
                || signatureElement.ValueKind != JsonValueKind.String)
            {
                error = "the signed manifest has no signature";
                return false;
            }

            byte[] payload;
            byte[] signature;
            try
            {
                payload = Convert.FromBase64String(payloadElement.GetString() ?? "");
                signature = Convert.FromBase64String(signatureElement.GetString() ?? "");
            }
            catch (FormatException)
            {
                error = "the signed manifest is not valid base64";
                return false;
            }

            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            if (!key.VerifyData(
                    payload, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
            {
                error = "the manifest signature does not match the payload";
                return false;
            }

            manifest = EndpointManifest.Parse(payload);
            if (manifest is null)
            {
                error = "the signed payload is not a supported endpoint manifest";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException)
        {
            error = "the signed manifest could not be verified: " + ex.Message;
            return false;
        }
    }
}
