using System.Security.Cryptography;

namespace PhotoApp.Api.Auth;

// Makes every external sign-in usable only once, on the server.
//
// Deleting the cookie in the browser is not enough: someone who copied the cookie could send it again.
// So when the provider's callback succeeds, a random 256-bit state ID is created here and written into the
// encrypted cookie. Every completion request (Step 9A.4) must reserve that state first:
//
//   TryBegin(id)              Active -> InProgress. Exactly one concurrent request gets the reservation, with a
//                             new random reservation token. The others get InProgress (or Unavailable) and must
//                             change nothing: not the state, not the cookie, not the database.
//   Complete(id, token)       InProgress -> gone. Only the holder of the CURRENT reservation can do it, and only
//                             before the state expires. A bearer token may be issued only when this returns true.
//   Release(id, token)        InProgress -> Active, after a retryable outcome (wrong password, package missing).
//                             Only the current holder; the original expiry is kept, never extended.
//   Revoke(id, token)         -> gone, after a terminal outcome, a cancellation or an exception. Only the current
//                             holder, so a concurrent request can never revoke someone else's reservation.
//   Invalidate(id)            Active or InProgress -> Invalidated (kept only as a marker until its original expiry).
//                             Used when the browser that owns this state starts a new external sign-in, or when a
//                             provider callback of that browser's current attempt replaces or deletes its cookie
//                             (see ExternalSignInAttempts). The id comes only from that browser's own encrypted
//                             external cookie, never from a request body or a query.
//                             It gives the caller nothing: it cannot release, complete or take over a reservation.
//                             An invalidated state can never be reserved, completed or released again, so a request
//                             that holds its reservation fails at Complete (no bearer token) or Release.
//                             Order decides, under the lock:
//                               Complete before Invalidate -> that request issues its token; Invalidate finds nothing.
//                                 (A token issued before invalidation cannot be called back.)
//                               Invalidate before Complete -> Complete fails: no token. A database change that the
//                                 request already committed stays; the user simply signs in with the provider again.
//                               Release before Invalidate -> Invalidate marks the released state.
//                               Invalidate before Release -> Release fails.
//   WasInvalidated(id)        The state was invalidated (and has not expired yet). A request whose state was
//                             invalidated must not touch the external cookie: the browser's cookie now belongs to
//                             the newer sign-in that caused the invalidation.
//
// Expiry: 10 minutes from the provider callback, the same as the cookie. An expired state can never be reserved,
// completed or released, even if it was InProgress when it expired; it is removed instead. Expired states are
// also removed whenever a new state is created, so no state, reserved or not, stays forever.
// Restart: everything is in memory, so a restart makes every unfinished external sign-in invalid. That fails
// closed: the user signs in with the provider again.
// Limitation: one application process only. Several servers would need a shared store, a separate decision.
//
// All operations take one lock. They are tiny (a dictionary lookup), so this is simple and fast enough.
//
// Intended use by the Step 9A.4 completion endpoints (not implemented yet):
//   1. ExternalAuthRequestGuard.Check (method, Origin, content type). Refused: 4xx, nothing else touched.
//   2. Authenticate the external cookie and ExternalIdentityClaims.Read. Invalid: 401, nothing else touched.
//   3. TryBegin(stateId). InProgress: 409 and return. This request must NOT revoke, release or clear the cookie,
//      because the reservation belongs to another request. Unavailable: 401 and clear the cookie (the state is
//      gone anyway, so no legitimate request can need it).
//   4. ExternalLoginService (its own database transaction, committed or rolled back inside the call).
//   5. Success (SignedIn, Registered, Linked): Complete(stateId, token). Only if it returns true: clear the external
//      cookie and issue the bearer token. If it returns false (the state expired meanwhile), issue no token; the
//      database change stays committed (an account or a link), and the user simply signs in with the provider again,
//      which then finds the linked account.
//      Retryable (WrongPassword, InvalidPackage, RegistrationRequired, LinkRequired): Release(stateId, token).
//      Failed passwords are still counted by Identity's lockout, so retries are limited there.
//      Terminal (every other status), an exception or a cancelled request: Revoke(stateId, token) in a finally
//      block, and clear the external cookie when a response can still be sent.
// There is no atomicity across this store, PostgreSQL and the HTTP response:
//   - committed but the token is not delivered (connection lost, process crash): the account or link exists and the
//     state is gone or dies at restart/expiry; the user signs in with the provider again and is found by the link.
//   - the request is cancelled: the finally block revokes the reservation; if it never runs (crash), the state
//     expires after at most 10 minutes and is removed. No state stays reserved forever.
//   - the state expires during the operation: Complete fails, so no token is issued.
//   - the process restarts: every state is forgotten; unfinished sign-ins fail closed.
public class ExternalAuthStateStore
{
    // Enough for any real number of people signing in at the same moment; it bounds the memory used.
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

    // Cleanup, the capacity check and the insert happen under one lock, so the limit holds under concurrency.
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

    // The state exists and has not expired (it may be reserved at the moment).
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

            // The expiry stays as it was: releasing never gives the state more time.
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

            // The expiry stays as it was; the marker is removed with it (on access or by Create).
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

    // 43 base64url characters, as Create makes them.
    public static bool IsWellFormed(string? id) =>
        id is { Length: 43 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    // Call only inside the lock. An expired state is removed here, so it can never become active again.
    // An invalidated state is never live.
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

        // null = Active; otherwise InProgress, held by whoever has this token.
        public string? ReservationToken { get; set; }

        // Replaced by a newer sign-in of the same browser: unusable, kept only to recognise its requests until expiry.
        public bool Invalidated { get; set; }
    }
}

public enum StateReservationStatus
{
    Reserved,
    // Another request holds the reservation right now. Do nothing; never revoke or clear the cookie.
    InProgress,
    // Unknown, already used, revoked, invalidated or expired.
    Unavailable,
}

public sealed record StateReservation(StateReservationStatus Status, string? Token)
{
    public static readonly StateReservation InProgress = new(StateReservationStatus.InProgress, null);
    public static readonly StateReservation Unavailable = new(StateReservationStatus.Unavailable, null);
}
