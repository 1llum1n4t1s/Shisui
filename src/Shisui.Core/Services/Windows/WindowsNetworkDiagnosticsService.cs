using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using Shisui.Core.Interfaces;
using Shisui.Core.Models;

namespace Shisui.Core.Services.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsNetworkDiagnosticsService : INetworkDiagnosticsService
{
    private const int MinimumPingCount = 1;
    private const int MaximumPingCount = 100;

    /// <summary>トレースルートの各ホップ ping を並列実行する際の同時実行数上限。</summary>
    private const int MaxConcurrentHopPings = 8;

    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);

    private readonly ICommandExecutor _executor;
    private readonly Func<string, TimeSpan, CancellationToken, Task<(IPStatus Status, long RoundtripTime)>> _sendPing;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public WindowsNetworkDiagnosticsService(ICommandExecutor executor)
        : this(executor, SendPingAsync, Task.Delay)
    {
    }

    /// <summary>テストは ICMP の送信と間隔の待機を差し替える。</summary>
    internal WindowsNetworkDiagnosticsService(
        ICommandExecutor executor,
        Func<string, TimeSpan, CancellationToken, Task<(IPStatus Status, long RoundtripTime)>> sendPing,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _executor = executor;
        _sendPing = sendPing;
        _delay = delay;
    }

    /// <summary>
    /// <see cref="Ping"/> をプロセス内で逐次実行する。<see cref="PingResult.RawOutput"/> は各回の
    /// STATUS=/RTT= 行 (例外は STATUS=-1) で、数値だけなのでロケールに依存しない。
    /// </summary>
    public async Task<PingResult> PingAsync(string host, int count, CancellationToken ct = default)
    {
        try
        {
            ValidatePingArguments(host, count);
        }
        catch (ArgumentException ex)
        {
            return PingResult.Failed(host, ex.Message);
        }

        var lines = new List<string>(count * 2);
        var replies = new List<string>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                var status = -1;
                var roundtrip = string.Empty;
                try
                {
                    var reply = await _sendPing(host, PingTimeout, ct);
                    status = (int)reply.Status;
                    if (reply.Status == IPStatus.Success)
                    {
                        roundtrip = reply.RoundtripTime.ToString(CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception)
                {
                    // 名前解決や送信の例外はその回の失敗にする。キャンセルは直後の確認で呼び出し元へ伝える。
                }

                ct.ThrowIfCancellationRequested();
                var statusText = status.ToString(CultureInfo.InvariantCulture);
                lines.Add("STATUS=" + statusText);
                lines.Add("RTT=" + roundtrip);
                replies.Add(roundtrip.Length == 0 ? statusText : $"{statusText}:{roundtrip}");

                var remaining = PingInterval - Stopwatch.GetElapsedTime(started);
                if (i < count - 1 && remaining > TimeSpan.Zero)
                {
                    await _delay(remaining, ct);
                }
            }
        }
        finally
        {
            LoggerBootstrap.Log.Info(
                $"Ping operation={LoggerBootstrap.OperationId} host={host} count={count} " +
                $"canceled={ct.IsCancellationRequested} status:rttMs={string.Join(',', replies)}");
        }

        return WindowsPingResultParser.Parse(string.Join("\r\n", lines), host, count);
    }

    /// <summary>
    /// 経路 (ホップ IP) を <c>Test-NetConnection -TraceRoute</c> で取得し、各ホップの往復時間は
    /// <see cref="PingAsync"/> を 1 回ずつ呼んで個別に求める (tracert.exe のロケール依存テキストを
    /// パースしないための設計。中継ルーターが ICMP に応答しない場合、そのホップの往復時間は null になる
    /// が、これは通常のトレースルートでも起きる挙動)。
    /// </summary>
    public async Task<TraceRouteResult> TraceRouteAsync(string host, int maxHops, CancellationToken ct = default)
    {
        string arguments;
        try
        {
            arguments = WindowsTraceRouteCommandBuilder.BuildArguments(host, maxHops);
        }
        catch (ArgumentException ex)
        {
            return new TraceRouteResult(false, host, [], ex.Message);
        }

        var routeResult = await _executor.RunAsync(WindowsTraceRouteCommandBuilder.FileName, arguments, ct);

        if (!routeResult.Success)
        {
            return new TraceRouteResult(false, host, [], routeResult.StandardError);
        }

        var hopAddresses = WindowsTraceRouteParser.ParseHopAddresses(routeResult.StandardOutput);

        // 各ホップの ping は独立した宛先への測定で、逐次実行だと無応答ホップのタイムアウトがホップ数 (最大 maxHops) 分
        // 積み上がる。ただし全ホップを無制限に並列実行すると ICMP の一斉送信が大きくなるため、同時実行数を絞る。
        using var throttle = new SemaphoreSlim(MaxConcurrentHopPings);
        var pingTasks = hopAddresses.Select(async address =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await PingAsync(address, count: 1, ct);
            }
            finally
            {
                throttle.Release();
            }
        });
        var pings = await Task.WhenAll(pingTasks);

        var hops = new List<TraceRouteHop>(hopAddresses.Count);
        for (var i = 0; i < hopAddresses.Count; i++)
        {
            hops.Add(new TraceRouteHop(i + 1, hopAddresses[i], pings[i].AverageRoundtripMs));
        }

        return new TraceRouteResult(hops.Count > 0, host, hops, routeResult.StandardOutput);
    }

    private static void ValidatePingArguments(string host, int count)
    {
        if (host.Contains('"'))
        {
            throw new ArgumentException("ホスト名にダブルクオート (\") を含めることはできません。", nameof(host));
        }

        if (count is < MinimumPingCount or > MaximumPingCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count),
                count,
                $"ping 回数は {MinimumPingCount}～{MaximumPingCount} の範囲で指定してください。");
        }
    }

    private static async Task<(IPStatus Status, long RoundtripTime)> SendPingAsync(
        string host, TimeSpan timeout, CancellationToken ct)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, timeout, cancellationToken: ct);
        return (reply.Status, reply.RoundtripTime);
    }
}
