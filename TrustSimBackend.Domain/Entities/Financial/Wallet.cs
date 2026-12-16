using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Domain.Entities.Financial
{
    /// <summary>
    /// Ví tiền kỹ thuật số của người dùng trên hệ thống TrustSim.
    /// Quản lý số dư khả dụng, số dư bị khóa (đặt cọc, ký quỹ), và lịch sử giao dịch.
    /// Liên kết 1-1 với <see cref="UserAccount"/>.
    /// </summary>
    public class Wallet : AuditableEntity
    {

        /// <summary>Số dư khả dụng có thể dùng để đặt giá, cọc hoặc rút tiền (VNĐ).</summary>
        public decimal AvailableBalance { get; set; } = 0;

        /// <summary>Số dư đang bị khóa tạm thời (tiền đặt cọc đấu giá, tiền giữ trong Escrow) (VNĐ).</summary>
        public decimal LockedBalance { get; set; } = 0;

        /// <summary>Trạng thái hoạt động của ví: ACTIVE (bình thường), FROZEN (đóng băng), LOCKED.</summary>
        public WalletStatus WalletStatus { get; set; } = WalletStatus.ACTIVE;

        /// <summary>
        /// Trạng thái ví trước khi bị khóa toàn phần (ACTIVE hoặc FROZEN do đấu giá),
        /// dùng để khôi phục đúng trạng thái sau khi mở khóa mà không làm mất khóa chống bùng kèo đấu giá.
        /// </summary>
        public WalletStatus? PreLockWalletStatus { get; set; }

        /// <summary>Thời điểm ví bị đóng băng (null nếu ví đang hoạt động bình thường).</summary>
        public DateTime? FrozenAt { get; set; }

        /// <summary>Lý do đóng băng ví (chờ giải ngân, vi phạm quy tắc, gian lận...).</summary>
        public string? FrozenReason { get; set; }

        /// <summary>
        /// Phiên bản khóa phục vụ Optimistic Concurrency Control (tránh trừ tiền đồng thời gây số dư âm).
        /// </summary>
        public int LockVersion { get; set; } = 0;

        // --- Foreign Key ---
        /// <summary>ID của tài khoản người dùng (<see cref="UserAccount"/>) sở hữu ví này (quan hệ 1-1).</summary>
        public Guid UserAccountId { get; set; }

        // --- Navigation Properties ---
        /// <summary>Tài khoản người dùng sở hữu ví này.</summary>
        public virtual UserAccount? UserAccount { get; set; }

        /// <summary>Danh sách lịch sử các giao dịch nạp / rút tiền qua ngân hàng (quan hệ 1-N).</summary>
        public virtual ICollection<WalletTransaction> WalletTransactions { get; set; } = new HashSet<WalletTransaction>();

        /// <summary>Danh sách lịch sử các giao dịch tài chính nội bộ từ hoạt động đấu giá (quan hệ 1-N).</summary>
        public virtual ICollection<AuctionTransaction> AuctionTransactions { get; set; } = new HashSet<AuctionTransaction>();

        /// <summary>Tiền tố chuẩn đánh dấu đóng băng thủ công bởi Admin (không được tự mở bởi luồng đấu giá).</summary>
        public const string AdminFreezePrefix = "[ADMIN_FREEZE]";

        /// <summary>Kiểm tra ví có đang bị đóng băng thủ công bởi quản trị viên hay không.</summary>
        public bool IsAdminFrozen =>
            WalletStatus == WalletStatus.FROZEN
            && !string.IsNullOrWhiteSpace(FrozenReason)
            && FrozenReason.StartsWith(AdminFreezePrefix, StringComparison.Ordinal);

        /// <summary>Kiểm tra ví có đang bị khóa tự động do phát hiện bất thường toàn vẹn tài chính hay không.</summary>
        public bool IsAuditLocked =>
            WalletStatus == WalletStatus.LOCKED
            && !string.IsNullOrWhiteSpace(FrozenReason)
            && FrozenReason.StartsWith("[SYSTEM_AUDIT_LOCK]", StringComparison.Ordinal);

        /// <summary>Đóng băng thủ công ví bởi quản trị viên với tiền tố nhận diện riêng.</summary>
        public void FreezeByAdmin(string? reason = null, DateTime? utcNow = null)
        {
            var now = utcNow ?? DateTime.UtcNow;
            var detail = string.IsNullOrWhiteSpace(reason) ? "Đóng băng tạm thời bởi quản trị viên." : reason.Trim();
            WalletStatus = WalletStatus.FROZEN;
            FrozenAt ??= now;
            FrozenReason = detail.StartsWith(AdminFreezePrefix, StringComparison.Ordinal)
                ? detail
                : $"{AdminFreezePrefix} {detail}";
            UpdatedDate = now;
            LockVersion++;
        }

        /// <summary>Gỡ đóng băng thủ công của quản trị viên; nếu ví vẫn đang có nghĩa vụ đấu giá mua, giữ FROZEN nghiệp vụ.</summary>
        public void UnfreezeByAdmin(bool hasActiveAuctionObligation, DateTime? utcNow = null)
        {
            var now = utcNow ?? DateTime.UtcNow;
            if (hasActiveAuctionObligation)
            {
                WalletStatus = WalletStatus.FROZEN;
                FrozenAt ??= now;
                FrozenReason = "Đang tham gia phiên đấu giá / chờ thanh toán phiên thắng.";
            }
            else
            {
                WalletStatus = WalletStatus.ACTIVE;
                FrozenAt = null;
                FrozenReason = null;
            }

            UpdatedDate = now;
            LockVersion++;
        }

        /// <summary>Trả về thông báo thân thiện khi ví đang bị khóa toàn phần (LOCKED).</summary>
        public string BuildFriendlyLockedMessage()
            => IsAuditLocked
                ? "Ví tiền đang được tạm khóa do hệ thống phát hiện dấu hiệu bất thường về toàn vẹn tài chính. Vui lòng liên hệ quản trị viên để được kiểm tra và xử lý."
                : "Ví tiền của bạn đang bị khóa tạm thời để bảo vệ an toàn tài khoản. Vui lòng liên hệ bộ phận hỗ trợ để biết thêm chi tiết.";

        /// <summary>
        /// Chuyển ví sang trạng thái LOCKED và lưu trạng thái trước đó (ACTIVE/FROZEN) để khôi phục chính xác sau này.
        /// </summary>
        public void Lock(string reason, string? actor = null, DateTime? utcNow = null)
        {
            var now = utcNow ?? DateTime.UtcNow;
            if (WalletStatus != WalletStatus.LOCKED)
            {
                PreLockWalletStatus = WalletStatus;
            }

            WalletStatus = WalletStatus.LOCKED;
            FrozenAt ??= now;
            FrozenReason = reason;
            UpdatedDate = now;
            if (!string.IsNullOrWhiteSpace(actor))
            {
                UpdatedBy = actor;
            }
            LockVersion++;
        }

        /// <summary>
        /// Mở khóa ví từ trạng thái LOCKED về FROZEN (nếu còn nghĩa vụ đấu giá/giao dịch) hoặc ACTIVE.
        /// </summary>
        public void Unlock(bool hasActiveAuctionOrTrade, DateTime? utcNow = null)
        {
            if (WalletStatus != WalletStatus.LOCKED) return;

            var now = utcNow ?? DateTime.UtcNow;
            var shouldStayFrozen = hasActiveAuctionOrTrade || PreLockWalletStatus == WalletStatus.FROZEN;

            WalletStatus = shouldStayFrozen ? WalletStatus.FROZEN : WalletStatus.ACTIVE;
            PreLockWalletStatus = null;
            if (shouldStayFrozen)
            {
                FrozenAt ??= now;
                FrozenReason = "Đang tham gia phiên đấu giá / giao dịch chuyển nhượng.";
            }
            else
            {
                FrozenAt = null;
                FrozenReason = null;
            }

            UpdatedDate = now;
            LockVersion++;
        }

        /// <summary>
        /// Khôi phục trạng thái ví sau khi kết thúc phiên đấu giá/giao dịch mà không bao giờ ghi đè trạng thái LOCKED hoặc đóng băng thủ công bởi Admin ([ADMIN_FREEZE]).
        /// </summary>
        public void RestoreFromAuctionFreeze()
        {
            if (WalletStatus == WalletStatus.LOCKED)
            {
                if (PreLockWalletStatus == WalletStatus.FROZEN)
                {
                    PreLockWalletStatus = WalletStatus.ACTIVE;
                }
                return;
            }

            if (IsAdminFrozen)
            {
                return;
            }

            if (WalletStatus == WalletStatus.FROZEN)
            {
                WalletStatus = WalletStatus.ACTIVE;
                FrozenAt = null;
                FrozenReason = null;
            }
        }
    }
}