using AutoMapper;
using knkwebapi_v2.Configuration;
using knkwebapi_v2.Dtos;
using knkwebapi_v2.Mapping;
using knkwebapi_v2.Models;
using knkwebapi_v2.Properties;
using knkwebapi_v2.Repositories;
using knkwebapi_v2.Services;
using knkwebapi_v2.Services.Interfaces;
using knkwebapi_v2.Services.LocationRetention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace knkwebapi_v2.Tests.Services;

/// <summary>
/// PandiO/knk-workspace#1055: a deleted landmark's Location gets the default name back when nothing else uses it, so the
/// Location retention check (KNG-80), which lists only default-named Locations, finds it (developer decision 2026-12-04,
/// option 2, landmarks only). EF InMemory.
/// </summary>
public class LocationReleaseTests
{
    private readonly string _db = $"location-release-{Guid.NewGuid()}";
    private static readonly DateTime LongAgo = DateTime.UtcNow.AddDays(-60);

    private KnKDbContext NewContext() =>
        new(new DbContextOptionsBuilder<KnKDbContext>().UseInMemoryDatabase(_db, b => b.EnableNullChecks(false)).Options);

    private static ILocationReferenceSource[] Sources(KnKDbContext context) =>
        new ILocationReferenceSource[] { new GameSettingsLocationReferenceSource(context), new FormDraftLocationReferenceSource(context) };

    private static LocationRelease NewRelease(KnKDbContext context) =>
        new(context, Sources(context), NullLogger<LocationRelease>.Instance);

    private async Task<int> AddLocationAsync(string? name)
    {
        await using var context = NewContext();
        var location = new Location { Name = name, World = "world", X = 10, Y = 64, Z = -20, CreatedAt = LongAgo };
        context.Locations.Add(location);
        await context.SaveChangesAsync();
        return location.Id;
    }

    private async Task<string?> NameOfAsync(int locationId)
    {
        await using var context = NewContext();
        return (await context.Locations.AsNoTracking().SingleAsync(l => l.Id == locationId)).Name;
    }

    private async Task<bool> ReleaseAsync(int locationId)
    {
        await using var context = NewContext();
        return await NewRelease(context).ReleaseAsync(locationId);
    }

    // ===== The rule =====

    [Fact]
    public async Task ANamedLocation_NothingUses_GetsTheDefaultName()
    {
        var id = await AddLocationAsync("Market Square");

        Assert.True(await ReleaseAsync(id));
        Assert.Equal("Location", await NameOfAsync(id));
    }

    [Fact]
    public async Task ALocation_AnotherDomainUses_KeepsItsName()
    {
        var id = await AddLocationAsync("Market Square");
        await using (var context = NewContext())
        {
            context.Towns.Add(new Town { Name = "Cinix", LocationId = id });
            await context.SaveChangesAsync();
        }

        Assert.False(await ReleaseAsync(id));
        Assert.Equal("Market Square", await NameOfAsync(id));
    }

    [Fact]
    public async Task ALocation_AGameSettingNames_KeepsItsName()
    {
        var id = await AddLocationAsync("Hub spawn");
        await using (var context = NewContext())
        {
            context.GameSettings.Add(new GameSettings
            {
                HubSettingsJson = $"{{\"domainId\":4,\"spawnReference\":{{\"sourceType\":\"Location\",\"sourceId\":{id}}}}}"
            });
            await context.SaveChangesAsync();
        }

        Assert.False(await ReleaseAsync(id));
        Assert.Equal("Hub spawn", await NameOfAsync(id));
    }

    [Fact]
    public async Task AnOpenFormDraft_DoesNotKeepTheName()
    {
        // The orphan check itself skips the Location while the draft is open; the name no longer matters.
        var id = await AddLocationAsync("Well");
        await using (var context = NewContext())
        {
            context.FormSubmissionProgresses.Add(new FormSubmissionProgress
            {
                Status = "Paused",
                AllStepsDataJson = $"{{\"0\":{{\"Name\":\"Well\",\"LocationId\":{id}}}}}"
            });
            await context.SaveChangesAsync();
        }

        Assert.True(await ReleaseAsync(id));
        Assert.Equal("Location", await NameOfAsync(id));
    }

