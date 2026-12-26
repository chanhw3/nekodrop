// SPDX-License-Identifier: GPL-2.0-only
using System.Net;

namespace NekoDrop.Lan;

internal static class AdapterTests
{
    public static void Run()
    {
        static Adapter Make(string address, string mask) =>
            new("test", IPAddress.Parse(address), IPAddress.Parse(mask), "Private", "");
        static void Check(Adapter adapter, string address, bool expected)
        {
            if (adapter.Allows(IPAddress.Parse(address)) != expected)
                throw new Exception($"Unexpected access for {address} on {adapter}");
        }

        var lan = Make("192.168.1.70", "255.255.255.192");
        Check(lan, "192.168.1.65", true);
        Check(lan, "192.168.1.126", true);
        foreach (string address in new[] { "192.168.1.70", "192.168.1.64", "192.168.1.127",
            "192.168.1.128", "192.168.2.65", "127.0.0.1", "169.254.1.1", "224.0.0.1",
            "255.255.255.255", "0.0.0.0", "8.8.8.8", "::1", "::ffff:192.168.1.65" })
            Check(lan, address, false);
        foreach (string profile in new[] { "Public", "Domain", "Unknown" })
            Check(lan with { Profile = profile }, "192.168.1.65", false);
        Check(Make("10.0.1.1", "255.0.0.0"), "10.254.0.255", true);
        Check(Make("172.16.1.1", "255.240.0.0"), "172.31.255.254", true);
        Check(Make("172.32.1.1", "255.255.0.0"), "172.32.1.4", false);
        Check(Make("172.15.1.1", "255.255.0.0"), "172.15.1.4", false);
        Check(Make("192.168.1.0", "255.255.255.0"), "192.168.1.65", false);
        foreach (string mask in new[] { "0.0.0.0", "255.0.0.0", "255.0.255.0", "255.255.255.254",
            "255.255.255.255", "ffff::" })
            Check(Make("192.168.1.70", mask), "192.168.1.71", false);

        foreach (object value in new object[] { (byte)1, (ushort)1, 1, 1u, 1L, "1" })
            if (Adapters.CimNumber(value) != 1) throw new Exception("Expected numeric WMI value");
        foreach (object? value in new object?[] { null, DBNull.Value, true, "Private", uint.MaxValue })
            if (Adapters.CimNumber(value) != -1) throw new Exception("Expected unknown WMI value");

        static void Match(string id, string? expected)
        {
            if (Adapters.CatalogFamily(id) != expected)
                throw new Exception($"Unexpected radio catalog result for {id}");
        }
        Match(@"pci\ven_8086&dev_2723&subsys_00018086&rev_01", "AX200");
        Match(@"PCI\VEN_8086&DEV_7740&SUBSYS_00E08086", "BE201 (FM)");
        Match(@"PCI\VEN_17CB&DEV_1107&SUBSYS_80001EAC", "WCN7850 (FastConnect 7800)");
        Match(@"PCI\VEN_17CB&DEV_1107&SUBSYS_01234567", null);
        Match(@"PCI\VEN_17CB&DEV_1107", null);
        Match(@"USB\VID_0BDA&PID_C820&REV_0200&MI_02", "Realtek RTL8821CU (USB, experimental)");
        Match(@"USB\VID_0BDA&PID_C820&MI_00", null);
        Match(@"USB\VID_0BDA&PID_C820", null);
        Match(@"PCI\VEN_8086&DEV_2723\instance", null);
        Match(@"PCI\VEN_FFFF&DEV_FFFF", null);
    }
}
