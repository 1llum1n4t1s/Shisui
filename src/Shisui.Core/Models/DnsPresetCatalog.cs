using System.Net;

namespace Shisui.Core.Models;

/// <summary>
/// 既定で選択できる DNS プロバイダのプリセット一覧。
/// IP アドレスは各プロバイダの公式発表値 (Cloudflare 1.1.1.1 for Families / Google Public DNS / Quad9 /
/// NextDNS Linked IP)。DoH/DoT のホスト名も同様に公式発表値 (Cloudflare は標準/Security/Family でホスト名が
/// 異なる点に注意。security./family. サブドメインを標準の cloudflare-dns.com と取り違えるとフィルタが効かない
/// 接続になってしまう。https://developers.cloudflare.com/1.1.1.1/setup/ および
/// https://developers.cloudflare.com/1.1.1.1/encryption/dns-over-tls/ で確認)。
/// </summary>
public static class DnsPresetCatalog
{
    public static readonly DnsProviderPreset CloudflareStandard = new(
        "cloudflare-standard",
        "Cloudflare (標準)",
        "フィルターなし",
        new DnsServerSet("1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001"),
        DohTemplate: "https://cloudflare-dns.com/dns-query",
        DotHost: "cloudflare-dns.com");

    public static readonly DnsProviderPreset CloudflareMalwareBlock = new(
        "cloudflare-malware",
        "Cloudflare (マルウェアブロック)",
        "マルウェア配布サイトをブロック",
        new DnsServerSet("1.1.1.2", "1.0.0.2", "2606:4700:4700::1112", "2606:4700:4700::1002"),
        DohTemplate: "https://security.cloudflare-dns.com/dns-query",
        DotHost: "security.cloudflare-dns.com");

    public static readonly DnsProviderPreset CloudflareMalwareAdultBlock = new(
        "cloudflare-malware-adult",
        "Cloudflare (マルウェア + アダルトブロック)",
        "マルウェア・アダルトサイトをブロック",
        new DnsServerSet("1.1.1.3", "1.0.0.3", "2606:4700:4700::1113", "2606:4700:4700::1003"),
        DohTemplate: "https://family.cloudflare-dns.com/dns-query",
        DotHost: "family.cloudflare-dns.com");

    public static readonly DnsProviderPreset GooglePublicDns = new(
        "google-public-dns",
        "Google Public DNS",
        "Google が提供するパブリック DNS",
        new DnsServerSet("8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844"),
        DohTemplate: "https://dns.google/dns-query",
        DotHost: "dns.google");

    /// <summary>
    /// Quad9 (標準/セキュア構成)。マルウェア・フィッシングブロックとDNSSEC検証が既定で有効。
    /// https://quad9.net/service/service-addresses-and-features/ で確認済み。
    /// </summary>
    public static readonly DnsProviderPreset Quad9 = new(
        "quad9",
        "Quad9",
        "マルウェア・フィッシングをブロック。DNSSEC 対応",
        new DnsServerSet("9.9.9.9", "149.112.112.112", "2620:fe::fe", "2620:fe::9"),
        DohTemplate: "https://dns.quad9.net/dns-query",
        DotHost: "dns.quad9.net");

    /// <summary>
    /// NextDNS。この固定値は設定 ID を指定しない「Linked IP」構成で、フィルタリング内容は NextDNS 側の
    /// ダッシュボードで「現在の IP をこの設定にリンク」して決まる。設定 ID を指定した構成は
    /// <see cref="Resolve"/> が組み立てる (一覧の選択状態と保存 Id はこのプリセットのまま)。
    /// </summary>
    public static readonly DnsProviderPreset NextDns = new(
        "nextdns",
        "NextDNS",
        "設定 ID を指定するか、空欄なら NextDNS 側で現在の IP をリンクしてください",
        new DnsServerSet("45.90.28.0", "45.90.30.0", "2a07:a8c0::", "2a07:a8c1::"));

    /// <summary>NextDNS の DoH テンプレートの共通部分。</summary>
    public const string NextDnsDohPrefix = "https://dns.nextdns.io/";

    /// <summary>
    /// NextDNS の設定 ID (16 進 6 文字) を小文字にそろえる。空欄は指定なし (<paramref name="id"/> が null) で
    /// true、形式が違えば false。ホスト名・URL・コマンドへ埋め込むため、他の文字は受け付けない。
    /// </summary>
    public static bool TryNormalizeNextDnsId(string? input, out string? id)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        id = trimmed.Length == 6 && trimmed.All(char.IsAsciiHexDigit) ? trimmed.ToLowerInvariant() : null;
        return id is not null || trimmed.Length == 0;
    }

    /// <summary>
    /// 実際に適用する内容へ置き換える。NextDNS に有効な設定 ID がある場合だけ、ID を含む DoH / DoT と
    /// IPv6 アドレス (ID の先頭 2 文字:残り 4 文字) にする。IPv4 は ID を含まない共通アドレス。
    /// </summary>
    public static DnsProviderPreset Resolve(DnsProviderPreset preset, string? nextDnsId)
    {
        if (preset.Id != NextDns.Id || !TryNormalizeNextDnsId(nextDnsId, out var id) || id is null)
            return preset;

        var suffix = $"{id[..2]}:{id[2..]}";
        return preset with
        {
            Servers = preset.Servers with
            {
                Ipv6Primary = IPAddress.Parse("2a07:a8c0::" + suffix).ToString(),
                Ipv6Secondary = IPAddress.Parse("2a07:a8c1::" + suffix).ToString(),
            },
            DohTemplate = NextDnsDohPrefix + id,
            DotHost = id + ".dns.nextdns.io",
        };
    }

    /// <summary>
    /// カスタム入力を表すプレースホルダープリセット (Servers は空)。
    /// UI はこれが選択されたとき自由入力欄を表示する。
    /// </summary>
    public static readonly DnsProviderPreset Custom = new(
        "custom",
        "カスタム",
        "任意の IPv4 / IPv6 DNS を指定",
        DnsServerSet.Empty);

    /// <summary>
    /// 「おまかせ高速化設定」専用の「設定なし」。DNS を自動取得 (DHCP) へ戻し、手動で設定済みの DNS を解除する。
    /// DNS タブの一覧 (<see cref="BuiltIn"/>) には含めない (Servers は空)。
    /// </summary>
    public static readonly DnsProviderPreset None = new(
        "none",
        "設定なし (自動取得に戻す)",
        "DNS を自動取得 (DHCP) に戻し、手動設定を解除します",
        DnsServerSet.Empty);

    /// <summary>「おまかせ高速化設定」で事前に選べる DNS。「設定なし」と、カスタムを除く組み込みプリセット。</summary>
    public static IReadOnlyList<DnsProviderPreset> OneClickOptions { get; } =
    [
        None,
        CloudflareStandard,
        CloudflareMalwareBlock,
        CloudflareMalwareAdultBlock,
        GooglePublicDns,
        Quad9,
        NextDns,
    ];

    public static IReadOnlyList<DnsProviderPreset> BuiltIn { get; } =
    [
        CloudflareStandard,
        CloudflareMalwareBlock,
        CloudflareMalwareAdultBlock,
        GooglePublicDns,
        Quad9,
        NextDns,
        Custom,
    ];
}
