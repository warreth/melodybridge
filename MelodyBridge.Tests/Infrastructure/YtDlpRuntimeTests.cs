using MelodyBridge.Infrastructure.Downloaders;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// yt-dlp needs a JavaScript runtime for YouTube player extraction on
/// current releases. The process runner enables the first one it can find.
/// </summary>
[TestFixture]
public class YtDlpRuntimeTests
{
    [Test]
    public void JsRuntimeArguments_EnableTheRuntimeOnPath()
    {
        var runtime = YtDlpProcess.JsRuntimeName;
        if (runtime is null)
            Assert.Ignore("No deno, node, bun or qjs runtime is installed.");

        Assert.That(
            YtDlpProcess.JsRuntimeArguments,
            Is.EqualTo(new[] { "--js-runtimes", runtime }));
    }
}
