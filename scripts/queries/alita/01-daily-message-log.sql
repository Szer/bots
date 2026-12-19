SELECT
    date_trunc('day', sent_at)::date AS day,
    count(*) AS message_count
FROM message_log
WHERE sent_at >= NOW() - INTERVAL '28 days'
GROUP BY day
ORDER BY day DESC;
