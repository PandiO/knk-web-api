using knkwebapi_v2.Properties;
using Microsoft.EntityFrameworkCore;

namespace knkwebapi_v2.Services.LocationRetention;

/// <summary>
/// Gives the Location of a deleted landmark its default name back (PandiO/knk-workspace#1055), so the Location retention
/// check (KNG-80) lists it like any other unused Location.
/// </summary>
public interface ILocationRelease
{
    /// <summary>
    /// Sets the Location's name to <see cref="LocationReferenceGraph.DefaultName"/> when nothing uses it any more: no
    /// foreign key in the EF model and no game setting names it. Call it after the owner's row is deleted. Returns whether
    /// the name changed: a missing Location, one that already has the default name and one still in use are left alone.
    /// A failed save is logged and never thrown, so it can't fail the delete that came before it.
    /// </summary>
    Task<bool> ReleaseAsync(int locationId, CancellationToken ct = default);
}

/// <summary>
/// The orphan check lists only Locations with the default name, because a name means someone kept the Location on purpose
/// (developer decision 2026-10-09). A landmark's pin is named by the code, not by staff: a copy of another domain's
/// Location keeps that Location's name (LD17), a blank embedded pin gets the landmark's name and <c>/knk landmark
/// create</c> sends the landmark's name. Without this, a deleted landmark's Location would never be listed (developer
/// decision 2026-12-04 on #1055, landmark-domain DESIGN LD27: reset the name on delete, landmarks only; a plain
/// domain's Location keeps a name staff gave it).
/// <para>
/// An open form draft that names the Location does not stop the reset: the check itself skips the Location while the
/// draft is open and lists it once the draft is finished or gone. Every other <see cref="ILocationReferenceSource"/>
/// (game settings, and any source added later) keeps the name.
/// </para>
/// </summary>
public sealed class LocationRelease : ILocationRelease
{
    private readonly KnKDbContext _context;
    private readonly IEnumerable<ILocationReferenceSource> _referenceSources;
    private readonly ILogger<LocationRelease> _logger;

    public LocationRelease(KnKDbContext context, IEnumerable<ILocationReferenceSource> referenceSources, ILogger<LocationRelease> logger)
    {
        _context = context;
        _referenceSources = referenceSources;
        _logger = logger;
    }

    public async Task<bool> ReleaseAsync(int locationId, CancellationToken ct = default)
    {
        var location = await _context.Locations.FirstOrDefaultAsync(l => l.Id == locationId, ct);
        if (location == null || HasDefaultName(location.Name)) return false;

        if (await _context.Locations.Where(l => l.Id == locationId).AnyAsync(LocationReferenceGraph.HasAnyRelation(_context), ct))
            return false;

        foreach (var source in _referenceSources)
        {
            if (source is FormDraftLocationReferenceSource) continue;
            if ((await source.FindReferencedLocationIdsAsync(ct)).ContainsKey(locationId)) return false;
        }

        var previousName = location.Name;
        location.Name = LocationReferenceGraph.DefaultName;
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // The owner is already deleted; the Location keeps its name, as before #1055, and can be renamed by hand.
            location.Name = previousName;
            _context.Entry(location).State = EntityState.Unchanged;
            _logger.LogWarning(ex, "Could not give Location {LocationId} its default name back after its owner was deleted", locationId);
            return false;
        }

        _logger.LogInformation("Location {LocationId} (\"{Name}\") lost its owner and is named {DefaultName} again, for the orphan check",
            locationId, previousName, LocationReferenceGraph.DefaultName);
        return true;
    }

    /// <summary>The in-memory form of <see cref="LocationReferenceGraph.HasDefaultName"/>.</summary>
    private static bool HasDefaultName(string? name) =>
        name == null || name.Trim() == "" || name == LocationReferenceGraph.DefaultName;
}
