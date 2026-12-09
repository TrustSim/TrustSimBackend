-- ============================================================================
-- TrustSim: Đối soát & cập nhật SIM trạng thái TRANSFERRED đủ điều kiện bán lại
-- Quy tắc:
--   Chỉ đưa SIM từ TRANSFERRED -> AVAILABLE khi:
--   1. Có đúng 1 SimOwnership ACTIVE (chủ hiện tại) kèm ít nhất 1 SimVerification VERIFIED
--   2. Giao dịch hoàn tất mới nhất (trade_transaction_status = 4 / Completed) có buyer_id = chủ hiện tại
--   3. Không có phiên đấu giá đang hoạt động (DRAFT=0, SCHEDULE=1, ACTIVE=2)
--   4. Không có giao dịch/chuyển nhượng đang mở (PendingEscrow=1, PendingSignature=2, PendingTransfer=3, Disputed=9)
--   5. Không có TradeDisputeHold đang giữ (released_at_utc IS NULL) hoặc DisputeTicket đang mở (OPEN=0, INVESTIGATING=1)
--
-- Khuyến nghị: Sao lưu DB trước khi chạy phần UPDATE (pg_dump).
-- ============================================================================

-- ── BƯỚC 1: TRUY VẤN XEM TRƯỚC (READ-ONLY) ──────────────────────────────────
WITH active_owners AS (
    SELECT
        o.sim_number_id,
        COUNT(*) AS active_owner_count,
        MIN(o.id::text)::uuid AS active_ownership_id,
        MIN(o.user_account_id::text)::uuid AS active_owner_id,
        BOOL_OR(EXISTS (
            SELECT 1
            FROM sim_verifications v
            WHERE v.sim_ownership_id = o.id
              AND v.verification_status = 2 -- VERIFIED
        )) AS has_verified_ownership
    FROM sim_ownerships o
    WHERE o.ownership_status = 0 -- ACTIVE
    GROUP BY o.sim_number_id
),
latest_completed_trade AS (
    SELECT DISTINCT ON (t.sim_number_id)
        t.sim_number_id,
        t.id AS trade_id,
        t.trade_transaction_code,
        t.seller_id,
        t.buyer_id,
        t.completed_at
    FROM trade_transactions t
    WHERE t.trade_transaction_status = 4 -- Completed
    ORDER BY t.sim_number_id, COALESCE(t.completed_at, t.created_date) DESC
),
blockers AS (
    SELECT
        s.id AS sim_number_id,
        EXISTS (
            SELECT 1 FROM auctions a
            WHERE a.sim_number_id = s.id
              AND a.auction_status IN (0, 1, 2) -- DRAFT, SCHEDULE, ACTIVE
        ) AS has_active_auction,
        EXISTS (
            SELECT 1 FROM trade_transactions t
            LEFT JOIN sim_transfers st ON st.trade_transaction_id = t.id
            WHERE t.sim_number_id = s.id
              AND (
                  t.trade_transaction_status IN (1, 2, 3, 9)
                  OR (st.id IS NOT NULL AND st.sim_transfer_status NOT IN (4, 5)) -- not COMPLETED/CANCELLED
              )
        ) AS has_active_trade,
        EXISTS (
            SELECT 1 FROM trade_dispute_holds h
            JOIN trade_transactions t ON t.id = h.trade_id
            WHERE t.sim_number_id = s.id
              AND h.released_at_utc IS NULL
        ) OR EXISTS (
            SELECT 1 FROM dispute_tickets d
            JOIN trade_transactions t ON t.id = d.trade_transaction_id
            WHERE t.sim_number_id = s.id
              AND d.status IN (0, 1) -- OPEN, INVESTIGATING
        ) AS has_open_dispute
    FROM sim_numbers s
    WHERE s.sim_status = 3 -- TRANSFERRED
)
SELECT
    s.id AS sim_number_id,
    s.phone_number,
    s.sim_status,
    ao.active_owner_count,
    ao.active_owner_id,
    ao.has_verified_ownership,
    lct.trade_transaction_code AS latest_completed_trade_code,
    lct.buyer_id AS latest_completed_buyer_id,
    b.has_active_auction,
    b.has_active_trade,
    b.has_open_dispute,
    CASE
        WHEN ao.active_owner_count IS DISTINCT FROM 1 THEN 'BLOCKED: Không có đúng 1 chủ ACTIVE'
        WHEN NOT COALESCE(ao.has_verified_ownership, FALSE) THEN 'BLOCKED: Quyền sở hữu hiện tại chưa VERIFIED'
        WHEN lct.trade_id IS NULL THEN 'BLOCKED: Không có giao dịch Completed'
        WHEN lct.buyer_id <> ao.active_owner_id THEN 'BLOCKED: Chủ ACTIVE không khớp buyer giao dịch mới nhất'
        WHEN b.has_active_auction THEN 'BLOCKED: Đang có phiên đấu giá hoạt động'
        WHEN b.has_active_trade THEN 'BLOCKED: Đang có giao dịch/chuyển nhượng mở'
        WHEN b.has_open_dispute THEN 'BLOCKED: Đang bị giữ do tranh chấp mở'
        ELSE 'ELIGIBLE_FOR_AVAILABLE'
    END AS eligibility_reason
