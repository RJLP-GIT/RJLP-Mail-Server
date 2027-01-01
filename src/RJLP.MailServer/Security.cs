using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer;

/// <summary>PBKDF2 password hashing.</summary>
public static class Passwords
{
    private const int Iterations = 210_000;

    /// <summary>Hashes a new password with a random salt. Throws if it is too short.</summary>
    public static string Hash(string password)
    {
        if (password.Length < 8) throw new ArgumentException("Password must be at least 8 characters.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, 32);
        return $"pbkdf2-sha512${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    /// <summary>Checks a password in constant time against a stored hash.</summary>
    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations)) return false;
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[2]), iterations,
            HashAlgorithmName.SHA512, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>Password checks shared by HTTP and SMTP, with per-address lockout.</summary>
public sealed class Authenticator(MailStore store, ServerOptions options, SignInLog signIns, ILogger<Authenticator> log)
{
    private readonly ConcurrentDictionary<IPAddress, (int Count, DateTime Since)> _failures = new();
    private readonly ConcurrentDictionary<(IPAddress Address, string Name), int> _named = new();
    // ActiveSync sends the password on every request; remember good ones to avoid repeating PBKDF2.
    private readonly ConcurrentDictionary<string, DateTime> _verified = new(); // until when
    private readonly byte[] _cacheKey = RandomNumberGenerator.GetBytes(32);
    private readonly string _dummyHash = Passwords.Hash("timing-equalizer");
    // Failed web sign-ins by name, from wherever they came.
    private readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _guessed = new();
    private readonly SignInRules _programs = new([], options.Security.MailCountries, options.CountryDatabase, options.Security.MailBlockedCountries);

    /// <summary>Counts a wrong password or code against the account it was tried on.</summary>
    public void RecordGuess(string who)
    {
        if (_guessed.Count > 50_000) _guessed.Clear();
        _guessed.AddOrUpdate(who.Trim().ToLowerInvariant(), (1, DateTime.UtcNow), (_, g) =>
            DateTime.UtcNow - g.Since < TimeSpan.FromMinutes(options.Security.LockoutMinutes) ? (g.Count + 1, DateTime.UtcNow) : (1, DateTime.UtcNow));
    }

