using System.Runtime.Versioning;
using Shisui.Core.Interfaces;
using Shisui.Core.Models;

namespace Shisui.Core.Services.Windows;

/// <summary>dwm.exe を終了し、Winlogon による自動再起動で DWM をリセットする。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDwmResetService(ICommandExecutor executor) : IDwmResetService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    public async Task<CommandExecutionResult> ResetAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            return await executor.RunAsync(WindowsDwmResetCommandBuilder.FileName,
                WindowsDwmResetCommandBuilder.Arguments, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("DWM のリセットが時間内に終わりませんでした。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure("DWM をリセットできませんでした: " + ex.Message);
        }
    }

    private static CommandExecutionResult Failure(string message) =>
        new(false, ProcessCommandExecutor.FormatDiagnosticCommandLine(WindowsDwmResetCommandBuilder.FileName,
            WindowsDwmResetCommandBuilder.Arguments), -1, string.Empty, message);
}
