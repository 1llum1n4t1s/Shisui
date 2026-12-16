using System.Text.Json.Serialization;

namespace Shisui.Core.Models;

public sealed class AppSettings
{
    public const string DefaultUpdateBaseUrl = "https://shisui.kagayoi.com";

    public string? LastSelectedAdapterId { get; set; }

    /// <summary>前回選択した DNS プロバイダプリセットの Id (次回起動時に復元する)。</summary>
    public string? LastSelectedPresetId { get; set; }

    /// <summary>「おまかせ高速化設定」で前回選んだ DNS プリセットの Id (未保存・不明なら Cloudflare 標準)。</summary>
    public string? OneClickDnsPresetId { get; set; }

    /// <summary>前回適用した NextDNS の設定 ID (未指定は Linked IP)。</summary>
    public string? NextDnsId { get; set; }

    /// <summary>前回完了できなかった DNS の動作確認を、次回起動時に再確認する。</summary>
    public bool DnsHealthVerificationPending { get; set; }

    /// <summary>確認待ちが「設定なし」(自動取得) の適用に対するもので、特定の DNS を対象にしない。</summary>
    public bool DnsHealthPendingWithoutDns { get; set; }

    /// <summary>新版の再起動待ち。指紋取得不能を旧版の pending と区別する。</summary>
    public bool DnsHealthVerificationRequiresRestart { get; set; }

    public DnsClientBootFingerprint? DnsHealthPendingBootFingerprint { get; set; }

    /// <summary>カスタムプリセットの入力 IP (前回値を次回起動時に復元する)。</summary>
    public string? CustomIpv4Primary { get; set; }

    public string? CustomIpv4Secondary { get; set; }

    public string? CustomIpv6Primary { get; set; }

    public string? CustomIpv6Secondary { get; set; }

    /// <summary>起動時に自動で更新を確認するか。</summary>
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    /// <summary>「このバージョンをスキップ」で保存した更新タグ。以降この版の自動更新通知を出さない。</summary>
    public string? IgnoreUpdateTag { get; set; }

    /// <summary>
    /// ゲーム向け NIC 設定を適用する前の復元情報。
    /// 同じ NIC の再適用では元の値を上書きせず、復元完了まで保持する。
    /// </summary>
    public List<GamingNetworkProfileSnapshot> GamingNetworkProfileSnapshots { get; set; } = [];

    /// <summary>電源プランごとの Wi-Fi AC 設定の元の値。再適用で上書きしない。</summary>
    public List<WifiPowerPlanSnapshot> WifiPowerPlanSnapshots { get; set; } = [];

    /// <summary>回線ごとの上り速度計測結果と適用する上限。旧 settings.json では欠落し、空として読む。</summary>
    public List<UplinkLimitProfile> UplinkLimitProfiles { get; set; } = [];

    /// <summary>
    /// Velopack 自動更新の配信元。Cloudflare R2 (カスタムドメイン) をハードコード固定する。
    /// <see cref="JsonIgnore"/> なので settings.json から書き換え不可 (悪意ある第三者ホストへの誘導を防ぐ)。
    /// </summary>
    [JsonIgnore]
    public string UpdateBaseUrl => DefaultUpdateBaseUrl;

    /// <summary>Velopack channel。Windows 単独配信なので "win" 固定。</summary>
    [JsonIgnore]
    public string UpdateChannel => "win";
}
