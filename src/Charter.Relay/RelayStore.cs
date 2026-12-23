using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Charter.Relay;

/// <summary>A machine allowed to register reviews. Only the token's hash is kept.</summary>
internal sealed record MachineRecord(string TokenHash, string Login, string Name, DateTimeOffset CreatedUtc);

/// <summary>A review id and the owner it belongs to. No plan text: only the file name, for the list page.</summary>
internal sealed record ReviewRecord(string Id, string Login, string Plan, DateTimeOffset LastSeenUtc);

/// <summary>The outcome of a tunnel claiming a review id.</summary>
internal enum ClaimResult
{
    /// <summary>The id is new, or already belongs to this owner.</summary>
    Claimed,

    /// <summary>The id belongs to a different owner.</summary>
    OwnedByAnother,
}

/// <summary>
/// The relay's whole durable state: machine token hashes and the review id table, in one small JSON file.
/// </summary>
/// <remarks>
/// It never holds plan text, annotations or answers. Every mutation rewrites the file through a temporary
/// file and a rename, so a crash mid-write leaves the previous state intact.
/// </remarks>
internal sealed class RelayStore
{
    /// <summary>How many review ids one owner keeps; the least recently seen are dropped beyond this.</summary>
    internal const int MaxReviewsPerOwner = 200;

    /// <summary>How many machines one owner may attach.</summary>
    internal const int MaxMachinesPerOwner = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private State _state;

    public RelayStore(string dataDirectory, TimeProvider? clock = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "relay-state.json");
        _clock = clock ?? TimeProvider.System;
        _state = File.Exists(_path)
            ? JsonSerializer.Deserialize<State>(File.ReadAllText(_path), Json) ?? new State()
            : new State();
    }

    /// <summary>Attach a machine for <paramref name="login"/> and return its token. Null at the machine cap.</summary>
    public string? CreateMachine(string login, string name)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            if (_state.Machines.Count(m => SameLogin(m.Login, login)) >= MaxMachinesPerOwner)
            {
                return null;
            }

            _state.Machines.Add(new MachineRecord(Hash(token), login, name, _clock.GetUtcNow()));
            Save();
        }

        return token;
    }

    /// <summary>The machine <paramref name="token"/> belongs to, or null.</summary>
    public MachineRecord? FindMachine(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var hash = Hash(token);
        lock (_gate)
        {
            return _state.Machines.FirstOrDefault(m => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(m.TokenHash), Encoding.ASCII.GetBytes(hash)));
        }
    }

    /// <summary>Remove the machine <paramref name="token"/> belongs to. False when there was none.</summary>
    public bool RevokeMachine(string token)
    {
        var hash = Hash(token);
        lock (_gate)
        {
            var removed = _state.Machines.RemoveAll(m => m.TokenHash == hash) > 0;
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    /// <summary>The machines attached for <paramref name="login"/>, oldest first.</summary>
    public IReadOnlyList<MachineRecord> MachinesFor(string login)
    {
        lock (_gate)
        {
            return _state.Machines.Where(m => SameLogin(m.Login, login)).OrderBy(m => m.CreatedUtc).ToList();
        }
    }

    /// <summary>
    /// Bind <paramref name="id"/> to <paramref name="login"/> the first time it is seen, and refuse it when
    /// it already belongs to someone else.
    /// </summary>
    public ClaimResult ClaimReview(string id, string login, string plan)
    {
        lock (_gate)
        {
            var existing = _state.Reviews.FirstOrDefault(r => r.Id == id);
            if (existing is not null && !SameLogin(existing.Login, login))
            {
                return ClaimResult.OwnedByAnother;
            }

            _state.Reviews.RemoveAll(r => r.Id == id);
            _state.Reviews.Add(new ReviewRecord(id, login, plan, _clock.GetUtcNow()));

            var owned = _state.Reviews.Where(r => SameLogin(r.Login, login)).OrderByDescending(r => r.LastSeenUtc).ToList();
            foreach (var stale in owned.Skip(MaxReviewsPerOwner))
            {
                _state.Reviews.Remove(stale);
            }

            Save();
            return ClaimResult.Claimed;
        }
    }

    /// <summary>The review with this id, or null.</summary>
    public ReviewRecord? FindReview(string id)
    {
        lock (_gate)
        {
            return _state.Reviews.FirstOrDefault(r => r.Id == id);
        }
    }

    /// <summary>The reviews <paramref name="login"/> owns, most recently seen first.</summary>
    public IReadOnlyList<ReviewRecord> ReviewsFor(string login)
    {
        lock (_gate)
        {
            return _state.Reviews.Where(r => SameLogin(r.Login, login)).OrderByDescending(r => r.LastSeenUtc).ToList();
        }
    }

    internal static bool SameLogin(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // Caller holds _gate.
    private void Save()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state, Json));
        File.Move(temporary, _path, overwrite: true);
    }

    private sealed class State
    {
        public List<MachineRecord> Machines { get; set; } = [];

        public List<ReviewRecord> Reviews { get; set; } = [];
    }
}
