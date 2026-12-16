using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using Shisui.Core.Models;

namespace Shisui.Core.Services.Windows;

/// <summary>旧PerUser版と旧MSIの既知の誤配置を、署名済みProgram Files版へ移行する。</summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsPerMachineMigration
{
    private const string AppId = "Shisui";
    private const string StableExeName = "Shisui.exe";
    private const string UpdateExeName = "Update.exe";
    private const string MsiFileName = "Shisui-win.msi";
    private const string ExpectedPublisher = "Open Source Developer Yuichiro Shinozaki";
    private const string CompletionArgument = "--complete-per-machine-migration";
    private const string RepairLocationArgument = "--repair-per-machine-install-location";
    private const string PendingFileName = "per-machine-migration.pending.json";
    private const string ProtectedPendingRegistryPath = @"Software\Shisui\Migration";
    private const string ProtectedPendingValueName = "PerMachineLocationPending";
    private const string RunOnceValueName = "ShisuiPerMachineMigrationCleanup";
    private const long MaximumMsiSizeBytes = 250_000_000;

    /// <summary>
    /// 通常起動を継続する場合は null、移行処理後に現プロセスを終了する場合は終了コードを返す。
    /// </summary>
    public static async Task<int?> HandleStartupAsync(string[] args, CancellationToken ct = default)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return null;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var expectedLegacyRoot = Path.GetFullPath(Path.Combine(localAppData, AppId));
        var programFilesDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var trustedPerMachineExecutable = FindTrustedPerMachineExecutable(processPath);
        var currentProcessIsPerMachine = trustedPerMachineExecutable is not null
                                         && IsCurrentProcessPerMachine(
                                             processPath,
                                             trustedPerMachineExecutable);
        var misplacedPerMachineRoot = currentProcessIsPerMachine
            ? GetKnownMisplacedPerMachineRoot(trustedPerMachineExecutable!, programFilesDirectory)
            : null;
        if (misplacedPerMachineRoot is not null)
        {
            if (!args.Contains(RepairLocationArgument, StringComparer.Ordinal))
            {
                var expectedInstallRoot = GetRequiredPerMachineInstallRoot(programFilesDirectory);
                if (!ConfirmPerMachineLocationRepair(misplacedPerMachineRoot, expectedInstallRoot))
                {
                    return null;
                }

                if (!IsRunningAsAdministrator())
                {
                    return TryRelaunchForLocationRepair(processPath, args) ? 0 : 1;
                }
            }

            if (!IsRunningAsAdministrator())
            {
                ShowError("Program Filesへの配置修復には管理者権限が必要です。");
                return 1;
            }

            return await RepairMisplacedPerMachineInstallAsync(
                misplacedPerMachineRoot,
                programFilesDirectory,
                ct);
        }

        var legacyRoot = GetLegacyRootIfCurrentProcessIsPerUser(processPath, localAppData);
        if (legacyRoot is null)
        {
            var protectedPending = ReadProtectedPendingMigration();
            var cleanupRequired = args.Contains(CompletionArgument, StringComparer.Ordinal)
                                  || File.Exists(PendingFilePath)
                                  || protectedPending is not null
                                  || HasLegacyInstallationArtifacts(expectedLegacyRoot);
            if (cleanupRequired && currentProcessIsPerMachine)
            {
                // 既知の誤配置はマシン全体のルートとHKLMマーカーを扱うため、通常の
                // Program.cs自己昇格後にだけ回収する。PerUser残骸は非昇格でも回収できる。
                if (protectedPending is not null && !IsRunningAsAdministrator())
                {
                    return null;
                }

                await CompletePendingMigrationAsync(
                    expectedLegacyRoot,
                    programFilesDirectory,
                    protectedPending,
                    ct);
            }

            return null;
        }

        // 既にMSI版が入っているのに旧ショートカットから起動された場合は再インストールせず回収だけ行う。
        var installedExe = trustedPerMachineExecutable ?? FindTrustedPerMachineExecutable();
        if (installedExe is not null)
        {
            WritePendingMigration(legacyRoot, Environment.ProcessId, installedExe);
            StartInstalledApplication(installedExe);
            return 0;
        }

        if (!ConfirmMigration())
        {
            return 1;
        }

        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "Shisui", "per-machine-migration", Guid.NewGuid().ToString("N"));
        var msiPath = Path.Combine(temporaryDirectory, MsiFileName);
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            await using var lockedMsi = await DownloadMsiAsync(msiPath, ct);
            if (!ExecutableTrustVerifier.TryVerify(
                    msiPath,
                    lockedMsi.SafeFileHandle,
                    ExpectedPublisher,
                    AuthenticodeRevocationMode.Online,
                    out _))
            {
                ShowError("ダウンロードしたMSIの署名または発行元を確認できませんでした。移行を中止します。");
                return 1;
            }

            // msiexec はパスを開き直す。検証に使ったハンドルから再解析ポイントを解決した
            // 最終パスを取得し、ユーザー書き込み可能な祖先 junction の付け替えを回避する。
            var verifiedMsiPath = GetFinalMsiInstallPath(lockedMsi.SafeFileHandle);
            var exitCode = InstallMsi(verifiedMsiPath);
            if (exitCode is not 0 and not 3010)
            {
                ShowError($"PerMachine MSIのインストールに失敗しました (終了コード: {exitCode})。");
                return 1;
            }

            installedExe = FindTrustedPerMachineExecutable();
            WritePendingMigration(legacyRoot, Environment.ProcessId, installedExe);
            if (installedExe is not null)
            {
                StartInstalledApplication(installedExe);
            }
            else
            {
                ShowInformation("MSIのインストールは完了しました。スタートメニューからShisuiを起動すると、旧版の残存ファイルを回収します。");
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        catch (Exception ex) when (IsReportableFailure(ex))
        {
            ShowError($"PerMachine版への移行に失敗しました。\n\n{ex.Message}");
            return 1;
        }
        finally
        {
            TryDeleteTreeWithoutFollowingReparsePoints(temporaryDirectory);
        }
    }

    internal static string? GetLegacyRootIfCurrentProcessIsPerUser(string processPath, string localAppDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(localAppDataDirectory))
        {
            return null;
        }

        var expectedRoot = Path.GetFullPath(Path.Combine(localAppDataDirectory, AppId));
        var normalizedProcessPath = Path.GetFullPath(processPath);
        return IsPathInside(normalizedProcessPath, expectedRoot) ? expectedRoot : null;
    }

    internal static bool IsMsiProcessPath(string processPath, string installedExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(installedExecutablePath))
        {
            return false;
        }

        var normalizedProcessPath = Path.GetFullPath(processPath);
        var normalizedInstalledExecutable = Path.GetFullPath(installedExecutablePath);
        var installRoot = Path.GetDirectoryName(normalizedInstalledExecutable);
        if (installRoot is null
            || !Path.GetFileName(normalizedInstalledExecutable).Equals(StableExeName, StringComparison.OrdinalIgnoreCase)
            || !IsPathInside(normalizedProcessPath, installRoot))
        {
            return false;
        }

        return File.Exists(Path.Combine(installRoot, ".msi-installed"));
    }

    internal static string? GetKnownMisplacedPerMachineRoot(
        string installedExecutablePath,
        string programFilesDirectory)
    {
        if (string.IsNullOrWhiteSpace(installedExecutablePath)
            || string.IsNullOrWhiteSpace(programFilesDirectory))
        {
            return null;
        }

        var installRoot = Path.GetDirectoryName(Path.GetFullPath(installedExecutablePath));
        if (installRoot is null)
        {
            return null;
        }

        return GetKnownMisplacedPerMachineRoots(programFilesDirectory)
            .FirstOrDefault(root => Path.GetFullPath(root).Equals(
                Path.GetFullPath(installRoot),
                StringComparison.OrdinalIgnoreCase));
    }

    internal static string? GetApprovedLegacyCleanupRoot(
        string legacyRoot,
        string expectedPerUserRoot,
        string programFilesDirectory,
        bool allowMisplacedPerMachineRoot)
    {
        if (string.IsNullOrWhiteSpace(legacyRoot)
            || string.IsNullOrWhiteSpace(expectedPerUserRoot)
            || string.IsNullOrWhiteSpace(programFilesDirectory))
        {
            return null;
        }

        var normalizedLegacyRoot = Path.GetFullPath(legacyRoot);
        var approvedRoots = allowMisplacedPerMachineRoot
            ? new[] { Path.GetFullPath(expectedPerUserRoot) }
                .Concat(GetKnownMisplacedPerMachineRoots(programFilesDirectory))
            : [Path.GetFullPath(expectedPerUserRoot)];
        return approvedRoots.FirstOrDefault(root => Path.GetFullPath(root).Equals(
            normalizedLegacyRoot,
            StringComparison.OrdinalIgnoreCase));
    }

    internal static bool HasLegacyInstallationArtifacts(string legacyRoot)
    {
        if (string.IsNullOrWhiteSpace(legacyRoot))
        {
            return false;
        }

        return Directory.Exists(Path.Combine(legacyRoot, "current"))
               || Directory.Exists(Path.Combine(legacyRoot, "packages"))
               || File.Exists(Path.Combine(legacyRoot, "Shisui.UI.exe"))
               || File.Exists(Path.Combine(legacyRoot, StableExeName))
               || File.Exists(Path.Combine(legacyRoot, UpdateExeName));
    }

    internal static bool TryCleanupLegacyArtifacts(
        string legacyRoot,
        string expectedLegacyRoot,
        string userProgramsDirectory,
        string userDesktopDirectory,
        Action<string>? refreshStartMenu = null,
        bool preserveLogs = false)
    {
        if (!Path.GetFullPath(legacyRoot).Equals(Path.GetFullPath(expectedLegacyRoot), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 旧ルートはユーザー書き込み可能なので、そこに残る Update.exe は実行しない。
        // 対象を既定の旧ルートへ限定し、reparse point を辿らず直接回収する。
        for (var attempt = 0; attempt < 20 && !IsLegacyCleanupComplete(legacyRoot, preserveLogs); attempt++)
        {
            TryDeleteTreeWithoutFollowingReparsePoints(legacyRoot, preserveLogs ? "logs" : null);
            if (!IsLegacyCleanupComplete(legacyRoot, preserveLogs))
            {
                Thread.Sleep(300);
            }
        }

        DeleteIfExists(Path.Combine(userProgramsDirectory, "Shisui.lnk"));
        DeleteIfExists(Path.Combine(userProgramsDirectory, "ゆろち", "Shisui.lnk"));
        TryDeleteEmptyDirectory(Path.Combine(userProgramsDirectory, "ゆろち"));
        DeleteIfExists(Path.Combine(userDesktopDirectory, "Shisui.lnk"));
        refreshStartMenu?.Invoke(userProgramsDirectory);
        TryRemoveLegacyUninstallEntry(expectedLegacyRoot);

        return IsLegacyCleanupComplete(legacyRoot, preserveLogs);
    }

    private static bool IsLegacyCleanupComplete(string root, bool preserveLogs)
    {
        try
        {
            if (!Directory.Exists(root)) return true;
            if (!preserveLogs || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
            var entries = Directory.EnumerateFileSystemEntries(root).ToArray();
            return entries.Length == 1 && Path.GetFileName(entries[0]).Equals("logs", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task CompletePendingMigrationAsync(
        string expectedLegacyRoot,
        string programFilesDirectory,
        PendingMigration? protectedPending,
        CancellationToken ct)
    {
        var pendingIsProtected = protectedPending is not null;
        var pending = protectedPending ?? ReadPendingMigration();
        if (pending is null)
        {
            if (!HasLegacyInstallationArtifacts(expectedLegacyRoot))
            {
                return;
            }

            pending = new PendingMigration(
                expectedLegacyRoot,
                0,
                FindTrustedPerMachineExecutable());
        }

        await WaitForLegacyProcessExitAsync(pending.ParentProcessId, ct);
        var approvedCleanupRoot = GetApprovedLegacyCleanupRoot(
            pending.LegacyRoot,
            expectedLegacyRoot,
            programFilesDirectory,
            allowMisplacedPerMachineRoot: pendingIsProtected);
        if (approvedCleanupRoot is null)
        {
            if (pendingIsProtected)
            {
                ClearProtectedPendingMigration();
            }
            else
            {
                ClearPendingMigration();
            }

            return;
        }

        var cleaned = TryCleanupLegacyArtifacts(
            pending.LegacyRoot,
            approvedCleanupRoot,
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            WindowsLegacyStartMenuShortcutMigrator.RefreshShellStartMenu,
            preserveLogs: Path.GetFullPath(approvedCleanupRoot).Equals(Path.GetFullPath(expectedLegacyRoot), StringComparison.OrdinalIgnoreCase));

        if (cleaned)
        {
            TryDeleteKnownMisplacedParent(pending.LegacyRoot, programFilesDirectory);
            if (pendingIsProtected)
            {
                ClearProtectedPendingMigration();
            }
            else
            {
                ClearPendingMigration();
            }
        }
        else
        {
            var installedExecutable = pending.InstalledExecutable ?? FindTrustedPerMachineExecutable();
            if (!string.IsNullOrWhiteSpace(installedExecutable))
            {
                if (pendingIsProtected)
                {
                    RegisterCleanupRunOnce(installedExecutable);
                }
                else
                {
                    WritePendingMigration(pending.LegacyRoot, 0, installedExecutable);
                }

                ShowInformation("旧インストール先の一部が使用中だったため、次回のShisui起動またはサインイン時にもう一度回収します。");
            }
        }
    }

    private static async Task<int> RepairMisplacedPerMachineInstallAsync(
        string misplacedRoot,
        string programFilesDirectory,
        CancellationToken ct)
    {
        var expectedInstallRoot = GetRequiredPerMachineInstallRoot(programFilesDirectory);
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            AppId,
            "per-machine-location-repair",
            Guid.NewGuid().ToString("N"));
        var msiPath = Path.Combine(temporaryDirectory, MsiFileName);
        var expectedInstalledExecutable = Path.Combine(expectedInstallRoot, StableExeName);
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            await using var lockedMsi = await DownloadMsiAsync(msiPath, ct);
            if (!ExecutableTrustVerifier.TryVerify(
                    msiPath,
                    lockedMsi.SafeFileHandle,
                    ExpectedPublisher,
                    AuthenticodeRevocationMode.Online,
                    out _))
            {
                ShowError("ダウンロードしたMSIの署名または発行元を確認できませんでした。配置修復を中止します。");
                return 1;
            }

            var verifiedMsiPath = GetFinalMsiInstallPath(lockedMsi.SafeFileHandle);

            // MSIが現プロセスを終了しても、新しいProgram Files版から固定された旧ルートだけを
            // 回収できるように、管理者だけが変更できるHKLMへ保留情報を先に記録する。
            WriteProtectedPendingMigration(
                misplacedRoot,
                Environment.ProcessId,
                expectedInstalledExecutable);

            var exitCode = InstallMsi(verifiedMsiPath);
            if (exitCode is not 0 and not 3010 and not 1638)
            {
                ClearProtectedPendingMigration();
                ShowError($"Program Filesへの配置修復に失敗しました (終了コード: {exitCode})。");
                return 1;
            }

            var installedExecutable = FindTrustedPerMachineExecutable(expectedInstalledExecutable);
            if (!IsExpectedInstallRoot(installedExecutable, expectedInstallRoot))
            {
                // 同一ProductCode/Versionの補正前MSIは通常の /i だけでは移動しない場合がある。
                // 初回適用後に限り、公式の再インストールプロパティで全再配置・再キャッシュする。
                exitCode = InstallMsi(verifiedMsiPath, reinstallExistingProduct: true);
                if (exitCode is not 0 and not 3010)
                {
                    ShowError($"Program Filesへの再配置に失敗しました (終了コード: {exitCode})。");
                    return 1;
                }

                installedExecutable = FindTrustedPerMachineExecutable(expectedInstalledExecutable);
            }

            if (!IsExpectedInstallRoot(installedExecutable, expectedInstallRoot))
            {
                ShowError(
                    "MSIは成功終了しましたが、Program Files版の署名済み実行ファイルを確認できませんでした。旧インストール先は削除していません。");
                return 1;
            }

            StartInstalledApplication(installedExecutable!);
            return 0;
        }
        catch (OperationCanceledException)
        {
            ClearProtectedPendingMigration();
            return 1;
        }
        catch (Exception ex) when (IsReportableFailure(ex))
        {
            ClearProtectedPendingMigration();
            ShowError($"Program Filesへの配置修復に失敗しました。\n\n{ex.Message}");
            return 1;
        }
        finally
        {
            TryDeleteTreeWithoutFollowingReparsePoints(temporaryDirectory);
        }
    }

    private static Task<FileStream> DownloadMsiAsync(string destinationPath, CancellationToken ct) =>
        DownloadMsiAsync(new HttpClientHandler(), destinationPath, TimeSpan.FromMinutes(5), ct);

    internal static bool IsReportableFailure(Exception ex) => ex is
        HttpRequestException or
        InvalidDataException or
        IOException or
        InvalidOperationException or
        SecurityException or
        UnauthorizedAccessException or
        Win32Exception or
        TimeoutException;

    private static TimeoutException CreateDownloadTimeout(Exception inner) =>
        new("MSIのダウンロードがタイムアウトしました。ネットワーク接続を確認して、もう一度お試しください。", inner);

    /// <summary>
    /// <paramref name="noDataTimeout"/> はデータが届かない時間の上限で、全体の所要時間は制限しない。
    /// 超過は <see cref="TimeoutException"/>、呼び出し元のキャンセルは <see cref="OperationCanceledException"/>。
    /// </summary>
    internal static async Task<FileStream> DownloadMsiAsync(
        HttpMessageHandler handler,
        string destinationPath,
        TimeSpan noDataTimeout,
        CancellationToken ct)
    {
        using var client = new HttpClient(handler) { Timeout = noDataTimeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Shisui", "PerMachineMigration"));
        var uri = new Uri($"{AppSettings.DefaultUpdateBaseUrl}/{MsiFileName}");
        HttpResponseMessage headers;
        try
        {
            headers = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw CreateDownloadTimeout(ex);
        }

        using var response = headers;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumMsiSizeBytes)
        {
            throw new InvalidDataException("MSIのサイズが上限を超えています");
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var destination = OpenLockedMsiDownloadTarget(destinationPath);
        try
        {
            var buffer = new byte[81_920];
            long totalBytes = 0;
            while (true)
            {
                // 受信が止まったときだけ打ち切るため、上限は読み取りごとに取り直す。
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(noDataTimeout);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, idle.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw CreateDownloadTimeout(ex);
                }

                if (read == 0)
                {
                    break;
                }

                totalBytes += read;
                if (totalBytes > MaximumMsiSizeBytes)
                {
                    throw new InvalidDataException("MSIのサイズが上限を超えています");
                }
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            await destination.FlushAsync(ct);
            destination.Flush(flushToDisk: true);
            destination.Position = 0;
            return destination;
        }
        catch
        {
            await destination.DisposeAsync();
            throw;
        }
    }

    /// <summary>検証からインストール完了まで、MSIファイル自体の書換え・削除・移動を拒否する。</summary>
    internal static FileStream OpenLockedMsiDownloadTarget(string destinationPath) =>
        new(destinationPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

    /// <summary>
    /// 検証済みハンドルが指す最終パスを取得する。開いた名前ではなく正規化済みパスを使うため、
    /// 祖先のシンボリックリンクや junction を解決した実体を msiexec へ渡せる。
    /// </summary>
    internal static string GetFinalMsiInstallPath(SafeFileHandle fileHandle)
    {
        if (fileHandle.IsInvalid || fileHandle.IsClosed)
        {
            throw new ArgumentException("有効なMSIファイルハンドルが必要です。", nameof(fileHandle));
        }

        var capacity = 512;
        while (true)
        {
            var buffer = new StringBuilder(capacity);
            var length = GetFinalPathNameByHandleW(fileHandle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "検証済みMSIの最終パスを取得できませんでした。");
            }

            if (length < buffer.Capacity)
            {
                var finalPath = buffer.ToString();
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    finalPath = @"\\" + finalPath[8..];
                }
                else if (finalPath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                {
                    finalPath = finalPath[4..];
                }

                if (!Path.IsPathFullyQualified(finalPath))
                {
                    throw new InvalidDataException("検証済みMSIの最終パスが絶対パスではありません。");
                }

                return Path.GetFullPath(finalPath);
            }

            capacity = checked((int)length + 1);
        }
    }

    private static int InstallMsi(string msiPath, bool reinstallExistingProduct = false)
    {
        var startInfo = CreateMsiInstallStartInfo(
            msiPath,
            Environment.SystemDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            reinstallExistingProduct);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("msiexecを起動できませんでした");
        process.WaitForExit();
        return process.ExitCode;
    }

    internal static ProcessStartInfo CreateMsiInstallStartInfo(
        string msiPath,
        string systemDirectory,
        string programFilesDirectory,
        bool reinstallExistingProduct = false)
    {
        if (string.IsNullOrWhiteSpace(msiPath) || !Path.IsPathFullyQualified(msiPath))
        {
            throw new ArgumentException("MSIの絶対パスが必要です。", nameof(msiPath));
        }

        if (string.IsNullOrWhiteSpace(systemDirectory) || !Path.IsPathFullyQualified(systemDirectory))
        {
            throw new InvalidOperationException("Windowsシステムディレクトリを取得できませんでした。");
        }

        if (string.IsNullOrWhiteSpace(programFilesDirectory) || !Path.IsPathFullyQualified(programFilesDirectory))
        {
            throw new InvalidOperationException("Program Filesの場所を取得できませんでした。");
        }

        var installDirectory = GetRequiredPerMachineInstallRoot(programFilesDirectory);

        var startInfo = new ProcessStartInfo(Path.Combine(Path.GetFullPath(systemDirectory), "msiexec.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
        };

        // Windows Installerは空白を含む公開プロパティ値を PROPERTY="value" の形で要求する。
        // ArgumentListでは "PROPERTY=value with spaces" と引数全体が囲まれて1639になるため、
        // msiexec向けの生コマンドラインを明示的に組み立てる。
        var arguments = $"/i \"{msiPath}\" VELOPACK_INSTALLDIR=\"{installDirectory}\"";
        if (reinstallExistingProduct)
        {
            arguments += " REINSTALL=ALL REINSTALLMODE=vamus";
        }

        startInfo.Arguments = arguments + " /passive /norestart";
        return startInfo;
    }

    private static string GetRequiredPerMachineInstallRoot(string programFilesDirectory)
    {
        var normalizedProgramFiles = Path.GetFullPath(programFilesDirectory);
        var programFilesRoot = Path.GetPathRoot(normalizedProgramFiles);
        if (string.IsNullOrWhiteSpace(programFilesRoot)
            || normalizedProgramFiles.TrimEnd(Path.DirectorySeparatorChar)
                .Equals(programFilesRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Program Filesの場所がドライブ直下を示しています。");
        }

        return Path.Combine(normalizedProgramFiles, AppId);
    }

    private static bool IsExpectedInstallRoot(string? installedExecutable, string expectedInstallRoot) =>
        installedExecutable is not null
        && Path.GetDirectoryName(Path.GetFullPath(installedExecutable))!.Equals(
            Path.GetFullPath(expectedInstallRoot),
            StringComparison.OrdinalIgnoreCase);

    private static string[] GetKnownMisplacedPerMachineRoots(string programFilesDirectory)
    {
        var normalizedProgramFiles = Path.GetFullPath(programFilesDirectory);
        var driveRoot = Path.GetPathRoot(normalizedProgramFiles);
        if (string.IsNullOrWhiteSpace(driveRoot))
        {
            return [];
        }

        return
        [
            Path.Combine(driveRoot, AppId),
            Path.Combine(normalizedProgramFiles, "ゆろち", AppId),
        ];
    }

    private static string? FindTrustedPerMachineExecutable(string? preferredProcessPath = null)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddRegistryInstallLocations(candidates, RegistryView.Registry64);
        AddRegistryInstallLocations(candidates, RegistryView.Registry32);

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.Add(Path.Combine(programFiles, AppId, StableExeName));

        var trustedCandidates = candidates.Where(path =>
                File.Exists(path)
                && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, ".msi-installed"))
                && ExecutableTrustVerifier.TryVerify(path, ExpectedPublisher, out _))
            .ToArray();
        if (!string.IsNullOrWhiteSpace(preferredProcessPath))
        {
            var preferred = trustedCandidates.FirstOrDefault(path =>
                IsMsiProcessPath(preferredProcessPath, path));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return trustedCandidates.FirstOrDefault();
    }

    private static void AddRegistryInstallLocations(HashSet<string> candidates, RegistryView view)
    {
        using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var uninstall = localMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        if (uninstall is null)
        {
            return;
        }

        foreach (var name in uninstall.GetSubKeyNames())
        {
            using var product = uninstall.OpenSubKey(name);
            if (!string.Equals(product?.GetValue("DisplayName") as string, AppId, StringComparison.Ordinal))
            {
                continue;
            }

            if (product?.GetValue("InstallLocation") is string installLocation && !string.IsNullOrWhiteSpace(installLocation))
            {
                candidates.Add(Path.Combine(installLocation, StableExeName));
            }
        }
    }

    private static void WritePendingMigration(string legacyRoot, int parentProcessId, string? installedExecutable)
    {
        Directory.CreateDirectory(AppPaths.AppDataDirectory);
        var pending = new PendingMigration(legacyRoot, parentProcessId, installedExecutable);
        // 強制終了などで書きかけの JSON が残ると、読込側は null 扱いになり旧プロセス ID 等を失う。
        // 設定ファイル (SettingsService) と同じく一時ファイルへ書き切ってから同一フォルダー内で置き換える。
        // flush はしないため停電時の完全な保証ではないが、読込失敗時は null として既存の補完経路に任せる。
        var tempPath = PendingFilePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(pending, WindowsPerMachineMigrationJsonContext.Default.PendingMigration));
        File.Move(tempPath, PendingFilePath, overwrite: true);
        if (installedExecutable is not null)
        {
            RegisterCleanupRunOnce(installedExecutable);
        }
    }

    private static void WriteProtectedPendingMigration(
        string legacyRoot,
        int parentProcessId,
        string installedExecutable)
    {
        var pending = new PendingMigration(legacyRoot, parentProcessId, installedExecutable);
        using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var migration = localMachine.CreateSubKey(ProtectedPendingRegistryPath, writable: true)
            ?? throw new SecurityException("保護された移行保留情報を作成できませんでした。");
        migration.SetValue(
            ProtectedPendingValueName,
            JsonSerializer.Serialize(pending, WindowsPerMachineMigrationJsonContext.Default.PendingMigration),
            RegistryValueKind.String);
        RegisterCleanupRunOnce(installedExecutable);
    }

    private static PendingMigration? ReadPendingMigration()
    {
        try
        {
            return File.Exists(PendingFilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(PendingFilePath), WindowsPerMachineMigrationJsonContext.Default.PendingMigration)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static PendingMigration? ReadProtectedPendingMigration()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var migration = localMachine.OpenSubKey(ProtectedPendingRegistryPath);
            return migration?.GetValue(ProtectedPendingValueName) is string json
                ? JsonSerializer.Deserialize(json, WindowsPerMachineMigrationJsonContext.Default.PendingMigration)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task WaitForLegacyProcessExitAsync(int processId, CancellationToken ct)
    {
        if (processId <= 0 || processId == Environment.ProcessId)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException)
        {
            // 既に終了済み、または次回起動で再試行できる一時的な待機失敗。
        }
    }

    private static void StartInstalledApplication(string executablePath)
    {
        var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = true };
        startInfo.ArgumentList.Add(CompletionArgument);
        Process.Start(startInfo);
    }

    private static void RegisterCleanupRunOnce(string executablePath)
    {
        using var runOnce = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
        runOnce?.SetValue(RunOnceValueName, $"\"{executablePath}\" {CompletionArgument}", RegistryValueKind.String);
    }

    private static void RemoveCleanupRunOnce()
    {
        using var runOnce = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", writable: true);
        runOnce?.DeleteValue(RunOnceValueName, throwOnMissingValue: false);
    }

    private static void ClearPendingMigration()
    {
        DeleteIfExists(PendingFilePath);
        // 置き換え前に中断された一時ファイルも、今回の保留情報と一緒に片付ける。
        DeleteIfExists(PendingFilePath + ".tmp");
        RemoveCleanupRunOnce();
    }

    private static void ClearProtectedPendingMigration()
    {
        var removed = false;
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var migration = localMachine.OpenSubKey(ProtectedPendingRegistryPath, writable: true);
            migration?.DeleteValue(ProtectedPendingValueName, throwOnMissingValue: false);
            removed = true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            // 保護マーカーを消せない間はRunOnceを残し、次の昇格起動でもう一度回収する。
        }

        if (removed)
        {
            RemoveCleanupRunOnce();
        }
    }

    private static void TryRemoveLegacyUninstallEntry(string expectedLegacyRoot)
    {
        const string uninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        using var uninstall = Registry.CurrentUser.OpenSubKey(uninstallPath, writable: true);
        using var product = uninstall?.OpenSubKey(AppId);
        var installLocation = product?.GetValue("InstallLocation") as string;
        product?.Close();
        if (installLocation is not null
            && Path.GetFullPath(installLocation).Equals(Path.GetFullPath(expectedLegacyRoot), StringComparison.OrdinalIgnoreCase))
        {
            uninstall?.DeleteSubKeyTree(AppId, throwOnMissingSubKey: false);
        }
    }

    private static bool IsPathInside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".."
               && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }

    private static bool IsCurrentProcessPerMachine(
        string processPath,
        string? installedExecutable = null)
    {
        installedExecutable ??= FindTrustedPerMachineExecutable(processPath);
        return installedExecutable is not null
               && IsMsiProcessPath(processPath, installedExecutable)
               && ExecutableTrustVerifier.TryVerify(processPath, ExpectedPublisher, out _);
    }

    private static bool IsRunningAsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool TryRelaunchForLocationRepair(
        string processPath,
        IReadOnlyList<string> args)
    {
        var startInfo = new ProcessStartInfo(processPath)
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.ArgumentList.Add(RepairLocationArgument);
        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static void TryDeleteKnownMisplacedParent(
        string legacyRoot,
        string programFilesDirectory)
    {
        var legacyAuthorRoot = Path.Combine(
            Path.GetFullPath(programFilesDirectory),
            "ゆろち",
            AppId);
        if (Path.GetFullPath(legacyRoot).Equals(
                legacyAuthorRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteEmptyDirectory(Path.GetDirectoryName(legacyAuthorRoot)!);
        }
    }

    internal static void TryDeleteTreeWithoutFollowingReparsePoints(string directoryPath, string? preserveTopLevelEntry = null)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(directoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            TryDeleteDirectory(directoryPath);
            return;
        }

        string[] entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(directoryPath).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (preserveTopLevelEntry is not null && Path.GetFileName(entry).Equals(preserveTopLevelEntry, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var entryAttributes = File.GetAttributes(entry);
                if ((entryAttributes & FileAttributes.Directory) != 0)
                {
                    if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
                    {
                        TryDeleteDirectory(entry);
                    }
                    else
                    {
                        TryDeleteTreeWithoutFollowingReparsePoints(entry);
                    }
                }
                else
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                    File.Delete(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // ロック中の1項目だけを残し、削除できる兄弟項目の回収は続行する。
            }
        }

        TryDeleteDirectory(directoryPath);
    }

    private static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            Directory.Delete(directoryPath, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 呼び出し元が残存確認し、次回起動の再試行へ回す。
        }
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or DirectoryNotFoundException)
        {
        }
    }

    private static bool ConfirmMigration() => MessageBox(
        "Shisuiを安全なProgram Files版へ移行します。\n\n設定とログは保持し、インストール完了後に旧LocalAppData版と古いショートカットを削除します。続行しますか？",
        0x00000001u | 0x00000040u) == 1;

    private static bool ConfirmPerMachineLocationRepair(
        string currentInstallRoot,
        string expectedInstallRoot) => MessageBox(
        "Shisuiの旧MSIが想定外の場所にインストールされています。\n\n" +
        $"現在: {currentInstallRoot}\n" +
        $"移行先: {expectedInstallRoot}\n\n" +
        "設定とログを保持したままProgram Filesへ修復移行し、完了後に旧インストール先を削除します。続行しますか？",
        0x00000001u | 0x00000040u) == 1;

    private static void ShowInformation(string message) => _ = MessageBox(message, 0x00000000u | 0x00000040u);

    private static void ShowError(string message) => _ = MessageBox(message, 0x00000000u | 0x00000010u);

    private static int MessageBox(string message, uint type) =>
        MessageBoxW(IntPtr.Zero, message, "Shisui セキュリティ移行", type | 0x00010000u);

    private static string PendingFilePath => Path.Combine(AppPaths.AppDataDirectory, PendingFileName);

    internal sealed record PendingMigration(string LegacyRoot, int ParentProcessId, string? InstalledExecutable);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int MessageBoxW(IntPtr windowHandle, string text, string caption, uint type);
}

/// <summary>Windows 限定モデル用 JSON シリアライズコンテキスト(NativeAOT/トリミング対応)。</summary>
[SupportedOSPlatform("windows")]
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(WindowsPerMachineMigration.PendingMigration))]
internal sealed partial class WindowsPerMachineMigrationJsonContext : JsonSerializerContext;
