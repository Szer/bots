CREATE TABLE coupon_view (
    user_id bigint NOT NULL REFERENCES "user"(id) ON DELETE CASCADE,
    coupon_id integer NOT NULL REFERENCES coupon(id) ON DELETE CASCADE,
    seen_at timestamptz NOT NULL,
    PRIMARY KEY (user_id, coupon_id)
);

CREATE TABLE coupon_view_alert (
    user_id bigint NOT NULL REFERENCES "user"(id) ON DELETE CASCADE,
    admin_id bigint NOT NULL,
    sent_at timestamptz NOT NULL,
    PRIMARY KEY (user_id, admin_id)
);

GRANT SELECT, INSERT, UPDATE, DELETE ON coupon_view TO coupon_hub_bot_service;
GRANT SELECT, INSERT, UPDATE ON coupon_view_alert TO coupon_hub_bot_service;

INSERT INTO bot_setting (key, value, type, feature_group, description)
VALUES ('COUPON_VIEW_ALERT_THRESHOLD', '10', 'FREE_FORM', 'coupons',
        'Alert admins above this many distinct peer coupons delivered to one member in 24 hours')
ON CONFLICT (key) DO NOTHING;
