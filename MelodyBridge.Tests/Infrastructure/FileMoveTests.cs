using MelodyBridge.Infrastructure.Files;

namespace MelodyBridge.Tests.Infrastructure;

[TestFixture]
public class FileMoveTests
{
    private string _dir = null!;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"mb-move-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void MoveAcrossDevices_WhenTargetAlreadyExists_ThrowsAndPreservesBothFiles()
    {
        var source = Path.Combine(_dir, "source.flac");
        var target = Path.Combine(_dir, "target.flac");
        File.WriteAllText(source, "source-bytes");
        File.WriteAllText(target, "target-bytes");

        Assert.Throws<IOException>(() => FileMove.MoveAcrossDevices(source, target));

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(source), Is.True);
            Assert.That(File.ReadAllText(source), Is.EqualTo("source-bytes"));
            Assert.That(File.ReadAllText(target), Is.EqualTo("target-bytes"));
        });
    }
}
