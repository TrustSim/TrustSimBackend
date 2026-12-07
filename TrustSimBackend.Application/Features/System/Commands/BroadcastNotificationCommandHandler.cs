using MediatR;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.System.Commands;

public class BroadcastNotificationCommandHandler : IRequestHandler<BroadcastNotificationCommand, int>
{
    private readonly IBulkDataService _bulkDataService;
    private readonly IUnitOfWork _unitOfWork;

    public BroadcastNotificationCommandHandler(
        IBulkDataService bulkDataService,
        IUnitOfWork unitOfWork)
    {
        _bulkDataService = bulkDataService;
        _unitOfWork = unitOfWork;
    }

    public async Task<int> Handle(BroadcastNotificationCommand request, CancellationToken cancellationToken)
    {
        const int pageSize = 5000;
        var pageIndex = 1;
        var totalSent = 0;
        var trimmedTitle = request.Title.Trim();
        var trimmedContent = request.Content.Trim();

        while (true)
        {
            var filter = new AdminUsersQueryFilter
            {
                Role = request.TargetRole,
                IsActive = true,
                PageIndex = pageIndex,
                PageSize = pageSize
            };

            var (users, totalCount) = await _unitOfWork.Users.GetPagedAsync(
                filter,
                cancellationToken: cancellationToken);

            if (!users.Any())
            {
                break;
            }

            var now = DateTime.UtcNow;
            var notifications = users.Select(u => new Notification
            {
                Id = Guid.NewGuid(),
                UserId = u.Id,
                Title = trimmedTitle,
                Content = trimmedContent,
                ActionUrl = request.ActionUrl,
                IsRead = false,
                CreatedDate = now
            }).ToList();

            await _bulkDataService.BulkInsertAsync(notifications, cancellationToken: cancellationToken);
            totalSent += notifications.Count;

            if (pageIndex * pageSize >= totalCount || users.Count < pageSize)
            {
                break;
            }

            pageIndex++;
        }

        return totalSent;
    }
}
