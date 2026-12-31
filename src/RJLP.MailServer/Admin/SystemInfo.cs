using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RJLP.MailServer.Admin;

/// <summary>The computer the server runs on, for the dashboard. What cannot be read is left out.</summary>
public static class SystemInfo
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static (string Url, IPAddress? Address, DateTime Until) _public = ("", null, DateTime.MinValue);

    public sealed record Report(double? Cpu, int Processors, long? MemoryTotal, long? MemoryUsed, long MemoryServer,
        string? PublicAddress, List<string> LocalAddresses, bool SameAddress, bool AsksPublicAddress, string DataFolder, string ProgramFolder);

    public static async Task<Report> ReadAsync(ServerOptions options, CancellationToken stop)
    {
        var cpu = CpuAsync(stop);
        var wan = PublicAsync(options.Monitoring.PublicAddressUrl, stop);
        var local = LocalAddresses();
        var memory = Memory();
        using var process = Process.GetCurrentProcess();
        var address = (await wan)?.ToString();
        return new Report(await cpu, Environment.ProcessorCount, memory?.Total, memory is { } m ? m.Total - m.Available : null,
            process.WorkingSet64, address, local, address is not null && local.Contains(address),
            options.Monitoring.PublicAddressUrl.Length > 0, Path.GetFullPath(options.DataDirectory),
            Path.GetFullPath(AppContext.BaseDirectory));
    }

    /// <summary>The share of all processors in use over a short moment, in percent.</summary>
    private static async Task<double?> CpuAsync(CancellationToken stop)
    {
        if (CpuTimes() is not { } before) return null;
        await Task.Delay(300, stop);
        if (CpuTimes() is not { } after || after.Total <= before.Total) return null;
        return Math.Round(Math.Clamp(100.0 * (1 - (double)(after.Idle - before.Idle) / (after.Total - before.Total)), 0, 100), 1);
    }

    private static (long Idle, long Total)? CpuTimes()
    {
        if (OperatingSystem.IsWindows())
            // Kernel time includes idle time.
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;
        if (!File.Exists("/proc/stat")) return null;
        var values = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(long.Parse).ToArray();
        return values.Length < 5 ? null : (values[3] + values[4], values.Sum());
    }

    private static (long Total, long Available)? Memory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? ((long)status.TotalPhysical, (long)status.AvailablePhysical) : null;
        }
        if (!File.Exists("/proc/meminfo")) return null;
        var lines = File.ReadAllLines("/proc/meminfo");
        long? Value(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ':', StringComparison.Ordinal)) is { } line &&
            long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out var kb) ? kb * 1024 : null;
        return Value("MemTotal") is { } total && Value("MemAvailable") is { } available ? (total, available) : null;
    }

    // The IPv4 addresses of the connections that lead somewhere; without any, of every connection.
    private static List<string> LocalAddresses()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties()).ToList();
        var routed = all.Where(p => p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any))).ToList();
        return (routed.Count > 0 ? routed : all).SelectMany(p => p.UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .Select(a => a.ToString()).Distinct().ToList();
    }

    // The address the internet sees, asked of an outside service and remembered for an hour.
    private static async Task<IPAddress?> PublicAsync(string url, CancellationToken stop)
    {
        if (url.Length == 0) return null;
        var known = _public;
        if (known.Url == url && known.Until > DateTime.UtcNow) return known.Address;
        IPAddress? found = null;
        try
        {
            if (IPAddress.TryParse((await Client.GetStringAsync(url, stop)).Trim(), out var address)) found = address;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException)
        {
            stop.ThrowIfCancellationRequested();
        }
        _public = (url, found, DateTime.UtcNow + (found is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1)));
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
