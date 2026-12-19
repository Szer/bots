SELECT
    date_trunc('day', called_at)::date AS day,
    kind,
    count(*) AS call_count,
    sum(cost_usd) AS total_cost_usd
FROM llm_usage
WHERE called_at >= NOW() - INTERVAL '28 days'
GROUP BY day, kind
ORDER BY day DESC, kind;
