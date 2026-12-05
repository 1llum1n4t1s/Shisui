using Shisui.Core.Models;

namespace Shisui.Core.Interfaces;

/// <summary>
/// DWM (Desktop Window Manager) を再起動する。Windows 専用で、おまかせ高速化の最後に呼ぶ。
/// 画面が一瞬暗転する。失敗はネットワーク設定の適用結果とは別に扱う。
/// </summary>
public interface IDwmResetService
{
    Task<CommandExecutionResult> ResetAsync(CancellationToken ct = default);
}
