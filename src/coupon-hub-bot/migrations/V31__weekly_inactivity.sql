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

ALTER TABLE "user" ADD COLUMN community_joined_at timestamptz;

UPDATE "user" u SET community_joined_at = j.joined_at
FROM (
    SELECT (data->>'actorId')::bigint AS user_id, max(created_at) AS joined_at
    FROM community_invite_event
    WHERE event_type = 'invite_link_redeemed'
      AND data->>'chatId' = (SELECT value FROM bot_setting WHERE key = 'COMMUNITY_CHAT_ID')
    GROUP BY 1
) j WHERE j.user_id = u.id;

CREATE FUNCTION inactive_coupon_members(community_id bigint, cutoff timestamptz)
RETURNS TABLE (user_id bigint) LANGUAGE sql STABLE AS $$
    WITH sightings AS (
        SELECT id, created_at FROM "user"
        UNION ALL
        SELECT user_id, min(created_at) FROM chat_message
        WHERE chat_id = community_id AND user_id > 0 GROUP BY user_id
    )
    SELECT s.id FROM sightings s
    LEFT JOIN "user" u ON u.id = s.id
    WHERE NOT EXISTS (SELECT 1 FROM coupon c WHERE c.owner_id = s.id AND c.created_at >= cutoff)
    GROUP BY s.id, u.community_joined_at
    HAVING greatest(min(s.created_at), u.community_joined_at) <= cutoff;
$$;

CREATE TABLE inactivity_removal (
    chat_id bigint NOT NULL,
    user_id bigint NOT NULL,
    run_date date NOT NULL,
    display_name text NOT NULL,
    cutoff_days integer NOT NULL CHECK (cutoff_days > 0),
    notified boolean NOT NULL DEFAULT false,
    PRIMARY KEY (chat_id, user_id, run_date)
);
GRANT SELECT, INSERT, UPDATE ON inactivity_removal TO coupon_hub_bot_service;
