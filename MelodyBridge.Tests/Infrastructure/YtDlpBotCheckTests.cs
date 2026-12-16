using MelodyBridge.Infrastructure.Downloaders;
using MelodyBridge.Tests.Integration;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// YouTube bot-check recovery in the shared yt-dlp runner. The scripted
/// runner replays yt-dlp results and the recording delay captures the
/// waits, so the sequence is pinned without real processes or sleeps.
/// The bot-check stderr is the exact shape yt-dlp printed on the host,
/// curly apostrophe included.
/// </summary>
[TestFixture]
public class YtDlpBotCheckTests
{
    private const string BotCheckStderr =
        "ERROR: [youtube] FNdC_3LR2AI: Sign in to confirm you\u2019re not a bot. " +
        "This helps protect our community. Use --cookies-from-browser or --cookies " +
        "for the authentication.";

    private const string BotCheckStraightQuoteStderr =
        "ERROR: [youtube] abc: Sign in to confirm you're not a bot";

    private static readonly string[] DownloadArgs = ["-f", "bestaudio/best", "https://youtu.be/abc"];
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(5);

    private sealed class ScriptedRunner
    {
        private readonly Queue<(int exit, string stdout, string stderr)> _results;

        public ScriptedRunner(params (int exit, string stdout, string stderr)[] results)
            => _results = new Queue<(int exit, string stdout, string stderr)>(results);

        public List<string?> PlayerClients { get; } = new();

        public Task<(int exit, string stdout, string stderr)> Run(
            IReadOnlyList<string> arguments, TimeSpan timeout,
            CancellationToken ct, string? playerClient)
        {
            PlayerClients.Add(playerClient);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class RecordingDelay
    {
        public List<TimeSpan> Delays { get; } = new();

        public Task Delay(TimeSpan delay, CancellationToken ct)
        {
            Delays.Add(delay);
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private static (int exit, string stdout, string stderr) Failed(string stderr)
        => (1, "", stderr);

    private static (int exit, string stdout, string stderr) Succeeded()
        => (0, "{}", "");

    private static Task<(int exit, string stdout, string stderr)> RecoverAsync(
        ScriptedRunner runner, RecordingDelay delay, bool allowAlternateClient,
        CancellationToken ct = default)
        => YtDlpProcess.RunWithBotCheckRecoveryAsync(
            DownloadArgs, AttemptTimeout, ct, runner.Run, delay.Delay,
            allowAlternateClient, log: null);

    [Test]
    public void BotCheck_CurlyQuoteMessage_IsDetected()
        => Assert.That(YtDlpProcess.IsBotCheckFailure(BotCheckStderr), Is.True);

    [Test]
    public void BotCheck_StraightQuoteMessage_IsDetected()
        => Assert.That(YtDlpProcess.IsBotCheckFailure(BotCheckStraightQuoteStderr), Is.True);

    [Test]
    public void BotCheckRecoveryLogLines_AreDetectedByTheLiveSkipHelper()
    {
        // The exact lines YtDlpProcess logs before the cooldown retry and
        // before the alternate-client retry. After a recovered extraction
        // the failure text carries none of the yt-dlp bot-check wording,
        // so the live tests can only recognise a refused runner from
        // these log lines.
        Assert.Multiple(() =>
        {
            Assert.That(DownloadManagerLiveTests.IsYouTubeBotCheck(
                "Warning: YtDlpDownloader: YouTube bot-check during yt-dlp extraction; " +
                "waiting 90 seconds before retrying at full quality"), Is.True);
            Assert.That(DownloadManagerLiveTests.IsYouTubeBotCheck(
                "Warning: YtDlpDownloader: YouTube bot-check persists after the cooldown; " +
                "retrying with player_client=tv_simply as a last resort"), Is.True);
            Assert.That(DownloadManagerLiveTests.IsYouTubeBotCheck(
                "yt-dlp found no audio at or above the requested 300 kbps minimum"), Is.False,
                "the floor message alone must not skip: no bot-check, no skip");
        });
    }

    [Test]
    public void PrivateAndDeletedVideos_AreNotBotChecks()
    {
        Assert.Multiple(() =>
        {
            Assert.That(YtDlpProcess.IsBotCheckFailure(
                "ERROR: [youtube] xyz: Private video. Sign in if you've been granted access"),
                Is.False, "a private video also mentions sign-in");
            Assert.That(YtDlpProcess.IsBotCheckFailure(
                "ERROR: [youtube] xyz: Video unavailable"), Is.False);
            Assert.That(YtDlpProcess.IsBotCheckFailure(""), Is.False);
        });
    }

    [Test]
    public async Task BotCheckThenSuccess_RetriesDefaultClientAfterCooldown()
    {
        var runner = new ScriptedRunner(Failed(BotCheckStderr), Succeeded());
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(0));
            Assert.That(runner.PlayerClients, Is.EqualTo(new string?[] { null, null }),
                "the cooldown retry stays on the default client at full quality");
            Assert.That(delay.Delays, Is.EqualTo(new[] { YtDlpProcess.BotCheckCooldown }));
        });
    }

