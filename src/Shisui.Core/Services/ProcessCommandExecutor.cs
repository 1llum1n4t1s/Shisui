using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Shisui.Core.Interfaces;
using Shisui.Core.Models;

namespace Shisui.Core.Services;

/// <summary>
/// 外部プロセスをそのまま起動する既定の ICommandExecutor。
/// Windows ではアプリ自体が管理者権限で起動しているため、子プロセスもそのまま昇格状態を継承する。
/// </summary>
public class ProcessCommandExecutor : ICommandExecutor
{
    // 厳密 UTF-8 (不正バイトで例外)。CodePages プロバイダに依存しないので静的初期化順の問題も無い。
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // OEM コードページ (日本語 Windows なら CP932)。UTF-8 デコード失敗時のフォールバック用。
    private static readonly Encoding OemEncoding;

    static ProcessCommandExecutor()
    {
        // .NET Core 既定では CP932 等のレガシーコードページが未登録なので、フォールバック用に登録する。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            OemEncoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception)
        {
            // 想定外のコードページでも落ちないよう、全バイトを写像できる Latin1 を最終手段にする。
            OemEncoding = Encoding.Latin1;
        }
    }

    public async Task<CommandExecutionResult> RunAsync(string fileName, string arguments, CancellationToken ct = default)
    {
        var commandLine = string.IsNullOrEmpty(arguments) ? fileName : $"{fileName} {arguments}";
        var trace = new CommandExecutionTrace(FormatDiagnosticCommandLine(fileName, arguments), WriteDiagnostic);

        string executablePath;
        try
        {
            executablePath = OperatingSystem.IsWindows()
                ? ResolveWindowsExecutablePath(fileName, Environment.SystemDirectory)
                : fileName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            trace.Interrupted(ex);
            return trace.Complete(new CommandExecutionResult(false, commandLine, -1, string.Empty, ex.Message));
        }

        var psi = new ProcessStartInfo(executablePath)
        {
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            // 子プロセスが相対パスを解決する場合にも、ユーザー書き込み可能な作業ディレクトリを参照させない。
            psi.WorkingDirectory = Environment.SystemDirectory;
        }

        using var process = new Process { StartInfo = psi };
        using var stdoutBuffer = new MemoryStream();
        using var stderrBuffer = new MemoryStream();
        try
        {
            ct.ThrowIfCancellationRequested();
            process.Start();
            trace.Started(process);

            // 生バイトで受け取ってから自前でデコードする。netsh / ipconfig 等の出力は環境によって
            // UTF-8 だったり OEM コードページ (日本語 = CP932) だったりするため、StandardOutputEncoding を
            // 固定するとどちらかの環境で文字化けする (GUI アプリは Console.OutputEncoding が OEM に解決され、
            // netsh が UTF-8 を吐くマシンだと化ける)。両ストリームを並行して読み、片方のバッファが詰まる
            // デッドロックを避ける。
            await CopyOutputAsync(process, stdoutBuffer, stderrBuffer, ct);
            await process.WaitForExitAsync(ct);

            return trace.Complete(new CommandExecutionResult(
                process.ExitCode == 0,
                commandLine,
                process.ExitCode,
                DecodeConsoleOutput(stdoutBuffer.ToArray()).TrimEnd(),
                DecodeConsoleOutput(stderrBuffer.ToArray()).TrimEnd()));
        }
        catch (OperationCanceledException ex)
        {
            await TerminateProcessAsync(process, drainOutput: true);
            trace.Interrupted(ex, DecodeConsoleOutput(stdoutBuffer.ToArray()), DecodeConsoleOutput(stderrBuffer.ToArray()));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TerminateProcessAsync(process, drainOutput: true);
            trace.Interrupted(ex, DecodeConsoleOutput(stdoutBuffer.ToArray()), DecodeConsoleOutput(stderrBuffer.ToArray()));
            return trace.Complete(new CommandExecutionResult(false, commandLine, -1, string.Empty, ex.Message));
        }
    }

    /// <summary>診断テストでは実際のファイルロガーを共有せず記録内容を取得する。</summary>
    protected virtual void WriteDiagnostic(string message, bool error) => CommandExecutionTrace.Write(message, error);

