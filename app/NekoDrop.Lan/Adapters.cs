// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NekoDrop.Lan;

internal sealed record Adapter(string Name, IPAddress Address, IPAddress Mask, string Profile, string AirDropHint)
{
    private static uint Number(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    internal static bool IsLanHost(IPAddress address, IPAddress mask)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
            return false;

        uint ip = Number(address), hosts = ~Number(mask);
        // Require a contiguous subnet wholly inside one RFC 1918 allocation.
        if (hosts == uint.MaxValue || (hosts & (hosts + 1)) != 0) return false;
        uint host = ip & hosts;
        if (host == 0 || host == hosts) return false; // network or directed broadcast
        return ((ip & 0xff000000) == 0x0a000000 && hosts <= 0x00ffffff)
            || ((ip & 0xfff00000) == 0xac100000 && hosts <= 0x000fffff)
            || ((ip & 0xffff0000) == 0xc0a80000 && hosts <= 0x0000ffff);
    }

    public bool Allows(IPAddress remote) =>
        Profile == "Private" && IsLanHost(Address, Mask) && IsLanHost(remote, Mask)
        && !remote.Equals(Address) && ((Number(remote) ^ Number(Address)) & Number(Mask)) == 0;
}

internal static class Adapters
{
    public static Adapter[] List()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var profiles = Profiles();
        var result = new List<Adapter>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !nic.Supports(NetworkInterfaceComponent.IPv4)
                || nic.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx
                    or NetworkInterfaceType.FastEthernetT)) continue;
            try
            {
                var properties = nic.GetIPProperties();
                int index = properties.GetIPv4Properties().Index;
                if (profiles != null && !profiles.ContainsKey(index)) continue;
                string profile = profiles?[index] ?? "Unknown";
                string hint = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                    ? WiFiHint(nic.Id) : "AirDrop requires Wi-Fi.";
                foreach (var ip in properties.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork
                        && ip.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred
                        && Adapter.IsLanHost(ip.Address, ip.IPv4Mask))
                        result.Add(new Adapter(nic.Name, ip.Address, ip.IPv4Mask, profile, hint));
                }
            }
            catch (NetworkInformationException) { /* Adapter disappeared during enumeration. */ }
        }
        return result.OrderByDescending(a => a.Profile == "Private").ThenBy(a => a.Name).ToArray();
    }

    // SWbem can marshal CIM integer values as different VARIANT widths. In
    // particular, neither a null nor a boolean should become a valid category.
    internal static int CimNumber(object? value) =>
        int.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : -1;

    [SupportedOSPlatform("windows")]
    private static Dictionary<int, string>? Profiles()
    {
        // The same local CIM provider used by Get-NetConnectionProfile. Match by
        // numeric interface index, never by a network name or address range.
        var hardware = new Dictionary<int, string>();
        var seen = new HashSet<int>();
        try
        {
            dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
            dynamic service = locator.ConnectServer(".", @"root\StandardCimv2");
            // TAPs, tunnels and virtual switches can present as ordinary Ethernet.
            foreach (dynamic row in service.ExecQuery(
                "SELECT InterfaceIndex FROM MSFT_NetAdapter WHERE HardwareInterface = TRUE AND Virtual = FALSE"))
            {
                int id = CimNumber((object?)row.Properties_.Item("InterfaceIndex").Value);
                if (id > 0) hardware[id] = "Unknown";
            }
            foreach (dynamic row in service.ExecQuery("SELECT InterfaceIndex, NetworkCategory FROM MSFT_NetConnectionProfile"))
            {
                int id = CimNumber((object?)row.Properties_.Item("InterfaceIndex").Value);
                if (!hardware.ContainsKey(id)) continue;
                int category = CimNumber((object?)row.Properties_.Item("NetworkCategory").Value);
                hardware[id] = !seen.Add(id) ? "Unknown" : category switch
                {
                    0 => "Public", 1 => "Private", 2 => "Domain", _ => "Unknown"
                };
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or TypeLoadException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null; // An incomplete snapshot must never authorize a listener.
        }
        return hardware;
    }

    [SupportedOSPlatform("windows")]
    private static string WiFiHint(string id)
    {
        if (Guid.TryParse(id, out var guid))
        {
            try
            {
                const string network = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
                using var connection = Registry.LocalMachine.OpenSubKey($@"{network}\{guid:B}\Connection");
                // Discard the device instance suffix (possibly a serial number).
                if (connection?.GetValue("PnpInstanceID") is string instance
                    && instance.Split('\\', 3) is [var bus, var model, _]
                    && CatalogFamily($@"{bus}\{model}") is string family)
                    return $"AirDrop catalog match: {family}. Compatibility unverified.";
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            { /* Optional diagnostic only. */ }
        }
        return "AirDrop compatibility unknown.";
    }

    private static readonly Lazy<JsonElement> Bindings = new(() =>
    {
        using var stream = typeof(Adapters).Assembly.GetManifestResourceStream("catalog.json")
            ?? throw new InvalidOperationException("Missing radio catalog.");
        using var catalog = JsonDocument.Parse(stream);
        return catalog.RootElement.GetProperty("bindings").Clone();
    });

    internal static string? CatalogFamily(string hardwareId)
    {
        // Follow sdk/radio/catalog.json board and USB interface restrictions.
        var id = hardwareId.ToUpperInvariant();
        bool pci = id.StartsWith(@"PCI\", StringComparison.Ordinal);
        var match = Regex.Match(id, pci
            ? @"\APCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})(?:&SUBSYS_([0-9A-F]{8}))?(?:&REV_[0-9A-F]{2})?\z"
            : @"\AUSB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&REV_[0-9A-F]{4})?(?:&MI_([0-9A-F]{2}))?\z");
        if (!match.Success) return null;
        string key = $"{id[..3]}:{match.Groups[1].Value}:{match.Groups[2].Value}";
        string suffix = match.Groups[3].Value;
        if (!Bindings.Value.TryGetProperty(key, out var row)) return null;
        if (row.TryGetProperty("mi", out var mi) && mi.GetString() != suffix) return null;
        if (row.TryGetProperty("verifiedBoards", out var verified))
            return verified.TryGetProperty(suffix, out var board) ? board.GetString() : null;
        if (row.TryGetProperty("boards", out var boards) && boards.TryGetProperty(suffix, out var specific))
            return specific.GetString();
        return row.GetProperty("family").GetString();
    }
}
