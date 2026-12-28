using System.Net;
using System.Net.Sockets;

namespace AIDashboards.Web.Services;

/// <summary>Too many tries are waiting already, so this one was refused without looking at the password.</summary>
public sealed class TooManyTriesException() : Exception("Too many tries at the same time. Wait a minute and try again.");

/// <summary>
/// Failed tries slow down the next one: for the same name from the same address after three, and for any name from that address
/// after twenty. Somebody guessing on one computer does not delay the real person on another.
/// </summary>
public sealed class LoginThrottle(TimeProvider? clock = null, Func<TimeSpan, Task>? wait = null)
{
    private sealed class Gate
    {
        public readonly SemaphoreSlim One = new(1, 1);
        public readonly Dictionary<string, Gate> Names = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Tries running or waiting now.</summary>
        public int InUse;
        private int _failures;
        private DateTimeOffset _since;

        public int Failures(DateTimeOffset now) => now - _since < Forget ? _failures : 0;

        public void Failed(DateTimeOffset now)
        {
            if (now - _since >= Forget) (_failures, _since) = (0, now);
            _failures++;
        }

        public void Clear() => _failures = 0;
    }

    public const int FreeForName = 3, FreeForAddress = 20, MostWaitingForName = 3, MostWaitingForAddress = 20;
    private const int MostAddresses = 1000, MostNames = 100;
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<TimeSpan, Task> _wait = wait ?? Task.Delay;
    private readonly Dictionary<string, Gate> _addresses = [];

    /// <summary>One name for each computer. A computer can pick any IPv6 address in its own network, so that network counts as one.</summary>
    public static string AddressOf(IPAddress? address)
    {
        if (address is null) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        // Link-local addresses all start the same, and belong to different computers.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && !IPAddress.IsLoopback(address)
            ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8))
            : address.ToString();
    }

    private static TimeSpan Delay(int failures, int free) =>
        failures < free ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures - free + 1, 5)));

    // Made-up names and addresses must not fill the memory: past the limit they share one gate.
    private static Gate Find(Dictionary<string, Gate> gates, string key, int most, DateTimeOffset now)
    {
        if (gates.TryGetValue(key, out var gate)) return gate;
        if (gates.Count >= most)
        {
            foreach (var (old, idle) in gates.ToList())
                if (idle.InUse == 0 && idle.Failures(now) == 0) gates.Remove(old);
            if (gates.Count >= most) key = "";
        }
        return gates.TryGetValue(key, out gate) ? gate : gates[key] = new Gate();
    }

    public async Task<bool> TryAsync(string name, string address, Func<Task<bool>> check)
    {
        Gate from, pair;
        lock (_addresses)
        {
            var now = _clock.GetUtcNow();
            from = Find(_addresses, address, MostAddresses, now);
            pair = Find(from.Names, name, MostNames, now);
            if (from.InUse >= MostWaitingForAddress || pair.InUse >= MostWaitingForName) throw new TooManyTriesException();
            from.InUse++;
            pair.InUse++;
        }
        await pair.One.WaitAsync();
        try
        {
            TimeSpan delay;
            lock (_addresses)
            {
                var now = _clock.GetUtcNow();
                var (forName, forAddress) = (Delay(pair.Failures(now), FreeForName), Delay(from.Failures(now), FreeForAddress));
                delay = forName > forAddress ? forName : forAddress;
            }
            if (delay > TimeSpan.Zero) await _wait(delay);
            var ok = await check();
            lock (_addresses)
            {
                // The address keeps its count: somebody with an account of their own must not be able to clear it.
                if (ok) pair.Clear();
                else
                {
                    pair.Failed(_clock.GetUtcNow());
                    from.Failed(_clock.GetUtcNow());
                }
            }
            return ok;
        }
        finally
        {
            pair.One.Release();
            lock (_addresses)
            {
                from.InUse--;
                pair.InUse--;
            }
        }
    }
}
