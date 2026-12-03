using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Helpers;

/// <summary>
/// Đồng bộ nhịp định dạng tối ưu (<see cref="SimNumber.FormatRhythmId"/>) và các tổ hợp danh mục
/// (<see cref="SimCategoryMapping"/>) đã bóc tách được vào thực thể <see cref="SimNumber"/>.
/// </summary>
public static class SimValuationSyncHelper
{
    public static async Task SyncOptimalRhythmAndCategoriesAsync(
        IUnitOfWork unitOfWork,
        SimNumber simNumber,
        SimExtractedFeatures features,
        CancellationToken cancellationToken)
    {
        var rhythms = await unitOfWork.FormatRhythms.GetAllAsync(cancellationToken);
        if (rhythms != null && rhythms.Count > 0)
        {
            var matchingRhythm = rhythms.FirstOrDefault(r =>
                                     string.Equals(r.Value, features.SelectedRhythmValue, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(r.Value, features.DetectedRhythmCode, StringComparison.OrdinalIgnoreCase))
                                 ?? rhythms.FirstOrDefault(r =>
                                     !string.IsNullOrWhiteSpace(features.DetectedRhythmName) &&
                                     r.FormatRhythmName.Contains(features.DetectedRhythmName, StringComparison.OrdinalIgnoreCase))
                                 ?? rhythms.FirstOrDefault(r => r.Value == "3.3.4" || r.Value == "NORMAL");

            if (matchingRhythm != null)
            {
                simNumber.FormatRhythmId = matchingRhythm.Id;
            }
        }

        var existingMappings = await unitOfWork.SimCategoryMappings.GetBySimNumberIdAsync(simNumber.Id, cancellationToken);
        if (existingMappings is { Count: > 0 })
        {
            unitOfWork.SimCategoryMappings.RemoveRange(existingMappings);
        }

        var allCategories = await unitOfWork.SimCategories.GetAllAsync(cancellationToken);
        var categoryByCode = allCategories
            .Where(c => c.IsActive && !c.IsDeleted)
            .GroupBy(c => c.CategoryCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var newMappings = new List<SimCategoryMapping>();
        var addedCategoryIds = new HashSet<Guid>();

        foreach (var catFeature in features.DetectedCategories)
        {
            if (categoryByCode.TryGetValue(catFeature.CategoryCode, out var category) && addedCategoryIds.Add(category.Id))
            {
                newMappings.Add(new SimCategoryMapping
                {
                    SimNumberId = simNumber.Id,
                    SimCategoryId = category.Id,
                    ScoreContribution = catFeature.ScoreContribution > 0 ? catFeature.ScoreContribution : 1.0f,
                    IsActive = true
                });
            }
        }

        if (newMappings.Count > 0)
        {
            await unitOfWork.SimCategoryMappings.AddRangeAsync(newMappings, cancellationToken);
        }

        unitOfWork.SimNumbers.Update(simNumber);
    }
}
