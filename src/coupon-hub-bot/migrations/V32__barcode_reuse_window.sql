INSERT INTO bot_setting (key, value, type, feature_group, description)
VALUES ('COUPON_BARCODE_REUSE_MONTHS', '12', 'FREE_FORM', 'coupons',
        'Calendar months after a successful upload before the same barcode can be accepted again')
ON CONFLICT (key) DO NOTHING;
