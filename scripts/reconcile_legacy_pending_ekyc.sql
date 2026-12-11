-- ==============================================================================
-- Script rà soát & chuẩn hóa các hồ sơ eKYC cũ đang ở trạng thái PENDING_VERIFICATION
-- sau khi chuyển sang quy trình eKYC tự động Amazon Rekognition (ngưỡng >= 80%).
--
-- Nguyên tắc an toàn:
-- 1. KHÔNG bao giờ sửa đổi các hồ sơ / UserProfile đã ở trạng thái VERIFIED.
-- 2. Giữ nguyên toàn bộ lịch sử IdentityVerification, FaceSimilarityScore và OcrRawData.
-- 3. Chạy Bước 1 (SELECT preview) trước khi bỏ comment Bước 2 (BEGIN ... COMMIT).
-- ==============================================================================

-- ─── BƯỚC 1: XEM TRƯỚC (READ-ONLY) ────────────────────────────────────────────
SELECT
    iv.id AS verification_id,
    up.id AS user_profile_id,
    ua.user_name,
    up.verification_status AS profile_status,
    iv.verification_status AS record_status,
    iv.verification_method,
    iv.face_similarity_score,
    iv.user_confirmed_at,
    iv.submitted_at,
    CASE
        WHEN up.verification_status = 1 THEN 'KEEP_VERIFIED_PROFILE'
        WHEN iv.user_confirmed_at IS NOT NULL
             AND iv.face_similarity_score >= 80.0
             AND iv.reviewed_data_json IS NOT NULL
             AND iv.ocr_raw_data IS NOT NULL
             THEN 'ELIGIBLE_REVIEW_OR_AUTO_CLOSE'
        ELSE 'REQUIRE_RESUBMIT_REJECT'
    END AS recommended_action
FROM identity_verifications iv
JOIN user_profiles up ON up.id = iv.user_profile_id
JOIN user_accounts ua ON ua.id = up.user_account_id
WHERE iv.verification_status = 0 -- PENDING_VERIFICATION
  AND iv.is_deleted = FALSE
ORDER BY iv.submitted_at DESC;

-- ─── BƯỚC 2: ĐÓNG CÁC HỒ SƠ CHỜ CŨ CHƯA ĐỦ ĐIỀU KIỆN ĐỂ NGƯỜI DÙNG NỘP LẠI ─────
-- Bỏ comment khối dưới sau khi đã backup DB và đối chiếu kết quả Bước 1.
/*
BEGIN;

UPDATE identity_verifications iv
SET
    verification_status = 2, -- REJECTED
    rejection_reason = CASE
        WHEN iv.face_similarity_score < 80.0
            THEN 'Hồ sơ eKYC cũ chưa đạt ngưỡng so khớp khuôn mặt 80%. Vui lòng chụp lại CCCD và selfie để xác thực tự động.'
        ELSE 'Hồ sơ eKYC chờ đối soát cũ thiếu dữ liệu tự động xác thực. Vui lòng chụp lại CCCD và selfie rõ nét để hệ thống tự duyệt.'
    END,
    verified_at = NOW(),
    updated_date = NOW()
FROM user_profiles up
WHERE iv.user_profile_id = up.id
  AND iv.verification_status = 0 -- PENDING_VERIFICATION
  AND iv.is_deleted = FALSE
  AND up.verification_status <> 1 -- Không chạm hồ sơ đã VERIFIED
RETURNING iv.id, up.id AS user_profile_id, iv.face_similarity_score, iv.rejection_reason;

UPDATE user_profiles up
SET
    verification_status = 2, -- REJECTED (cho phép nộp lại ngay)
    updated_date = NOW()
WHERE up.verification_status = 0 -- PENDING_VERIFICATION
  AND NOT EXISTS (
      SELECT 1
      FROM identity_verifications iv
      WHERE iv.user_profile_id = up.id
        AND iv.verification_status = 1 -- VERIFIED
        AND iv.is_deleted = FALSE
  )
RETURNING up.id, up.verification_status;

COMMIT;
*/
