CREATE VIEW coupon_voided_take AS
SELECT original.id AS take_id, v.created_at AS voided_at
FROM coupon_event v
CROSS JOIN LATERAL (
    SELECT history.id, history.event_type, history.last_transition
    FROM (
        SELECT e.id, e.event_type, e.created_at,
               first_value(e.event_type) OVER recent AS last_transition,
               sum(CASE WHEN e.event_type LIKE '%\_reverted' THEN -1 ELSE 1 END) OVER recent AS depth
        FROM coupon_event e
        WHERE e.coupon_id = v.coupon_id AND (e.created_at, e.id) < (v.created_at, v.id)
        WINDOW recent AS (ORDER BY e.created_at DESC, e.id DESC ROWS UNBOUNDED PRECEDING)
    ) history
    -- Reading backward, the first unmatched action is the top of the undo stack.
    WHERE history.depth = 1
    ORDER BY history.created_at DESC, history.id DESC
    LIMIT 1
) original
WHERE v.event_type = 'voided' AND original.event_type = 'taken'
  -- Undoing a void returns the coupon to the pool even if a take is still on the stack.
  AND original.last_transition IN ('taken', 'used_reverted', 'returned_reverted', 'reported_reverted');

CREATE VIEW coupon_accounting_event AS
SELECT e.* FROM coupon_event e
WHERE e.event_type <> 'taken' OR e.id NOT IN (SELECT take_id FROM coupon_voided_take);

GRANT SELECT ON coupon_voided_take, coupon_accounting_event TO coupon_hub_bot_service;
