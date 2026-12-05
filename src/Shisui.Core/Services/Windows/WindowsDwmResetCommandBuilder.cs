namespace Shisui.Core.Services.Windows;

/// <summary>DWM の再起動コマンドを組み立てる (純粋。プロセス実行はしない)。</summary>
public static class WindowsDwmResetCommandBuilder
{
    public const string FileName = "taskkill";

    /// <summary>dwm.exe を強制終了する。Winlogon が自動的に再起動する。</summary>
    public const string Arguments = "/f /im dwm.exe";
}
