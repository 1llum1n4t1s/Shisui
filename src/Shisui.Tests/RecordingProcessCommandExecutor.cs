using Shisui.Core.Services;

namespace Shisui.Tests;

/// <summary>診断ログの書き込みを記録する <see cref="ProcessCommandExecutor"/>。</summary>
internal class RecordingProcessCommandExecutor : ProcessCommandExecutor
{
    public List<(string Message, bool Error)> Entries { get; } = [];

    protected override void WriteDiagnostic(string message, bool error) => Entries.Add((message, error));
}
