using System.IO;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-13 ユーザー指摘「現在、大多数がエラーとなるため、エラーとならないようなルートを考えてほしい」:
/// 時間をおけば通る失敗（つながらない・時間切れ・404・5xx・混み合い）は自動でやり直し、ほかはエラーのまま残す。
/// </summary>
public sealed class DownloadAutoRetryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void TemporaryHttpFailures_AreRetried(HttpStatusCode? code) =>
        Assert.True(DownloadService.IsTemporaryFailure(new HttpRequestException("x", null, code)));

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Gone)]
    public void PermanentHttpFailures_AreNotRetried(HttpStatusCode code) =>
        Assert.False(DownloadService.IsTemporaryFailure(new HttpRequestException("x", null, code)));

    [Fact]
    public void Timeouts_AndDroppedConnections_AreRetried()
    {
        Assert.True(DownloadService.IsTemporaryFailure(new TaskCanceledException()));
        Assert.True(DownloadService.IsTemporaryFailure(new TimeoutException()));
        Assert.True(DownloadService.IsTemporaryFailure(new IOException("切れた", new HttpRequestException())));
        // 包まれていても中の原因で決める
        Assert.True(DownloadService.IsTemporaryFailure(new InvalidOperationException("包み", new HttpRequestException("x", null, HttpStatusCode.BadGateway))));
    }

    [Fact]
    public void SettingsAndDiskProblems_AreNotRetried()
    {
        Assert.False(DownloadService.IsTemporaryFailure(new InvalidOperationException("保存先が未設定です。")));
        Assert.False(DownloadService.IsTemporaryFailure(new UnauthorizedAccessException()));
        Assert.False(DownloadService.IsTemporaryFailure(new IOException("ディスクがいっぱいです")));
    }

    [Fact]
    public void RetriesThreeTimes_WithGrowingWaits()
    {
        Assert.Equal(3, DownloadService.AutoRetryDelays.Count);
        Assert.True(DownloadService.AutoRetryDelays.Zip(DownloadService.AutoRetryDelays.Skip(1)).All(p => p.First < p.Second));
    }
}
