using System.Security.Cryptography;

namespace Charter.Relay;

/// <summary>What <c>charter relay login</c> is told when it starts attaching a machine.</summary>
internal sealed record DeviceStart(string DeviceCode, string UserCode, int ExpiresInSeconds, int IntervalSeconds);

/// <summary>The state of one attach request, as the polling CLI sees it.</summary>
internal enum DevicePollState
{
    /// <summary>The owner has not approved the code yet.</summary>
    Pending,

    /// <summary>Approved: the token is returned, once.</summary>
    Approved,

    /// <summary>Unknown, expired, or already collected.</summary>
    Gone,
}

/// <summary>
/// Attaching a machine without a token ever being typed or pasted: the CLI shows a short code, the signed-in
/// owner approves it in a browser, and the CLI collects the token over its own connection.
/// </summary>
/// <remarks>
/// Pending requests live in memory only and expire after ten minutes. The device code (long, secret) is what
/// the CLI polls with; the user code (short, shown on screen) is what the owner approves. Knowing the user
/// code alone yields nothing.
/// </remarks>
internal sealed class DeviceFlow(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    internal const int MaxPending = 200;
    private const int PollIntervalSeconds = 2;

    // No 0/O, 1/I/L: the code is read off one screen and typed on another.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    private readonly Lock _gate = new();
    private readonly List<Pending> _pending = [];

    /// <summary>Begin attaching a machine called <paramref name="machine"/>. Null when too many are pending.</summary>
    public DeviceStart? Start(string machine)
    {
        lock (_gate)
        {
            Prune();
            if (_pending.Count >= MaxPending)
            {
                return null;
            }

            var pending = new Pending
            {
                DeviceCode = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                UserCode = NewUserCode(),
                Machine = machine,
                Expires = clock.GetUtcNow() + Lifetime,
            };
            _pending.Add(pending);
            return new DeviceStart(pending.DeviceCode, pending.UserCode, (int)Lifetime.TotalSeconds, PollIntervalSeconds);
        }
    }

    /// <summary>The machine name behind a pending, unapproved <paramref name="userCode"/>, or null.</summary>
    public string? MachineFor(string? userCode)
    {
        lock (_gate)
        {
            Prune();
            return Find(userCode)?.Machine;
        }
    }

    /// <summary>
    /// Approve <paramref name="userCode"/> as <paramref name="login"/>. <paramref name="createToken"/> mints
    /// the machine token (null when the owner is at the machine cap). False when the code is unknown,
    /// expired or already approved, or no token could be minted.
    /// </summary>
    public bool Approve(string? userCode, string login, Func<string, string?> createToken)
    {
        lock (_gate)
        {
            Prune();
            var pending = Find(userCode);
            if (pending is null)
            {
                return false;
            }

            var token = createToken(pending.Machine);
            if (token is null)
            {
                return false;
            }

            pending.Token = token;
            pending.Login = login;
            return true;
        }
    }

    /// <summary>Poll with the device code. An approved token is handed over exactly once.</summary>
    public (DevicePollState State, string? Token, string? Login) Poll(string? deviceCode)
    {
        lock (_gate)
        {
            Prune();
            var pending = _pending.FirstOrDefault(p => p.DeviceCode == deviceCode);
            if (pending is null)
            {
                return (DevicePollState.Gone, null, null);
            }

            if (pending.Token is null)
            {
                return (DevicePollState.Pending, null, null);
            }

            _pending.Remove(pending);
            return (DevicePollState.Approved, pending.Token, pending.Login);
        }
    }

    /// <summary>Normalize what a person typed: upper case, no spaces or dashes.</summary>
    internal static string Normalize(string? userCode) =>
        new((userCode ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    // Caller holds _gate. Only an UNAPPROVED code can be found by its user code.
    private Pending? Find(string? userCode)
    {
        var normalized = Normalize(userCode);
        return normalized.Length == 0
            ? null
            : _pending.FirstOrDefault(p => p.Token is null && Normalize(p.UserCode) == normalized);
    }

    // Caller holds _gate.
    private void Prune()
    {
        var now = clock.GetUtcNow();
        _pending.RemoveAll(p => p.Expires <= now);
    }

    private static string NewUserCode()
    {
        Span<char> code = stackalloc char[9];
        for (var i = 0; i < code.Length; i++)
        {
            code[i] = i == 4 ? '-' : Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return new string(code);
    }

    private sealed class Pending
    {
        public required string DeviceCode { get; init; }

        public required string UserCode { get; init; }

        public required string Machine { get; init; }

        public required DateTimeOffset Expires { get; init; }

        public string? Token { get; set; }

        public string? Login { get; set; }
    }
}