    [Test]
    public async Task BotCheckTwice_DownloadsFallBackToAlternateClientLast()
    {
        var runner = new ScriptedRunner(
            Failed(BotCheckStderr), Failed(BotCheckStderr), Succeeded());
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(0));
            Assert.That(runner.PlayerClients,
                Is.EqualTo(new string?[] { null, null, YtDlpProcess.AlternatePlayerClient }));
            Assert.That(delay.Delays, Is.EqualTo(new[] { YtDlpProcess.BotCheckCooldown }),
                "only the cooldown waits; the last resort runs immediately");
        });
    }

    [Test]
    public async Task BotCheckTwice_SearchVariantNeverUsesTheAlternateClient()
    {
        var runner = new ScriptedRunner(Failed(BotCheckStderr), Failed(BotCheckStderr));
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(1));
            Assert.That(runner.PlayerClients, Is.EqualTo(new string?[] { null, null }));
            Assert.That(delay.Delays, Is.EqualTo(new[] { YtDlpProcess.BotCheckCooldown }));
        });
    }

    [Test]
    public async Task TransientThenSuccess_RetriesOnceAfterTheShortDelay()
    {
        var runner = new ScriptedRunner(
            Failed("ERROR: unable to download video data: HTTP Error 403: Forbidden"),
            Succeeded());
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(0));
            Assert.That(runner.PlayerClients, Is.EqualTo(new string?[] { null, null }));
            Assert.That(delay.Delays, Is.EqualTo(new[] { YtDlpProcess.TransientRetryDelay }));
        });
    }

    [Test]
    public async Task BotCheckThenTransient_UsesBothWaitsOnceEach()
    {
        var runner = new ScriptedRunner(
            Failed(BotCheckStderr),
            Failed("ERROR: HTTP Error 503: Service Unavailable"),
            Succeeded());
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(0));
            Assert.That(delay.Delays, Is.EqualTo(new[]
            {
                YtDlpProcess.BotCheckCooldown,
                YtDlpProcess.TransientRetryDelay,
            }));
        });
    }

    [Test]
    public async Task RealError_IsNotRetried()
    {
        var runner = new ScriptedRunner(Failed("ERROR: [youtube] xyz: Video unavailable"));
        var delay = new RecordingDelay();

        var result = await RecoverAsync(runner, delay, allowAlternateClient: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.exit, Is.EqualTo(1));
            Assert.That(runner.PlayerClients, Has.Count.EqualTo(1));
            Assert.That(delay.Delays, Is.Empty);
        });
    }

    [Test]
    public void CancellationDuringCooldown_StopsWithoutAnotherAttempt()
    {
        var runner = new ScriptedRunner(Failed(BotCheckStderr), Succeeded());
        using var cts = new CancellationTokenSource();

        Func<TimeSpan, CancellationToken, Task> cancellingDelay = (delay, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await YtDlpProcess.RunWithBotCheckRecoveryAsync(
                DownloadArgs, AttemptTimeout, cts.Token, runner.Run, cancellingDelay,
                allowAlternateClient: true, log: null));
        Assert.That(runner.PlayerClients, Has.Count.EqualTo(1));
    }

    [Test]
    public void BuildProcessArguments_AddsExtractorArgsOnlyForTheAlternateClient()
    {
        string[] own = ["-f", "bestaudio/best", "https://youtu.be/abc"];

        var plain = YtDlpProcess.BuildProcessArguments(own, playerClient: null);
        var alternate = YtDlpProcess.BuildProcessArguments(own, YtDlpProcess.AlternatePlayerClient);

        Assert.Multiple(() =>
        {
            Assert.That(plain, Does.Not.Contain("--extractor-args"));
            Assert.That(alternate, Does.Contain("--extractor-args"));
            Assert.That(alternate,
                Does.Contain($"youtube:player_client={YtDlpProcess.AlternatePlayerClient}"));
            Assert.That(alternate.TakeLast(own.Length), Is.EqualTo(own),
                "the call's own arguments stay last, after every global flag");
            var extractorIndex = alternate.ToList().IndexOf("--extractor-args");
            Assert.That(extractorIndex, Is.LessThan(alternate.Count - own.Length),
                "global flags precede the URL");
        });
    }

    [Test]
    public void Cooldown_FitsTheDefaultPluginBudget()
    {
        // The plugin budget bounds search plus download (240s default).
        // One cooldown, one short retry delay and two fast bot-check
        // failures must leave room for a real download attempt.
        var worstWaits = YtDlpProcess.BotCheckCooldown + YtDlpProcess.TransientRetryDelay;

        Assert.That(worstWaits, Is.LessThan(TimeSpan.FromMinutes(4) - TimeSpan.FromMinutes(2)));
    }
}
