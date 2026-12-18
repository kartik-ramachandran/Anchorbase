using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;

namespace Anchorbase.Api.Data;

/// <summary>
/// A database knows its region: the first server to use it writes the region down, and every server after checks it.
/// A server for one region pointed by mistake at another region's database refuses to use it, rather than mixing
/// data across borders the projects were promised.
/// </summary>
public static class RegionGuard
{
    public static void Check(AnchorDb db, string region, string which)
    {
        var stamp = db.RegionStamps.SingleOrDefault(s => s.Id == 1);
        if (stamp is null)
        {
            db.RegionStamps.Add(new RegionStamp { Id = 1, Region = region, StampedAt = Clock.Now() });
            try { db.SaveChanges(); }
            catch (Microsoft.EntityFrameworkCore.DbUpdateException) { db.ChangeTracker.Clear(); stamp = db.RegionStamps.Single(s => s.Id == 1); }
        }

        if (stamp is not null && !string.Equals(stamp.Region, region, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{which} belongs to region '{stamp.Region}', but this server serves '{region}'. Check the connection string and Anchorbase:Region; data does not cross regions.");
    }
}
