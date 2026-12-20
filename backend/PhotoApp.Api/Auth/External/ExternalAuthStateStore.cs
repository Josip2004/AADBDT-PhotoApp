using System.Security.Cryptography;

namespace PhotoApp.Api.Auth;

public class ExternalAuthStateStore
{
    public const int MaxActiveStates = 10_000;

    private readonly Dictionary<string, Entry> _states = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;

    public ExternalAuthStateStore(TimeProvider time)
        : this(time, AuthenticationSetup.ExternalCookieLifetime)
    {
    }

    public ExternalAuthStateStore(TimeProvider time, TimeSpan lifetime)
    {
        _time = time;
        _lifetime = lifetime;
    }

    public int Count
    {
        get { lock (_lock) return _states.Count; }
    }

    public string Create()
    {
        var id = NewRandomId();

        lock (_lock)
        {
            var now = _time.GetUtcNow();

            foreach (var expired in _states.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToList())
            {
                _states.Remove(expired);
            }

            if (_states.Count >= MaxActiveStates)
            {
                throw new InvalidOperationException("Too many unfinished external sign-ins.");
            }

            _states.Add(id, new Entry(now + _lifetime));
        }

        return id;
    }

    public bool IsActive(string id)
    {
        lock (_lock)
        {
            return TryGetLive(id, out _);
        }
    }

    public StateReservation TryBegin(string id)
    {
        lock (_lock)
        {
            if (!TryGetLive(id, out var entry))
            {
                return StateReservation.Unavailable;
            }

            if (entry.ReservationToken is not null)
            {
                return StateReservation.InProgress;
            }

            entry.ReservationToken = NewRandomId();
            return new StateReservation(StateReservationStatus.Reserved, entry.ReservationToken);
        }
    }

    public bool Complete(string id, string reservationToken)
    {
        lock (_lock)
        {
            if (!TryGetLive(id, out var entry) || entry.ReservationToken != reservationToken)
            {
                return false;
            }

            _states.Remove(id);
            return true;
        }
    }

    public bool Release(string id, string reservationToken)
    {
        lock (_lock)
        {
            if (!TryGetLive(id, out var entry) || entry.ReservationToken != reservationToken)
            {
                return false;
            }

            entry.ReservationToken = null;
            return true;
        }
    }

    public bool Revoke(string id, string reservationToken)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(id, out var entry) || entry.Invalidated || entry.ReservationToken != reservationToken)
            {
                return false;
            }

            _states.Remove(id);
            return true;
        }
    }

    public bool Invalidate(string id)
    {
        lock (_lock)
        {
            if (!TryGetLive(id, out var entry))
            {
                return false;
            }

            entry.Invalidated = true;
            entry.ReservationToken = null;
            return true;
        }
    }

    public bool WasInvalidated(string id)
    {
        lock (_lock)
        {
            return _states.TryGetValue(id, out var entry) && entry.Invalidated && entry.ExpiresAt > _time.GetUtcNow();
        }
    }

    public static bool IsWellFormed(string? id) =>
        id is { Length: 43 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    private bool TryGetLive(string id, out Entry entry)
    {
        if (!_states.TryGetValue(id, out entry!))
        {
            return false;
        }

        if (entry.Invalidated)
        {
            if (entry.ExpiresAt <= _time.GetUtcNow())
            {
                _states.Remove(id);
            }

            return false;
        }

        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            _states.Remove(id);
            return false;
        }

        return true;
    }

    private static string NewRandomId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Entry(DateTimeOffset expiresAt)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public string? ReservationToken { get; set; }

        public bool Invalidated { get; set; }
    }
}

public enum StateReservationStatus
{
    Reserved,
    InProgress,
    Unavailable,
}

public sealed record StateReservation(StateReservationStatus Status, string? Token)
{
    public static readonly StateReservation InProgress = new(StateReservationStatus.InProgress, null);
    public static readonly StateReservation Unavailable = new(StateReservationStatus.Unavailable, null);
}