    [Fact]
    public async Task AMissingLocation_OrOneWithTheDefaultName_IsLeftAlone()
    {
        var unnamed = await AddLocationAsync(null);
        var blank = await AddLocationAsync("  ");
        var plain = await AddLocationAsync("Location");

        Assert.False(await ReleaseAsync(999));
        Assert.False(await ReleaseAsync(unnamed));
        Assert.False(await ReleaseAsync(blank));
        Assert.False(await ReleaseAsync(plain));
        Assert.Equal((null, "  ", "Location"), (await NameOfAsync(unnamed), await NameOfAsync(blank), await NameOfAsync(plain)));
    }

    // ===== End to end: landmark delete, then the orphan check =====

    [Fact]
    public async Task ALandmarkOnATownsSpawn_IsDeleted_AndTheOrphanCheckListsItsCopiedLocation()
    {
        // The smoke test's case: the landmark's pin was the town's "Market Square", so the landmark got a copy (LD17).
        var townSpawn = await AddLocationAsync("Market Square");
        await using (var context = NewContext())
        {
            context.Towns.Add(new Town { Id = 1, Name = "Cinix", Description = "t", WgRegionId = "domain_1", WorldName = "world", LocationId = townSpawn });
            // A copy is new; the developer's smoke run sets the grace period to 0 days to see it at once.
            context.LocationRetentionSettings.Add(new LocationRetentionSettings { GracePeriodDays = 0 });
            await context.SaveChangesAsync();
        }

        int landmarkId, copyId;
        await using (var context = NewContext())
        {
            var created = await NewLandmarkService(context).CreateAsync(new LandmarkCreateDto { Name = "Smoke scrap", LocationId = townSpawn });
            (landmarkId, copyId) = (created.Id, created.LocationId);
        }
        Assert.NotEqual(townSpawn, copyId);
        Assert.Equal("Market Square", await NameOfAsync(copyId));

        var whileItExists = await RunOrphanCheckAsync();
        Assert.True(whileItExists.Succeeded, whileItExists.Error);
        Assert.DoesNotContain(copyId, await OrphanLocationIdsAsync());

        await using (var context = NewContext())
        {
            await NewLandmarkService(context).DeleteAsync(landmarkId);
        }
        var afterDelete = await RunOrphanCheckAsync();

        Assert.True(afterDelete.Succeeded, afterDelete.Error);
        Assert.Equal(1, afterDelete.NewOrphans);
        Assert.Equal(new[] { copyId }, await OrphanLocationIdsAsync());
        Assert.Equal(("Location", "Market Square"), (await NameOfAsync(copyId), await NameOfAsync(townSpawn)));
    }

    private static LandmarkService NewLandmarkService(KnKDbContext context)
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddMaps(typeof(LandmarkMappingProfile).Assembly)).CreateMapper();
        var locations = new LocationRepository(context);
        return new LandmarkService(new LandmarkRepository(context), locations, new LocationService(locations, mapper), mapper,
            locationRelease: NewRelease(context));
    }

    private async Task<LocationRetentionRunDto> RunOrphanCheckAsync()
    {
        await using var context = NewContext();
        var service = new LocationRetentionService(context, Sources(context), new Mock<IPlayerNotificationQueue>().Object,
            new LocationRetentionRunGate(), NullLogger<LocationRetentionService>.Instance,
            Options.Create(new LocationRetentionOptions { BatchSize = 10, TimeZoneId = "UTC" }));
        return (await service.RunCheckAsync("manual", 1))!;
    }

    private async Task<List<int>> OrphanLocationIdsAsync()
    {
        await using var context = NewContext();
        return await context.LocationOrphans.AsNoTracking()
            .Where(o => o.Status == LocationOrphanStatus.Open)
            .Select(o => o.LocationId).OrderBy(i => i).ToListAsync();
    }
}
