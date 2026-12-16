using System.Net;
using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shisui.Core.Services.Windows;

namespace Shisui.Tests;

[TestClass]
[SupportedOSPlatform("windows")]
public sealed class WindowsPerMachineMigrationDownloadTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(30);

    private readonly string testRoot = Path.Combine(Path.GetTempPath(), "Shisui.Tests", Guid.NewGuid().ToString("N"));

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(testRoot);

    [TestCleanup]
    public void Cleanup() => Directory.Delete(testRoot, recursive: true);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadMsiAsync_ServerStopsResponding_ReportsTimeout(bool headersArrive)
    {
        var download = WindowsPerMachineMigration.DownloadMsiAsync(
            new StubHandler(headersArrive, new ScriptedStream(TimeSpan.Zero, stall: true, "MSI"u8.ToArray())),
            Path.Combine(testRoot, "stalled.msi"),
            ShortTimeout,
            CancellationToken.None);

        Assert.AreSame(download, await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(10))), "受信待ちが終わりません。");
        var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() => download);
        StringAssert.Contains(exception.Message, "タイムアウト");
        Assert.IsTrue(WindowsPerMachineMigration.IsReportableFailure(exception));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadMsiAsync_CallerCancels_PropagatesCancellation(bool headersArrive)
    {
        using var cancellation = new CancellationTokenSource(ShortTimeout);

        await Assert.ThrowsAsync<OperationCanceledException>(() => WindowsPerMachineMigration.DownloadMsiAsync(
            new StubHandler(headersArrive, new ScriptedStream(TimeSpan.Zero, stall: true, "MSI"u8.ToArray())),
            Path.Combine(testRoot, "canceled.msi"),
            LongTimeout,
            cancellation.Token));
    }

    [TestMethod]
    public async Task DownloadMsiAsync_SlowButSteadyBody_IsNotLimitedByTotalDuration()
    {
        // 各区間は上限より短く、合計は上限を超える。
        var chunks = Enumerable.Range(0, 6).Select(i => new[] { (byte)i }).ToArray();

        await using var msi = await WindowsPerMachineMigration.DownloadMsiAsync(
            new StubHandler(true, new ScriptedStream(TimeSpan.FromMilliseconds(300), stall: false, chunks)),
            Path.Combine(testRoot, "slow.msi"),
            TimeSpan.FromSeconds(1.5),
            CancellationToken.None);

        var content = new byte[msi.Length];
        await msi.ReadExactlyAsync(content);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3, 4, 5 }, content);
    }

    private sealed class StubHandler(bool headersArrive, Stream body) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!headersArrive)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        }
    }

    /// <summary>指定した間隔で区間を返し、出し切った後は終端か無応答になる応答本体。</summary>
    private sealed class ScriptedStream(TimeSpan interval, bool stall, params byte[][] chunks) : Stream
    {
        private int next;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (next == chunks.Length)
            {
                if (stall)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return 0;
            }

            await Task.Delay(interval, cancellationToken);
            var chunk = chunks[next++];
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
