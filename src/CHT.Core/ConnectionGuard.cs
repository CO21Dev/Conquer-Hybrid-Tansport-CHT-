using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace CHT;

/// <summary>
/// Decides whether a new connection may in: total and per-address limits, a per-minute rate with a temporary block,
/// and exemptions for this PC, the LAN and trusted addresses. From CO2.1's BruteforceProtection, TrustedIps and
/// NetworkServer.CountIp, as one instance per server instead of statics.
/// </summary>
public sealed class ConnectionGuard : IDisposable
{
    private readonly ChtServerOptions _options;
    private readonly ConcurrentDictionary<string, int> _open = new();
    private readonly ConcurrentDictionary<string, long> _blockedUntil = new();
    private ConcurrentDictionary<string, int> _recent = new();
    private readonly Timer _minuteTimer;
    private volatile (uint Network, uint Mask)[] _trusted = Array.Empty<(uint, uint)>();
    private int _total;

    internal ConnectionGuard(ChtServerOptions options)
    {
        _options = options;
        _minuteTimer = new Timer(_ => NewMinute(), null, 60_000, 60_000);
    }

    /// <summary>Raised when an address is refused or blocked: the address and why.</summary>
    public event Action<string, string>? Limited;

    /// <summary>
    /// Sets the trusted addresses: a comma list of IPv4 addresses or ranges such as 100.64.0.0/10. They skip every
    /// limit, like the LAN. Returns the entries that could not be read.
    /// </summary>
    public IReadOnlyList<string> SetTrusted(string? list)
    {
        var bad = new List<string>();
        var ranges = new List<(uint, uint)>();
        foreach (var raw in (list ?? "").Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var text = raw.Trim();
            if (TryParseRange(text, out var range)) ranges.Add(range);
            else bad.Add(text);
        }
        _trusted = ranges.ToArray();
        return bad;
    }

    /// <summary>True for this PC, private LAN addresses (when exempt) and trusted addresses.</summary>
    public bool IsExempt(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IsTrusted(address)) return true;
        if (!_options.ExemptLocalAndLan) return false;
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>True while <paramref name="address"/> is blocked for making too many connections.</summary>
    public bool IsBlocked(IPAddress address) =>
        _blockedUntil.TryGetValue(Key(address), out var until) && until > Environment.TickCount64;

    /// <summary>Lifts a block early.</summary>
    public void Unblock(IPAddress address) => _blockedUntil.TryRemove(Key(address), out _);

    /// <summary>Connections open now from <paramref name="address"/> (exempt addresses are not counted).</summary>
    public int OpenFrom(IPAddress address) => _open.TryGetValue(Key(address), out var n) ? n : 0;

    /// <summary>
    /// Checks and counts a new connection. On success <paramref name="countedKey"/> is what to give back with
    /// <see cref="Release"/> when it closes (null when nothing per-address was counted).
    /// </summary>
    internal bool TryAdmit(IPEndPoint remote, out string? countedKey, out bool countedTotal)
    {
        countedKey = null;
        countedTotal = false;
        if (_options.MaxConnections > 0)
        {
            if (Interlocked.Increment(ref _total) > _options.MaxConnections)
            {
                Interlocked.Decrement(ref _total);
                Note(remote.Address.ToString(), "the server already has " + _options.MaxConnections + " connections open");
                return false;
            }
            countedTotal = true;
        }
        if (IsExempt(remote.Address))
            return true;

        var key = Key(remote.Address);
        if (IsBlocked(remote.Address))
            return Refuse(ref countedTotal, null);

        if (_options.MaxConnectionsPerMinute > 0)
        {
            var recent = _recent; //taken once: NewMinute replaces it
            if (recent.AddOrUpdate(key, 1, (_, n) => n + 1) > _options.MaxConnectionsPerMinute)
            {
                if (_blockedUntil.TryAdd(key, Environment.TickCount64 + (long)_options.BlockDuration.TotalMilliseconds))
                    Note(key, "more than " + _options.MaxConnectionsPerMinute + " connections in a minute; blocked for " + _options.BlockDuration.TotalMinutes + " minutes");
                recent.TryRemove(key, out _);
                return Refuse(ref countedTotal, null);
            }
        }

        if (_options.MaxOpenPerIp > 0)
        {
            var open = _open.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (open > _options.MaxOpenPerIp)
            {
                ReleaseKey(key);
                if (open == _options.MaxOpenPerIp + 1)
                    Note(key, "already has " + _options.MaxOpenPerIp + " connections open");
                return Refuse(ref countedTotal, null);
            }
            countedKey = key;
        }
        return true;
    }

    /// <summary>Gives back what <see cref="TryAdmit"/> counted.</summary>
    internal void Release(string? countedKey, bool countedTotal)
    {
        if (countedTotal) Interlocked.Decrement(ref _total);
        if (countedKey != null) ReleaseKey(countedKey);
    }

    private bool Refuse(ref bool countedTotal, string? countedKey)
    {
        Release(countedKey, countedTotal);
        countedTotal = false;
        return false;
    }

    //Lock-free "decrement and drop at 0" (CO2.1 Rev 97).
    private void ReleaseKey(string key)
    {
        while (true)
        {
            if (!_open.TryGetValue(key, out var n)) return;
            if (n <= 1)
            {
                if (_open.TryRemove(new KeyValuePair<string, int>(key, n))) return;
            }
            else if (_open.TryUpdate(key, n - 1, n)) return;
        }
    }

    private void Note(string address, string why)
    {
        _options.Log.Event(_options.Name + ": " + address + " refused: " + why + ".");
        try { Limited?.Invoke(address, why); }
        catch (Exception e) { _options.Log.Error("ERROR IN Limited HANDLER ON " + _options.Name, e); }
    }

    private void NewMinute()
    {
        _recent = new ConcurrentDictionary<string, int>();
        var now = Environment.TickCount64;
        foreach (var blocked in _blockedUntil)
            if (blocked.Value <= now)
                _blockedUntil.TryRemove(blocked);
    }

    private bool IsTrusted(IPAddress address)
    {
        var ranges = _trusted;
        if (ranges.Length == 0 || address.AddressFamily != AddressFamily.InterNetwork) return false;
        var value = ToUint(address);
        foreach (var (network, mask) in ranges)
            if ((value & mask) == network) return true;
        return false;
    }

    private static bool TryParseRange(string text, out (uint Network, uint Mask) range)
    {
        range = default;
        var slash = text.IndexOf('/');
        var bits = 32;
        var addressText = slash < 0 ? text : text[..slash];
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], out bits) || bits < 8 || bits > 32))
            return false; //wider than /8 would trust a large part of the internet
        if (!IPAddress.TryParse(addressText, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var mask = bits == 32 ? 0xFFFFFFFFu : ~(0xFFFFFFFFu >> bits);
        range = (ToUint(address) & mask, mask);
        return true;
    }

    private static uint ToUint(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static string Key(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    /// <inheritdoc />
    public void Dispose() => _minuteTimer.Dispose();
}