    /// <summary>EncodedCommand は実行引数のまま渡しつつ、診断ログでは原因を追えるスクリプトへ戻す。</summary>
    internal static string FormatDiagnosticCommandLine(string fileName, string arguments)
    {
        var commandLine = string.IsNullOrEmpty(arguments) ? fileName : $"{fileName} {arguments}";
        const string marker = "-EncodedCommand ";
        if (!string.Equals(Path.GetFileNameWithoutExtension(fileName), "powershell", StringComparison.OrdinalIgnoreCase))
        {
            return commandLine;
        }

        var markerIndex = arguments.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return commandLine;
        }

        var encoded = arguments[(markerIndex + marker.Length)..].Trim();
        try
        {
            var script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
            var prefix = arguments[..markerIndex];
            return $"{fileName} {prefix}-Command <decoded>\n{script}";
        }
        catch (FormatException)
        {
            return commandLine;
        }
    }

    /// <summary>Windows の特権子プロセスは、検索順に依存しない信頼済みシステムパスへ限定する。</summary>
    internal static string ResolveWindowsExecutablePath(string fileName, string systemDirectory)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("実行ファイル名が空です。", nameof(fileName));
        }

        if (Path.IsPathFullyQualified(fileName))
        {
            return Path.GetFullPath(fileName);
        }

        if (string.IsNullOrWhiteSpace(systemDirectory) || !Path.IsPathFullyQualified(systemDirectory))
        {
            throw new ArgumentException("Windows システムディレクトリの絶対パスが必要です。", nameof(systemDirectory));
        }

        var commandName = Path.GetFileNameWithoutExtension(fileName);
        if (!string.Equals(fileName, commandName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fileName, commandName + ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"相対パスの外部コマンドは実行できません: {fileName}");
        }

        return commandName.ToLowerInvariant() switch
        {
            "powershell" => Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "netsh" or "ipconfig" or "pnputil" or "nbtstat" or "route" or "netcfg" or "powercfg" or "taskkill" =>
                Path.Combine(systemDirectory, commandName.ToLowerInvariant() + ".exe"),
            _ => throw new InvalidOperationException($"許可されていない Windows 外部コマンドです: {fileName}"),
        };
    }

    /// <summary>テストで読み取り失敗を注入できるよう、プロセス開始後の出力取得だけを分離する。</summary>
    protected virtual async Task CopyOutputAsync(
        Process process,
        MemoryStream stdoutBuffer,
        MemoryStream stderrBuffer,
        CancellationToken ct)
    {
        var readOut = process.StandardOutput.BaseStream.CopyToAsync(stdoutBuffer, ct);
        var readErr = process.StandardError.BaseStream.CopyToAsync(stderrBuffer, ct);
        await Task.WhenAll(readOut, readErr);
    }

    /// <summary>待機のキャンセル後も管理者権限の子プロセスを残さないよう、プロセスツリーを終了する。</summary>
    internal static async Task TerminateProcessAsync(Process process, bool drainOutput = false)
    {
        try
        {
            _ = process.Id;
        }
        catch (InvalidOperationException)
        {
            // 起動に失敗し、関連付けられた子プロセスがない場合だけ待機を省く。
            return;
        }

        var exited = process.WaitForExitAsync(CancellationToken.None);
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 終了要求に失敗しても、終了確認までは呼び出し元の処理中状態と排他を保つ。
        }

        if (!drainOutput)
        {
            // macOS のイベント読取りはそのまま継続し、同期ストリームへ切り替えない。
            await exited;
            return;
        }

        try
        {
            // キャンセル済みの出力読取りを引き継ぎ、残存プロセスをパイプ詰まりで止めない。
            var drainOut = process.StartInfo.RedirectStandardOutput
                ? process.StandardOutput.BaseStream.CopyToAsync(Stream.Null)
                : Task.CompletedTask;
            var drainErr = process.StartInfo.RedirectStandardError
                ? process.StandardError.BaseStream.CopyToAsync(Stream.Null)
                : Task.CompletedTask;
            await Task.WhenAll(exited, drainOut, drainErr);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 出力を読み切れなくても、子プロセスの終了確認だけは省かない。
            await exited;
        }
    }

    /// <summary>
    /// まず厳密 UTF-8 として解釈し、不正バイトがあれば OEM コードページにフォールバックする。
    /// CP932 の日本語バイト列が偶然 UTF-8 として妥当になることはほぼ無い (CP932 の先行/後続バイトが
    /// UTF-8 の継続バイト規則をまず満たさない) ため、この順序で環境差を安全に自動判別できる。
    /// </summary>
    internal static string DecodeConsoleOutput(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return OemEncoding.GetString(bytes);
        }
    }
}
