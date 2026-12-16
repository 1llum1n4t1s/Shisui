using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shisui.Core.Interfaces;
using Shisui.Core.Models;
using Shisui.Core.Services.Windows;

namespace Shisui.Tests;

[SupportedOSPlatform("windows")]
[TestClass]
public class WindowsNetworkDiagnosticsServiceTests
{
    [TestMethod]
    [DataRow("x\" ; Start-Process calc ; \"", 4, "ホスト名にダブルクオート (\") を含めることはできません。")]
    [DataRow("1.1.1.1", 0, "ping 回数は 1～100 の範囲で指定してください。")]
    [DataRow("1.1.1.1", 101, "ping 回数は 1～100 の範囲で指定してください。")]
    public async Task PingAsync_RejectedArguments_ReturnsFailedWithoutSending(string host, int count, string message)
    {
        var sends = 0;
        var service = CreateService((_, _, _) =>
        {
            sends++;
            return Task.FromResult((IPStatus.Success, 1L));
        });

        var result = await service.PingAsync(host, count);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.RawOutput, message);
        Assert.AreEqual(0, sends);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(100)]
    public async Task PingAsync_CountAtBounds_SendsThatManyAndWaitsOnlyBetween(int count)
    {
        var sends = new List<(string, TimeSpan)>();
        var delays = new List<TimeSpan>();
        var service = CreateService(
            (host, timeout, _) =>
            {
                sends.Add((host, timeout));
                return Task.FromResult((IPStatus.Success, 1L));
            },
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var result = await service.PingAsync("example.com", count);

        Assert.AreEqual(count, result.Received);
        Assert.AreEqual(count, sends.Count);
        Assert.IsTrue(sends.All(send => send == ("example.com", TimeSpan.FromSeconds(1))));
        Assert.AreEqual(count - 1, delays.Count);
        Assert.IsTrue(delays.All(delay => delay > TimeSpan.Zero && delay <= TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public async Task PingAsync_FailureAndException_CountAsFailedProbes()
    {
        var replies = new Queue<Func<(IPStatus, long)>>([
            () => (IPStatus.Success, 10),
            () => (IPStatus.TimedOut, 0),
            () => throw new PingException("name resolution failed"),
            () => (IPStatus.Success, 30),
        ]);
        var service = CreateService((_, _, _) => Task.FromResult(replies.Dequeue()()));

        var result = await service.PingAsync("example.com", 4);

        Assert.AreEqual(4, result.Sent);
        Assert.AreEqual(2, result.Received);
        Assert.AreEqual(20, result.AverageRoundtripMs);
        Assert.AreEqual(
            "STATUS=0\r\nRTT=10\r\nSTATUS=11010\r\nRTT=\r\nSTATUS=-1\r\nRTT=\r\nSTATUS=0\r\nRTT=30",
            result.RawOutput);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PingAsync_CanceledWhileSending_Throws(bool sendThrows)
    {
        using var cancellation = new CancellationTokenSource();
        var sends = 0;
        var service = CreateService((_, _, _) =>
        {
            sends++;
            cancellation.Cancel();
            return sendThrows
                ? throw new PingException("aborted")
                : Task.FromResult((IPStatus.TimedOut, 0L));
        });

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => service.PingAsync("example.com", 3, cancellation.Token));

        Assert.AreEqual(1, sends);
    }

    private static WindowsNetworkDiagnosticsService CreateService(
        Func<string, TimeSpan, CancellationToken, Task<(IPStatus, long)>> send,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(new UnusedExecutor(), send, delay ?? ((_, _) => Task.CompletedTask));

    private sealed class UnusedExecutor : ICommandExecutor
    {
        public Task<CommandExecutionResult> RunAsync(string fileName, string arguments, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
