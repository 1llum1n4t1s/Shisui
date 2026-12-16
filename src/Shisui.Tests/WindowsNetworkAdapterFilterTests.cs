using System.Net.NetworkInformation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shisui.Core.Services.Windows;

namespace Shisui.Tests;

[TestClass]
public class WindowsNetworkAdapterFilterTests
{
    // 実機 (Windows 10.0.26200、2026-07-03) の NetworkInterface.GetAllNetworkInterfaces() 出力から採取。
    // (Description, Type, Status) の組。ncpa.cpl に見える本物は先頭 4 件のみで、残りは全部ノイズ。
    private static readonly (string Desc, NetworkInterfaceType Type, OperationalStatus Status)[] RealMachineSample =
    [
        // ── ncpa.cpl に表示される本物のアダプタ (これらだけ残ってほしい) ──
        ("Realtek Gaming 2.5GbE Family Controller", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller #2", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("RZ616 Wi-Fi 6E 160MHz", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("Bluetooth Device (Personal Area Network)", NetworkInterfaceType.Ethernet, OperationalStatus.Down),

        // ── Wi-Fi Direct 仮想アダプタ (除外したい) ──
        ("Microsoft Wi-Fi Direct Virtual Adapter", NetworkInterfaceType.Wireless80211, OperationalStatus.Down),
        ("Microsoft Wi-Fi Direct Virtual Adapter #2", NetworkInterfaceType.Wireless80211, OperationalStatus.Down),

        // ── Loopback / Tunnel (除外したい) ──
        ("Software Loopback Interface 1", NetworkInterfaceType.Loopback, OperationalStatus.Up),
        ("Microsoft Teredo Tunneling Adapter", NetworkInterfaceType.Tunnel, OperationalStatus.Up),
        ("Microsoft IP-HTTPS Platform Adapter", NetworkInterfaceType.Tunnel, OperationalStatus.NotPresent),
        ("Microsoft 6to4 Adapter", NetworkInterfaceType.Tunnel, OperationalStatus.NotPresent),

        // ── NotPresent な疑似デバイス (除外したい) ──
        ("Microsoft Kernel Debug Network Adapter", NetworkInterfaceType.Ethernet, OperationalStatus.NotPresent),

        // ── NDIS フィルタ / バインディングの子インターフェイス (除外したい) ──
        ("Realtek Gaming 2.5GbE Family Controller #2-WFP Native MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller #2-QoS Packet Scheduler-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller #2-WFP 802.3 MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller-WFP Native MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller-QoS Packet Scheduler-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("Realtek Gaming 2.5GbE Family Controller-WFP 802.3 MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Ethernet, OperationalStatus.Down),
        ("RZ616 Wi-Fi 6E 160MHz-WFP Native MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("RZ616 Wi-Fi 6E 160MHz-Virtual WiFi Filter Driver-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("RZ616 Wi-Fi 6E 160MHz-Native WiFi Filter Driver-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("RZ616 Wi-Fi 6E 160MHz-QoS Packet Scheduler-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("RZ616 Wi-Fi 6E 160MHz-WFP 802.3 MAC Layer LightWeight Filter-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Up),
        ("Microsoft Wi-Fi Direct Virtual Adapter-QoS Packet Scheduler-0000", NetworkInterfaceType.Wireless80211, OperationalStatus.Down),
    ];

    private static IReadOnlyList<string> AllDescriptions => RealMachineSample.Select(x => x.Desc).ToList();

    [TestMethod]
    public void RealMachineSample_KeepsExactlyTheFourNcpaAdapters()
    {
        var kept = RealMachineSample
            .Where(x => WindowsNetworkAdapterFilter.IsUserConfigurable(x.Desc, x.Type, x.Status, AllDescriptions))
            .Select(x => x.Desc)
            .ToList();

        CollectionAssert.AreEquivalent(new[]
        {
            "Realtek Gaming 2.5GbE Family Controller",
            "Realtek Gaming 2.5GbE Family Controller #2",
            "RZ616 Wi-Fi 6E 160MHz",
            "Bluetooth Device (Personal Area Network)",
        }, kept);
    }

    [TestMethod]
    public void VpnTapAdapter_IsKept()
    {
        // OpenVPN 等の TAP 仮想アダプタは本物の設定対象として残す (ncpa.cpl にも表示される)。
        string[] all = ["TAP-Windows Adapter V9"];
        Assert.IsTrue(WindowsNetworkAdapterFilter.IsUserConfigurable(
            "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, OperationalStatus.Down, all));
    }

    [TestMethod]
    public void HyperVVirtualAdapter_IsKept()
    {
        string[] all = ["Hyper-V Virtual Ethernet Adapter"];
        Assert.IsTrue(WindowsNetworkAdapterFilter.IsUserConfigurable(
            "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, OperationalStatus.Up, all));
    }

    [TestMethod]
    public void WanMiniport_IsExcluded()
    {
        // 実機確認 (2026-07-08、別 PC): WAN Miniport (IP) / (IPv6) / (Network Monitor) は
        // Ethernet タイプ・Up 状態で報告され、種別判定をすり抜けてドロップダウンに
        // 「ローカル エリア接続* 6〜8」として混入していた。ncpa.cpl 非表示の Windows 標準
        // 仮想デバイスなので除外する。
        string[] wanMiniports =
        [
            "WAN Miniport (IP)",
            "WAN Miniport (IPv6)",
            "WAN Miniport (Network Monitor)",
            "WAN Miniport (SSTP)",
            "WAN Miniport (PPTP)",
            "WAN Miniport (PPPOE)",
            "WAN Miniport (L2TP)",
            "WAN Miniport (IKEv2)",
        ];

        foreach (var desc in wanMiniports)
        {
            Assert.IsFalse(WindowsNetworkAdapterFilter.IsUserConfigurable(
                desc, NetworkInterfaceType.Ethernet, OperationalStatus.Up, wanMiniports),
                $"{desc} は除外されるべき");
        }
    }
}