    /// <summary>
    /// Whether an account is closed to this address because it is being guessed at from many places, each of which
    /// stays under its own limit. Places it has been signed in to from are not affected, so that its owner is not
    /// shut out by someone else's guessing.
    /// </summary>
    public bool Guarded(string who, IPAddress address)
    {
        who = who.Trim().ToLowerInvariant();
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || store.IpRule(address) == true) return false;
        if (!_guessed.TryGetValue(who, out var g) || DateTime.UtcNow - g.Since >= TimeSpan.FromMinutes(options.Security.LockoutMinutes) ||
            g.Count < options.Security.MaxAuthFailures * 3) return false;
        var network = SignInLog.Network(address);
        return !store.SignIns(who).Any(s => IPAddress.TryParse(s.Address, out var known) && SignInLog.Network(known) == network);
    }

    /// <summary>True if this address has had too many recent failures.</summary>
    public bool IsLockedOut(IPAddress address)
    {
        if (store.IpRule(address) is { } allowed) return !allowed;
        return TooManyFailures(address);
    }

    /// <summary>Addresses with recent failed sign-ins, and whether that alone locks them out.</summary>
    public List<(IPAddress Address, int Failures, DateTime Last, bool Locked)> Failures() => _failures
        .Where(f => DateTime.UtcNow - f.Value.Since <= TimeSpan.FromMinutes(options.Security.LockoutMinutes))
        .Select(f => (f.Key, f.Value.Count, f.Value.Since, IsLockedOut(f.Key)))
        .OrderByDescending(f => f.Since).Take(500).ToList();

    /// <summary>Forgets the failures of an address.</summary>
    public void Unlock(IPAddress address)
    {
        var key = Counted(address);
        _failures.TryRemove(key, out _);
        foreach (var named in _named.Keys.Where(k => k.Address.Equals(key)).ToList()) _named.TryRemove(named, out _);
    }

    // One person usually has a whole /64 of IPv6 addresses to choose from, so those are counted as one.
    private static IPAddress Counted(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6) return address;
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes);
    }

    // Signing in forgives the failures made with that same name, and no others: someone with an account of
    // their own must not be able to start the count again between guesses at other people's passwords.
    private void Forgive(IPAddress address, string name)
    {
        var key = Counted(address);
        if (!_named.TryRemove((key, name.ToLowerInvariant()), out var own)) return;
        if (_failures.TryGetValue(key, out var all))
        {
            if (all.Count <= own) _failures.TryRemove(key, out _);
            else _failures.TryUpdate(key, (all.Count - own, all.Since), all);
        }
    }

    private bool TooManyFailures(IPAddress address)
    {
        address = Counted(address);
        if (!_failures.TryGetValue(address, out var f)) return false;
        if (DateTime.UtcNow - f.Since > TimeSpan.FromMinutes(options.Security.LockoutMinutes))
        {
            Unlock(address);
            return false;
        }
        return f.Count >= options.Security.MaxAuthFailures;
    }

    /// <summary>The mailbox for these credentials, or null.</summary>
    /// <param name="via">What to call the program in the log, where the protocol's name would mislead.</param>
    public User? Authenticate(string login, string password, IPAddress address, Protocol protocol, string? via = null)
    {
        var shownAs = via ?? protocol.ToString();
        if (IsLockedOut(address)) return null;
        var web = protocol == Protocol.Webmail;
        if (web && Guarded(login, address)) return null;
        // Webmail has its own country list; this one is for phones and mail programs.
        if (!web && !_programs.Allows(address) && store.IpRule(address) != true)
        {
            log.LogWarning("{Protocol} sign-in refused from {Address}: its country is not allowed", shownAs, address);
            return null;
        }
        var user = Check(login, password, address, protocol);
        if (user is not null)
        {
            log.LogDebug("{User} signed in over {Protocol} from {Address}", user.Email, shownAs, address);
            // Webmail is noted once the second factor has been given as well.
            if (protocol != Protocol.Webmail)
                signIns.Record(user.Email, address, protocol == Protocol.ActiveSync ? "a phone (ActiveSync)" : shownAs, web: false);
        }
        else
        {
            var shown = new string(login.Take(100).Where(c => !char.IsControl(c)).ToArray());
            log.LogWarning("Failed {Protocol} sign-in for {Login} from {Address}", shownAs, shown, address);
            if (web) RecordGuess(login);
            if (IsLockedOut(address)) log.LogWarning("{Address} is locked out after too many failed sign-ins", address);
        }
        return user;
    }

    private User? Check(string login, string password, IPAddress address, Protocol protocol)
    {
        // Clients may send "DOMAIN\user", "\user@domain" or a bare local part.
        var name = login[(login.LastIndexOf('\\') + 1)..];
        var user = name.Contains('@') ? store.FindUser(name)
            : options.Domains.Count > 0 ? store.FindUser($"{name}@{options.Domains[0]}") : null;

        if (user is not null && !user.Allows(protocol)) user = null;

        // App passwords work everywhere except the web pages, which have their own second factor.
        if (user is not null && protocol != Protocol.Webmail)
        {
            if (store.UseAppPassword(user.Id, password))
            {
                Forgive(address, user.Email);
                return user;
            }
            if (user.AppPasswordOnly)
            {
                RecordFailure(address, user.Email);
                return null;
            }
        }

        var cacheId = user is null ? "" : Convert.ToBase64String(
            HMACSHA256.HashData(_cacheKey, Encoding.UTF8.GetBytes($"{user.PasswordHash}\0{password}")));
        if (user is not null && _verified.TryGetValue(cacheId, out var until) && until > DateTime.UtcNow)
        {
            Forgive(address, user.Email);
            return user;
        }

        var right = user is { Directory: true }
            ? Ldap.Check(options.Ldap, user.Email, password, log)
            : Passwords.Verify(password, user?.PasswordHash ?? _dummyHash);
        if (right && user is not null)
        {
            if (_verified.Count > 10_000) _verified.Clear();
            // A password changed in the directory is not seen here, so those are only remembered briefly.
            _verified[cacheId] = user.Directory ? DateTime.UtcNow.AddMinutes(5) : DateTime.MaxValue;
            Forgive(address, user.Email);
            return user;
        }
        RecordFailure(address, user?.Email ?? name);
        return null;
    }

    /// <summary>Counts a failed sign-in step towards the lockout of an address.</summary>
    /// <param name="address">Where the attempt came from.</param>
    /// <param name="name">The sign-in name tried, if it was one a later success may forgive.</param>
    public void RecordFailure(IPAddress address, string? name = null)
    {
        address = Counted(address);
        if (_failures.Count > 100_000 || _named.Count > 100_000)
        {
            _failures.Clear();
            _named.Clear();
        }
        if (name is not null) _named.AddOrUpdate((address, name.ToLowerInvariant()), 1, (_, count) => count + 1);
        _failures.AddOrUpdate(address, (1, DateTime.UtcNow), (_, f) => (f.Count + 1, DateTime.UtcNow));
    }

    /// <summary>Signs in to the administration interface. Administrators are separate from mailboxes.</summary>
    public bool AuthenticateAdmin(string name, string password, IPAddress address)
    {
        if (IsLockedOut(address) || Guarded(SignInLog.Admin(name), address)) return false;
        var hash = store.AdminHash(name);
        if (Passwords.Verify(password, hash ?? _dummyHash) && hash is not null) return true;
        RecordFailure(address);
        RecordGuess(SignInLog.Admin(name));
        log.LogWarning("Failed administrator sign-in for {Admin} from {Address}", new string(name.Take(100).Where(c => !char.IsControl(c)).ToArray()), address);
        return false;
    }
}

