using GMHub.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace GMHub.Server;

/// <summary>
/// Where first-time setup has got to.
///
/// Nothing here is a stored "current step". The step is worked out from what has actually been
/// done — is there an owner, is there a key, are the sheets in — so the wizard can never
/// disagree with reality, and a GM who closes the tab halfway comes back to the right screen.
///
/// The order is the agreed walkthrough:
///   location (home or hosted) -> reach (tunnel or port forwarding; home only) -> signin
///   -> key -> sheets -> franchise -> done
/// There is deliberately no setup code: whoever signs in first on a fresh server owns it.
/// </summary>
public static class Setup
{
    public const string Home = "home", Hosted = "hosted";
    public const string Tunnel = "tunnel", PortForward = "portforward";

    public const string LocationKey = "server_location";
    public const string ReachKey = "server_reach";
    public const string AddressKey = "server_public_address";
    public const string FranchiseKey = "own_franchise_name";   // the hub's own key, so its screens work unchanged

    public const string StepLocation = "location", StepReach = "reach", StepSignIn = "signin",
        StepKey = "key", StepSheets = "sheets", StepFranchise = "franchise", StepDone = "done";

    public static string Step(SqliteConnection connection, ServerPaths paths)
    {
        var location = SettingsRepository.Get(connection, LocationKey);
        if (location is not (Home or Hosted)) return StepLocation;
        if (location == Home && SettingsRepository.Get(connection, ReachKey) is not (Tunnel or PortForward)) return StepReach;
        if (Members.Owner(connection) is null) return StepSignIn;
        if (!File.Exists(paths.GoogleKeyPath)) return StepKey;
        if (MissingRequiredSheets(connection).Count > 0) return StepSheets;
        if (string.IsNullOrWhiteSpace(SettingsRepository.Get(connection, FranchiseKey))) return StepFranchise;
        return StepDone;
    }

    public static bool IsComplete(SqliteConnection connection, ServerPaths paths)
        => Step(connection, paths) == StepDone;

    public static IReadOnlyList<SheetLink> MissingRequiredSheets(SqliteConnection connection)
        => SheetLinks.All
            .Where(s => s.Required && string.IsNullOrWhiteSpace(SettingsRepository.Get(connection, s.Key)))
            .ToList();
}
