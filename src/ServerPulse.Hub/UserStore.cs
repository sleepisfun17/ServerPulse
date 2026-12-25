using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerPulse.Hub;

/// <summary>Dashboard accounts in <c>data/users.json</c>: one or more administrators and any number of read-only viewers.</summary>
internal sealed class UserStore
{
    public const string Admin = "admin";
    public const string Viewer = "viewer";
    public const int MinimumPasswordLength = 10;
    private const int Iterations = 210_000;
    private static readonly string DummyHash = HashPassword("not-a-real-password");
    private readonly object _gate = new();
    private readonly string? _path;
    // A Hub without saved accounts is new: viewing needs a sign-in until an administrator decides otherwise.
    private bool _requireViewerLogin = true;
    private readonly List<UserEntry> _users = [];

    public UserStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path))
            return;
        var file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.UsersFile)
            ?? throw new InvalidDataException("data/users.json is empty.");
        _requireViewerLogin = file.RequireViewerLogin ?? true;
        _users.AddRange(file.Users ?? []);
    }

    public bool HasAdmin
    {
        get { lock (_gate) return _users.Any(user => user.Role == Admin); }
    }

    public bool RequireViewerLogin
    {
        get { lock (_gate) return _requireViewerLogin; }
    }

    public IReadOnlyList<UserSummary> List()
    {
        lock (_gate)
            return _users.OrderBy(user => user.Role).ThenBy(user => user.Name, StringComparer.OrdinalIgnoreCase)
                .Select(user => new UserSummary(user.Name, user.Role)).ToArray();
    }

    /// <summary>The role of a user that still exists, so a removed account stops working at once.</summary>
    public string? RoleOf(string name)
    {
        lock (_gate)
            return _users.FirstOrDefault(user => user.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Role;
    }

    public UserEntry? Verify(string name, string password)
    {
        UserEntry? user;
        lock (_gate)
            user = _users.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        // An unknown name costs the same as a wrong password.
        var matches = VerifyHash(password, user?.Hash ?? DummyHash);
        return matches ? user : null;
    }

    /// <summary>Changes whenever the password does, so a session signed in with the old one can be told apart.</summary>
    public string? StampOf(string name)
    {
        lock (_gate)
            return _users.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } user
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Hash)), 0, 12)
                : null;
    }

    public string? Add(string name, string password, string role)
    {
        if (ValidateName(name) is { } nameError)
            return nameError;
        if (ValidatePassword(password) is { } passwordError)
            return passwordError;
        if (role is not (Admin or Viewer))
            return "The role must be admin or viewer.";
        lock (_gate)
        {
            if (_users.Any(user => user.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return "That name is already used.";
            _users.Add(new UserEntry(name, role, HashPassword(password)));
            Save();
        }
        return null;
    }

    public string? ChangePassword(string name, string password)
    {
        if (ValidatePassword(password) is { } error)
            return error;
        lock (_gate)
        {
            var index = _users.FindIndex(user => user.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return "That account does not exist.";
            _users[index] = _users[index] with { Hash = HashPassword(password) };
            Save();
        }
        return null;
    }

    public string? Remove(string name)
    {
        lock (_gate)
        {
            var index = _users.FindIndex(user => user.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return "That account does not exist.";
            if (_users[index].Role == Admin && _users.Count(user => user.Role == Admin) == 1)
                return "The last administrator cannot be removed.";
            _users.RemoveAt(index);
            Save();
        }
        return null;
    }

    public void SetRequireViewerLogin(bool value)
    {
        lock (_gate)
        {
            _requireViewerLogin = value;
            Save();
        }
    }

    /// <summary>Removes every administrator, so the next start asks for a new one. Used by the reset-admin command.</summary>
    public static int ResetAdmins(string path)
    {
        if (!File.Exists(path))
            return 0;
        var store = new UserStore(path);
        int removed;
        lock (store._gate)
        {
            removed = store._users.RemoveAll(user => user.Role == Admin);
            store.Save();
        }
        return removed;
    }

    public static string? ValidateName(string? name) =>
        name is { Length: >= 1 and <= 32 } && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? null : "Use 1-32 letters, digits, dots, hyphens or underscores for the name.";

    public static string? ValidatePassword(string? password) =>
        password is { Length: >= MinimumPasswordLength and <= 128 }
            ? null : $"Use a password of {MinimumPasswordLength}-128 characters.";

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyHash(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts is not ["pbkdf2-sha256", var iterationText, var saltText, var hashText] || !int.TryParse(iterationText, out var iterations)
            || iterations is < 1 or > 5_000_000)
            return false;
        try
        {
            var expected = Convert.FromBase64String(hashText);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Convert.FromBase64String(saltText), iterations,
                HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void Save()
    {
        if (_path is null)
            return;
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(new UsersFile(1, _requireViewerLogin, [.. _users]), HubJson.Context.UsersFile);
        var temporary = _path + ".tmp";
        // Password hashes are as sensitive as the key: restrict the file before any content is written.
        File.WriteAllBytes(temporary, []);
        HubCertificate.Restrict(temporary);
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, overwrite: true);
    }
}

internal sealed record UserEntry(string Name, string Role, string Hash);

internal sealed record UserSummary(string Name, string Role);

internal sealed record UsersFile(int Version, bool? RequireViewerLogin, UserEntry[]? Users);

/// <summary>Slows down password guessing: too many failures for one address or one account lock it out for a while.</summary>
internal sealed class LoginThrottle(TimeProvider clock)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.OrdinalIgnoreCase);

    public bool IsBlocked(params string[] keys)
    {
        lock (_gate)
            return keys.Any(key => Recent(key).Count >= MaxFailures);
    }

    public void Fail(params string[] keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
                Recent(key).Add(clock.GetUtcNow());
            if (_failures.Count > 2000)
            {
                foreach (var stale in _failures.Where(entry => entry.Value.Count == 0).Select(entry => entry.Key).ToArray())
                    _failures.Remove(stale);
            }
        }
    }

    public void Succeed(params string[] keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
                _failures.Remove(key);
        }
    }

    private List<DateTimeOffset> Recent(string key)
    {
        if (!_failures.TryGetValue(key, out var list))
            _failures[key] = list = [];
        var cutoff = clock.GetUtcNow() - Window;
        list.RemoveAll(time => time < cutoff);
        return list;
    }
}

/// <summary>
/// The one-time code that lets the first administrator be created. It is written to <c>data/setup-code.txt</c>, which only
/// administrators of the Hub computer can read, so someone else on the network cannot claim the Hub first.
/// </summary>
internal sealed class SetupCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly object _gate = new();
    private string? _code;

    public string? Current
    {
        get { lock (_gate) return _code; }
    }

    public string Issue(string? path)
    {
        var characters = new char[12];
        for (var index = 0; index < characters.Length; index++)
            characters[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        var text = $"{new string(characters, 0, 4)}-{new string(characters, 4, 4)}-{new string(characters, 8, 4)}";
        lock (_gate)
            _code = text;
        if (path is not null)
            InstallCode.Write(path, text);
        return text;
    }

    public bool Matches(string? supplied)
    {
        lock (_gate)
        {
            if (_code is null || supplied is null)
                return false;
            var cleaned = supplied.Trim().ToUpperInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(_code), Encoding.UTF8.GetBytes(cleaned));
        }
    }

    public void Consume(string? path)
    {
        lock (_gate)
            _code = null;
        if (path is not null && File.Exists(path))
            File.Delete(path);
    }
}