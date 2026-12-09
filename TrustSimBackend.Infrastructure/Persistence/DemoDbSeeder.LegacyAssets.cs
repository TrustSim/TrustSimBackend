using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Entities.Sim;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder
{
    private async Task SeedLegacyVerificationAndSimsAsync(TrustSimDbContext source)
    {
        var accountIds = DbSeeder.GetDefaultAccounts().Select(account => account.Id).ToArray();
        var profiles = await source.UserProfiles.IgnoreQueryFilters().AsNoTracking()
            .Where(profile => accountIds.Contains(profile.UserAccountId)).ToListAsync();
        foreach (var profile in profiles)
        {
            var targetProfileId = await db.UserProfiles.IgnoreQueryFilters()
                .Where(value => value.UserAccountId == profile.UserAccountId)
                .Select(value => value.Id).SingleAsync();
            var reviews = await source.IdentityVerifications.IgnoreQueryFilters().AsNoTracking()
                .Where(review => review.UserProfileId == profile.Id).ToListAsync();
            foreach (var review in reviews)
            {
                if (await db.IdentityVerifications.IgnoreQueryFilters().AnyAsync(value => value.Id == review.Id))
                    continue;
                if (review.VerifiedByUserId.HasValue && !await db.UserAccounts.IgnoreQueryFilters()
                        .AnyAsync(value => value.Id == review.VerifiedByUserId))
                    throw new InvalidOperationException($"Legacy eKYC reviewer {review.VerifiedByUserId} is missing in demo.");
                review.UserProfileId = targetProfileId;
                db.IdentityVerifications.Add(review);
            }
        }
        await db.SaveChangesAsync();

        var ownerships = await source.SimOwnerships.IgnoreQueryFilters().AsNoTracking()
            .Where(value => accountIds.Contains(value.UserAccountId)).ToListAsync();
        foreach (var simId in ownerships.Select(value => value.SimNumberId).Distinct())
        {
            var sim = await source.SimNumbers.IgnoreQueryFilters().AsNoTracking().SingleAsync(value => value.Id == simId);
            if (!await db.SimNumbers.IgnoreQueryFilters().AnyAsync(value => value.Id == sim.Id))
            {
                if (await db.SimNumbers.IgnoreQueryFilters().AnyAsync(value => value.PhoneNumber == sim.PhoneNumber))
                    throw new InvalidOperationException($"Legacy SIM {sim.PhoneNumber} conflicts with a demo SIM.");
                var prefix = await source.PhonePrefixes.IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(value => value.Id == sim.PhonePrefixId);
                var carrier = await source.SimCarriers.IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(value => value.Id == prefix.SimCarrierId);
                prefix.SimCarrierId = await AddLegacyReferenceAsync(carrier, value => value.CarrierCode == carrier.CarrierCode);
                sim.PhonePrefixId = await AddLegacyReferenceAsync(prefix, value => value.PrefixValue == prefix.PrefixValue);
                if (sim.FormatRhythmId.HasValue)
                {
                    var rhythm = await source.FormatRhythms.IgnoreQueryFilters().AsNoTracking()
                        .SingleAsync(value => value.Id == sim.FormatRhythmId);
                    sim.FormatRhythmId = await AddLegacyReferenceAsync(rhythm, value => value.Value == rhythm.Value);
                }
                // Keep legacy states, including IN_AUCTION/TRANSFERRED; do not relist old SIMs.
                db.SimNumbers.Add(sim);
                await db.SaveChangesAsync();
            }

            var mappings = await source.SimCategoryMappings.IgnoreQueryFilters().AsNoTracking()
                .Where(value => value.SimNumberId == simId).ToListAsync();
            foreach (var mapping in mappings)
            {
                if (await db.SimCategoryMappings.IgnoreQueryFilters().AnyAsync(value => value.Id == mapping.Id))
                    continue;
                var category = await source.SimCategories.IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(value => value.Id == mapping.SimCategoryId);
                mapping.SimCategoryId = await AddLegacyReferenceAsync(category, value => value.CategoryCode == category.CategoryCode);
                if (!await db.SimCategoryMappings.IgnoreQueryFilters().AnyAsync(value =>
                        value.SimNumberId == simId && value.SimCategoryId == mapping.SimCategoryId))
                    db.SimCategoryMappings.Add(mapping);
            }
            await db.SaveChangesAsync();
        }

        foreach (var ownership in ownerships)
        {
            if (!await db.SimOwnerships.IgnoreQueryFilters().AnyAsync(value => value.Id == ownership.Id))
                db.SimOwnerships.Add(ownership);
        }
        await db.SaveChangesAsync();

        var ownershipIds = ownerships.Select(value => value.Id).ToArray();
        var verifications = await source.SimVerifications.IgnoreQueryFilters().AsNoTracking()
            .Where(value => ownershipIds.Contains(value.SimOwnershipId)).ToListAsync();
        foreach (var verification in verifications)
        {
            if (!await db.SimVerifications.IgnoreQueryFilters().AnyAsync(value => value.Id == verification.Id))
                db.SimVerifications.Add(verification);
        }
        await db.SaveChangesAsync();
    }

    private async Task<Guid> AddLegacyReferenceAsync<T>(T original, Expression<Func<T, bool>> naturalKey)
        where T : BaseEntity
    {
        var set = db.Set<T>();
        var existing = await set.IgnoreQueryFilters().SingleOrDefaultAsync(naturalKey);
        if (existing != null)
            return existing.Id;
        if (await set.IgnoreQueryFilters().AnyAsync(value => value.Id == original.Id))
            throw new InvalidOperationException($"Legacy {typeof(T).Name} ID {original.Id} has a conflicting demo value.");
        set.Add(original);
        await db.SaveChangesAsync();
        return original.Id;
    }
}
