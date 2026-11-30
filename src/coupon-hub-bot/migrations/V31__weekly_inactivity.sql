INSERT INTO bot_setting (key, value, type, feature_group, description)
VALUES ('INACTIVITY_START_DATE', '2026-12-08', 'FREE_FORM', 'COMMUNITY', 'First Dublin date for Tuesday inactivity removals'),
       ('INACTIVITY_ENABLED', 'true', 'FEATURE_FLAG', 'COMMUNITY', 'Run inactivity removals and send their group notices'),
       ('INACTIVITY_CUTOFF_DAYS', '42', 'FREE_FORM', 'COMMUNITY', 'Minimum membership duration and coupon lookback in days');

ALTER TABLE bot_setting ADD CONSTRAINT inactivity_setting_value CHECK (
    CASE key
        WHEN 'INACTIVITY_CUTOFF_DAYS' THEN value::integer > 0
        WHEN 'INACTIVITY_ENABLED' THEN lower(trim(value)) IN ('true', 'false')
        ELSE true
    END
);

INSERT INTO scheduled_job (job_name) VALUES ('community_inactivity');

CREATE TABLE inactivity_removal (
    chat_id bigint NOT NULL,
    user_id bigint NOT NULL,
    run_date date NOT NULL,
    display_name text NOT NULL,
    cutoff_days integer NOT NULL CHECK (cutoff_days > 0),
    notified boolean NOT NULL DEFAULT false,
    PRIMARY KEY (chat_id, user_id, run_date)
);
GRANT SELECT, INSERT, UPDATE, DELETE ON inactivity_removal TO coupon_hub_bot_service;
