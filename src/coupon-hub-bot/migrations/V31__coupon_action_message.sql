CREATE TABLE coupon_action_message (
    coupon_id  INT NOT NULL REFERENCES coupon(id) ON DELETE CASCADE,
    user_id    BIGINT NOT NULL REFERENCES "user"(id) ON DELETE CASCADE,
    is_photo   BOOLEAN NOT NULL,
    message_id BIGINT NOT NULL,
    PRIMARY KEY (coupon_id, user_id, is_photo)
);

GRANT SELECT, INSERT, UPDATE, DELETE ON coupon_action_message TO coupon_hub_bot_service;
