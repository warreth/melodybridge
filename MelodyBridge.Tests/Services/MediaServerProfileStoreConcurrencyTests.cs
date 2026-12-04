using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// Settings and the v1 API write the same JSON list. Concurrent saves must
/// not lose one of the two profiles.
/// </summary>
[TestFixture]
[NonParallelizable]
public class MediaServerProfileStoreConcurrencyTests
{
    [Test]
    public async Task ConcurrentSaves_KeepBothProfiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mb-profiles-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<MelodyBridgeDbContext>(options =>
                options.UseSqlite($"Data Source={path};Pooling=False"));
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
                await db.Database.EnsureCreatedAsync();

            var settings = new SettingsStore(factory);
            var profiles = new MediaServerProfileStore(settings);
            var one = new MediaServerProfile
            {
                Id = "one", Name = "One", Kind = "Jellyfin",
                BaseUrl = "http://one.test", ApiKey = "one-key",
            };
            var two = new MediaServerProfile
            {
                Id = "two", Name = "Two", Kind = "Subsonic",
                BaseUrl = "http://two.test", ApiKey = "two-password",
            };

            await Task.WhenAll(profiles.SaveAsync(one), profiles.SaveAsync(two));

            var stored = await profiles.GetAllAsync();
            Assert.Multiple(() =>
            {
                Assert.That(stored.Select(profile => profile.Id), Does.Contain("one"));
                Assert.That(stored.Select(profile => profile.Id), Does.Contain("two"));
            });
        }
        finally
        {
            try { File.Delete(path); } catch { }
            try { File.Delete(path + "-wal"); } catch { }
            try { File.Delete(path + "-shm"); } catch { }
        }
    }
}
