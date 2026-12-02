using System.Text.Json;
using GMHub.Sync;
using GMHub.Sync.Auth;

namespace GMHub.Server;

/// <summary>
/// The server's way to Google. Behind an interface so the setup flow can be tested without a
/// real key or a network.
/// </summary>
public interface IGoogleAccess
{
    /// <summary>Clients built from the key on disk. Throws if there is no usable key.</summary>
    (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath);
}

public sealed class GoogleAccess : IGoogleAccess
{
    public (ISheetsClient Sheets, IFolderClient Folders) Open(string keyPath)
        => (new GoogleSheetsClient(ServiceAccountCredentialProvider.CreateSheetsService(keyPath, "GM Hub Server")),
            new GoogleDriveFolderClient(ServiceAccountCredentialProvider.CreateDriveService(keyPath, "GM Hub Server")));
}

public static class GoogleKey
{
    /// <summary>A real key file is a couple of kilobytes. The cap stops the upload endpoint
    /// being used to fill the disk.</summary>
    public const int MaxBytes = 32 * 1024;

    /// <summary>
    /// Checks that what was uploaded is a Google service-account key, without trusting it.
    /// </summary>
    /// <returns>The account's email — safe to show, and the address the GM has to share the
    /// league sheets with — or an explanation of what is wrong.</returns>
    public static (string? ClientEmail, string? Problem) Inspect(ReadOnlySpan<byte> file)
    {
        if (file.Length == 0) return (null, "The file is empty.");
        if (file.Length > MaxBytes) return (null, "That file is too large to be a Google key.");

        try
        {
            var reader = new Utf8JsonReader(file);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "That is not a Google key file.");

            string? Text(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            if (Text("type") != "service_account")
                return (null, "That is not a service-account key. In Google Cloud, create a key for a service account and download it as JSON.");
            if (string.IsNullOrWhiteSpace(Text("private_key")) || string.IsNullOrWhiteSpace(Text("client_email")))
                return (null, "That key file is missing its private key or account email.");

            return (Text("client_email"), null);
        }
        catch (JsonException)
        {
            return (null, "That file is not valid JSON, so it cannot be a Google key.");
        }
    }
}
