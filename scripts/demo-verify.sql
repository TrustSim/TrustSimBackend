\set ON_ERROR_STOP on
SELECT 'accounts' AS metric, count(*) FROM user_account WHERE email LIKE '%@trustsim.demo'
UNION ALL SELECT 'SIMs', count(*) FROM sim_numbers
UNION ALL SELECT 'auctions', count(*) FROM auctions WHERE auction_code LIKE 'DEMO-%'
UNION ALL SELECT 'participants', count(*) FROM auction_participants
UNION ALL SELECT 'bids', count(*) FROM bids
UNION ALL SELECT 'contracts', count(*) FROM transfer_contracts
UNION ALL SELECT 'sealed', count(*) FROM transfer_contracts WHERE pades_signature_serial IS NOT NULL
UNION ALL SELECT 'proof images', count(*) FROM transfer_proof_images;

SELECT a.auction_code, a.auction_type, a.auction_status, a.current_price, COUNT(d.id) AS locked_deposits
FROM auctions a
LEFT JOIN auction_participants p ON p.auction_id = a.id
LEFT JOIN auction_deposits d ON d.participant_id = p.id AND d.deposit_status = 'LOCKED'
WHERE a.auction_code LIKE 'DEMO-P%' OR a.auction_code BETWEEN 'DEMO-M021' AND 'DEMO-M036'
GROUP BY a.id, a.auction_code, a.auction_type, a.auction_status, a.current_price
ORDER BY a.auction_code;

SELECT u.email, w.available_balance, w.locked_balance
FROM wallets w JOIN user_account u ON u.id = w.user_account_id
WHERE u.email IN ('demo_buyer@trustsim.demo', 'demo_buyer_payment@trustsim.demo',
    'demo_bid_limit@trustsim.demo', 'demo_bid_limit_retry@trustsim.demo',
    'demo_winner@trustsim.demo', 'demo_runnerup@trustsim.demo')
ORDER BY u.email;

SELECT count(*) AS unbalanced_journals
FROM (
    SELECT journal_id
    FROM ledger_entries
    GROUP BY journal_id
    HAVING SUM(CASE WHEN entry_type = 'DEBIT' THEN amount ELSE -amount END) <> 0
) unbalanced;

SELECT t.trade_transaction_code, t.trade_transaction_status, c.contract_status, e.escrow_status,
       EXISTS (SELECT 1 FROM trade_dispute_holds h WHERE h.trade_id = t.id AND h.released_at_utc IS NULL) AS dispute_hold
FROM trade_transactions t
JOIN transfer_contracts c ON c.trade_transaction_id = t.id
JOIN escrows e ON e.trade_transaction_id = t.id
WHERE t.trade_transaction_code LIKE 'TRD-DEMO-P%'
ORDER BY t.trade_transaction_code;

WITH totals AS (
    SELECT wallet_id, account_type,
           SUM(CASE WHEN entry_type = 'CREDIT' THEN amount ELSE -amount END) AS balance
    FROM ledger_entries
    WHERE account_type IN (2010, 2020)
    GROUP BY wallet_id, account_type
)
SELECT count(*) AS wallet_balance_mismatches
FROM wallets w
LEFT JOIN totals a ON a.wallet_id = w.id AND a.account_type = 2010
LEFT JOIN totals l ON l.wallet_id = w.id AND l.account_type = 2020
WHERE w.available_balance <> COALESCE(a.balance, 0)
   OR w.locked_balance <> COALESCE(l.balance, 0);
