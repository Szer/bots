ALTER TABLE "user" ADD COLUMN take_alert_sent_at jsonb NOT NULL DEFAULT '{}';

INSERT INTO bot_setting (key, value, type, feature_group, description)
VALUES ('COUPON_VIEW_ALERT_THRESHOLD', '10', 'FREE_FORM', 'coupons',
        'Alert admins above this many distinct peer coupons taken by one member in 24 hours')
ON CONFLICT (key) DO NOTHING;