FROM sim_numbers s
LEFT JOIN active_owners ao ON ao.sim_number_id = s.id
LEFT JOIN latest_completed_trade lct ON lct.sim_number_id = s.id
LEFT JOIN blockers b ON b.sim_number_id = s.id
WHERE s.sim_status = 3 -- TRANSFERRED
ORDER BY eligibility_reason, s.phone_number;


-- ── BƯỚC 2: CẬP NHẬT TRONG TRANSACTION (CHỈ CHẠY SAU KHI XEM BƯỚC 1 & BACKUP) ─
/*
BEGIN;

WITH active_owners AS (
    SELECT
        o.sim_number_id,
        COUNT(*) AS active_owner_count,
        MIN(o.user_account_id::text)::uuid AS active_owner_id,
        BOOL_OR(EXISTS (
            SELECT 1
            FROM sim_verifications v
            WHERE v.sim_ownership_id = o.id
              AND v.verification_status = 2
        )) AS has_verified_ownership
    FROM sim_ownerships o
    WHERE o.ownership_status = 0
    GROUP BY o.sim_number_id
),
latest_completed_trade AS (
    SELECT DISTINCT ON (t.sim_number_id)
        t.sim_number_id,
        t.buyer_id
    FROM trade_transactions t
    WHERE t.trade_transaction_status = 4
    ORDER BY t.sim_number_id, COALESCE(t.completed_at, t.created_date) DESC
),
eligible_sims AS (
    SELECT s.id
    FROM sim_numbers s
    JOIN active_owners ao ON ao.sim_number_id = s.id
    JOIN latest_completed_trade lct ON lct.sim_number_id = s.id
    WHERE s.sim_status = 3 -- TRANSFERRED
      AND ao.active_owner_count = 1
      AND ao.has_verified_ownership = TRUE
      AND lct.buyer_id = ao.active_owner_id
      AND NOT EXISTS (
          SELECT 1 FROM auctions a
          WHERE a.sim_number_id = s.id
            AND a.auction_status IN (0, 1, 2)
      )
      AND NOT EXISTS (
          SELECT 1 FROM trade_transactions t
          LEFT JOIN sim_transfers st ON st.trade_transaction_id = t.id
          WHERE t.sim_number_id = s.id
            AND (
                t.trade_transaction_status IN (1, 2, 3, 9)
                OR (st.id IS NOT NULL AND st.sim_transfer_status NOT IN (4, 5))
            )
      )
      AND NOT EXISTS (
          SELECT 1 FROM trade_dispute_holds h
          JOIN trade_transactions t ON t.id = h.trade_id
          WHERE t.sim_number_id = s.id
            AND h.released_at_utc IS NULL
      )
      AND NOT EXISTS (
          SELECT 1 FROM dispute_tickets d
          JOIN trade_transactions t ON t.id = d.trade_transaction_id
          WHERE t.sim_number_id = s.id
            AND d.status IN (0, 1)
      )
)
UPDATE sim_numbers
SET sim_status = 0 -- AVAILABLE
WHERE id IN (SELECT id FROM eligible_sims)
RETURNING id, phone_number, sim_status;

COMMIT;
*/
