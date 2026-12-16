using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using TrustSimBackend.API.Controllers;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Security;

public class ControllerRbacAuthorizationTests
{
    private static string[] GetEffectiveRoles(Type controllerType, string methodName)
    {
        var method = controllerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Method {controllerType.Name}.{methodName} not found.");

        if (method.GetCustomAttribute<AllowAnonymousAttribute>() != null)
        {
            return Array.Empty<string>();
        }

        var methodAuthorize = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToArray();
        var classAuthorize = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToArray();

        var attributes = methodAuthorize.Length > 0 ? methodAuthorize : classAuthorize;
        return attributes
            .Where(a => !string.IsNullOrWhiteSpace(a.Roles))
            .SelectMany(a => a.Roles!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(r => r.ToUpperInvariant())
            .Distinct()
            .ToArray();
    }

    private static bool HasAuthorize(Type controllerType, string methodName)
    {
        var method = controllerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Method {controllerType.Name}.{methodName} not found.");

        if (method.GetCustomAttribute<AllowAnonymousAttribute>() != null)
        {
            return false;
        }

        return method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any()
            || controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any();
    }

    [Theory]
    [InlineData(typeof(SimsController), nameof(SimsController.GetAdminSims))]
    [InlineData(typeof(SimsController), nameof(SimsController.Create))]
    [InlineData(typeof(SimsController), nameof(SimsController.Update))]
    [InlineData(typeof(TradeTransactionsController), nameof(TradeTransactionsController.AdminGetAllTrades))]
    [InlineData(typeof(TradeTransactionsController), nameof(TradeTransactionsController.UpdateStatus))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetPendingReviews))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetPendingReviewsGroupedByAuction))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetPendingReviewByAuction))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.ReviewProof))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetProofReviewQueue))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetProofReviewDetail))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.GetProofReviewEvents))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.OpenProofReview))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.ClaimProofReview))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Resolve))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Queue))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.StaffDetail))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.StaffEvents))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.ActiveHold))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Change))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Open))]
    [InlineData(typeof(ChatController), nameof(ChatController.ClaimSupportConversation))]
    public void StaffAllowedEndpoints_ShouldRequireAdminOrConsultantOnly(Type controllerType, string methodName)
    {
        HasAuthorize(controllerType, methodName).Should().BeTrue();
        var roles = GetEffectiveRoles(controllerType, methodName);
        roles.Should().BeEquivalentTo(new[] { "ADMIN", "CONSULTANT" });
        roles.Should().NotContain("USER");
    }

    [Theory]
    [InlineData(typeof(SimsController), nameof(SimsController.Delete))]
    [InlineData(typeof(SimsController), nameof(SimsController.Export))]
    [InlineData(typeof(TradeTransactionsController), nameof(TradeTransactionsController.AdminExportTrades))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.ReassignProofReview))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.UnassignProofReview))]
    [InlineData(typeof(SimTransfersController), nameof(SimTransfersController.SetProofReviewPriority))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Holds))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Resume))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.SettlementPreview))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Settle))]
    [InlineData(typeof(DisputesController), nameof(DisputesController.Export))]
    [InlineData(typeof(UsersController), nameof(UsersController.GetPendingKyc))]
    [InlineData(typeof(UsersController), nameof(UsersController.GetKycDetail))]
    [InlineData(typeof(UsersController), nameof(UsersController.ReviewKyc))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminGetUsers))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminGetUserById))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminCreateUser))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminUpdateUser))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminToggleUserStatus))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminExportUsers))]
    [InlineData(typeof(UsersController), nameof(UsersController.AdminExportKyc))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminGetWithdrawals))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminGetWallets))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminFreezeWallet))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminLockWallet))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminAdjustBalance))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminGetAllTransactions))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.VerifyLedgerChain))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.GetLedgerAuditReport))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.GetLedgerJournals))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.GetLedgerJournalDetail))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.SimulateTamperTest))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminExportTransactions))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminGetFinancialOverview))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminWithdrawProfit))]
    [InlineData(typeof(WalletsController), nameof(WalletsController.AdminGetRevenueHistory))]
    [InlineData(typeof(AuditLogsController), nameof(AuditLogsController.GetAuditLogs))]
    [InlineData(typeof(AuditLogsController), nameof(AuditLogsController.GetById))]
    [InlineData(typeof(AuditLogsController), nameof(AuditLogsController.Export))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.GetById))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.Create))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.Update))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.Delete))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.Export))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.IngestDocument))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.UploadDocument))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.ReingestDocument))]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.GetAiDocumentStatus))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.Create))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.Update))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.Delete))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.Import))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.Export))]
    [InlineData(typeof(CarriersController), nameof(CarriersController.GetImportTemplate))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.Create))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.Update))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.Delete))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.Import))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.Export))]
    [InlineData(typeof(CategoriesController), nameof(CategoriesController.GetImportTemplate))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.Create))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.Update))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.Delete))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.Import))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.Export))]
    [InlineData(typeof(FormatRhythmsController), nameof(FormatRhythmsController.GetImportTemplate))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.Create))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.Update))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.Delete))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.Import))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.Export))]
    [InlineData(typeof(PhonePrefixesController), nameof(PhonePrefixesController.GetImportTemplate))]
    [InlineData(typeof(AuctionsController), nameof(AuctionsController.AdminCancelAuction))]
    [InlineData(typeof(AuctionsController), nameof(AuctionsController.AdminExportAuctions))]
    [InlineData(typeof(AiConsultantController), nameof(AiConsultantController.GetTelemetryDashboard))]
    [InlineData(typeof(AiConsultantController), nameof(AiConsultantController.GetEvaluationResults))]
    [InlineData(typeof(AiConsultantController), nameof(AiConsultantController.RunEvaluationBenchmarkSuite))]
    [InlineData(typeof(AuctionAlertsController), nameof(AuctionAlertsController.Maintenance))]
    [InlineData(typeof(AuctionAlertsController), nameof(AuctionAlertsController.Retry))]
    [InlineData(typeof(NotificationsController), nameof(NotificationsController.Broadcast))]
    public void AdminOnlyEndpoints_ShouldRejectStaffAndRegularUsers(Type controllerType, string methodName)
    {
        HasAuthorize(controllerType, methodName).Should().BeTrue();
        var roles = GetEffectiveRoles(controllerType, methodName);
        roles.Should().BeEquivalentTo(new[] { "ADMIN" });
    }

    [Fact]
    public void SimsController_ImportTemplate_ShouldRequireAuthentication()
    {
        HasAuthorize(typeof(SimsController), nameof(SimsController.GetImportTemplate)).Should().BeTrue();
    }

    [Fact]
    public void ChatController_SupportCreation_ShouldRestrictToRegularUsers()
    {
        HasAuthorize(typeof(ChatController), nameof(ChatController.GetOrCreateSupportConversation)).Should().BeTrue();
        GetEffectiveRoles(typeof(ChatController), nameof(ChatController.GetOrCreateSupportConversation))
            .Should().BeEquivalentTo(new[] { "USER" });
    }
}
