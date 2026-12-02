namespace GMHub.Server;

/// <summary>
/// Where the server keeps everything it must not lose: the database, the Google key and the
/// backups. One folder, so "back up the server" and "move the server" are both "copy this
/// folder", and so a container can mount exactly one volume.
/// </summary>
public sealed class ServerPaths
{
    public const string DataDirVariable = "GMHUB_SERVER_DATA";

    public ServerPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(BackupDir);
    }

    /// <summary>The folder named by <c>GMHUB_SERVER_DATA</c>, or a per-user default.</summary>
    public static ServerPaths FromEnvironment()
        => new(Environment.GetEnvironmentVariable(DataDirVariable) is { Length: > 0 } set
            ? set
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GMHubServer"));

    public string DataDir { get; }
    public string DatabasePath => Path.Combine(DataDir, "gmhub-server.db");
    public string ConnectionString => $"Data Source={DatabasePath}";
    public string BackupDir => Path.Combine(DataDir, "backups");

    /// <summary>The league's Google service-account key. Uploaded once during setup and never
    /// sent back out: no endpoint reads this file to a client.</summary>
    public string GoogleKeyPath => Path.Combine(DataDir, "service-account.json");
}
