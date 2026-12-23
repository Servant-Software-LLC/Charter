using System.Security.Cryptography;
using System.Text.Json;

namespace Charter.Server;

/// <summary>The relay this machine is attached to: its URL and this machine's token.</summary>
public sealed record RelayAccount(string Url, string Token, string Login);

/// <summary>
/// This machine's relay settings (Charter #279), kept in the per-user state directory beside the session
/// registry: the attached relay, and the stable public id of each plan that has been relayed.
/// </summary>
/// <remarks>
/// Charter ships with no relay address. Until <c>charter relay login</c> has written an account here, no verb
/// makes an outbound connection, and <c>charter review --relay</c> is an error that says so.
/// </remarks>
public static class RelayConfig
{
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The directory the relay settings live in (honours <c>CHARTER_STATE_DIR</c>).</summary>
    public static string DefaultDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable(StateDirectory.OverrideEnvironmentVariable);
        return !string.IsNullOrEmpty(overridden)
            ? Path.Combine(overridden, "relay")
            : Path.Combine(Path.GetDirectoryName(StateDirectory.Sidecars())!, "relay");
    }

    /// <summary>The attached relay, or null when this machine has none.</summary>
    public static RelayAccount? ReadAccount(string directory)
    {
        var path = AccountPath(directory);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var account = JsonSerializer.Deserialize<RelayAccount>(File.ReadAllText(path), Json);
            return account is { Url.Length: > 0, Token.Length: > 0 } ? account : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Record the attached relay. The file holds a secret, so it is owner-only.</summary>
    public static void WriteAccount(string directory, RelayAccount account)
    {
        StateDirectory.EnsureOwnerOnlyDirectory(directory);
        WriteOwnerOnly(AccountPath(directory), JsonSerializer.Serialize(account, Json));
    }

    /// <summary>Forget the attached relay. False when there was none.</summary>
    public static bool DeleteAccount(string directory)
    {
        var path = AccountPath(directory);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <summary>
    /// The stable review id for <paramref name="planPath"/>, minted on first use. Stable per machine and plan
    /// path, so a link posted in a chat keeps working when <c>charter review</c> is restarted.
    /// </summary>
    public static string ReviewIdFor(string directory, string planPath)
    {
        StateDirectory.EnsureOwnerOnlyDirectory(directory);
        var path = Path.Combine(directory, "reviews.json");
        var key = Path.GetFullPath(planPath);

        Dictionary<string, string> ids;
        try
        {
            ids = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path), Json) ?? []
                : [];
        }
        catch (JsonException)
        {
            ids = [];
        }

        if (ids.TryGetValue(key, out var existing) && Charter.Tunnel.TunnelProtocol.IsValidReviewId(existing))
        {
            return existing;
        }

        // 128 bits: the id is not the protection (sign-in is), but it must not be guessable or collide.
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        ids[key] = id;
        WriteOwnerOnly(path, JsonSerializer.Serialize(ids, Json));
        return id;
    }

    private static string AccountPath(string directory) => Path.Combine(directory, "account.json");

    private static void WriteOwnerOnly(string path, string content)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, OwnerOnlyFile);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
