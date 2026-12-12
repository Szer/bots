namespace CouponHubBot.Services

open System
open System.Data
open System.Runtime.ExceptionServices
open System.Threading.Tasks
open Dapper
open Npgsql
open CouponHubBot
open CouponHubBot.Utils
open BotInfra

type TakeCouponResult =
    | Taken of Coupon
    | NotFoundOrNotAvailable
    | LimitReached

[<RequireQualifiedAccess>]
type AddCouponResult =
    | Added of Coupon
    | Expired
    | DuplicatePhoto of existingCouponId: int
    | DuplicateBarcode of existingCouponId: int

[<RequireQualifiedAccess>]
type VoidCouponResult =
    | Voided of coupon: Coupon * takenByUserId: int64 option
    | NotFoundOrNotAllowed

/// Result of AddBatchItem. BatchNotOpen is distinct from DuplicatePhoto so the caller can tell a
/// Telegram redelivery (silent no-op) apart from a straggler after the batch flipped/closed (notify).
[<RequireQualifiedAccess>]
type AddBatchItemResult =
    | ItemAdded of itemId: int64
    | DuplicatePhoto
    | BatchNotOpen

/// Result of a holder reporting a coupon as already used externally (taken -> reported).
[<RequireQualifiedAccess>]
type ReportCouponResult =
    | Reported of coupon: Coupon
    | NotFound
    /// Coupon exists but is not currently 'taken' (e.g. available/used/voided/reported already).
    | NotActive
    /// Coupon is 'taken', but not by the reporting user.
    | NotHolder

/// How an admin /undo moved the coupon relative to a member's pocket. An undo that silently
/// changes what somebody holds is invisible to that member, so this drives the DM they get.
[<RequireQualifiedAccess>]
type UndoPocketChange =
    /// The coupon landed back in this member's pocket ('taken', taken_by = them).
    | BackToPocket of userId: int64
    /// The coupon left this member's pocket and went back to the common pool.
    | RemovedFromPocket of userId: int64
    /// No member's pocket changed (undo of a void: the pre-void holder is deliberately not restored).
    | Untouched

[<RequireQualifiedAccess>]
type UndoResult =
    /// The latest live action was reverted. `coupon` is the row after the undo,
    /// `revertedEvent` is the original event_type that was rolled back,
    /// `pocketChange` is whose pocket the undo moved the coupon into or out of.
    | Undone of coupon: Coupon * revertedEvent: string * pocketChange: UndoPocketChange
    /// Coupon has no live (not-yet-reverted) action left to undo.
    | NothingToUndo
    /// The latest live action cannot be reverted (e.g. "added"): carries its event_type.
    | NotUndoable of eventType: string
    | CouponNotFound
    /// The coupon's status changed between read and write (lost an atomic-claim race).
    | StateChanged

[<CLIMutable>]
type PendingAddFlow =
    { user_id: int64
      stage: string
      photo_file_id: string | null
      value: Nullable<decimal>
      min_check: Nullable<decimal>
      expires_at: Nullable<DateOnly>
      barcode_text: string | null
      valid_from: Nullable<DateOnly>
      updated_at: DateTime }

[<CLIMutable>]
type PendingAddBatch =
    { id: int64
      user_id: int64
      media_group_id: string
      bulk_chat_id: int64
      bulk_message_id: Nullable<int64>
      status: string
      created_at: DateTime
      updated_at: DateTime }

[<CLIMutable>]
type PendingAddBatchItem =
    { id: int64
      batch_id: int64
      seq: int
      photo_file_id: string
      photo_message_id: int64
      status: string
      value: Nullable<decimal>
      min_check: Nullable<decimal>
      expires_at: Nullable<DateOnly>
      barcode_text: string | null
      valid_from: Nullable<DateOnly>
      failure_note: string | null
      created_at: DateTime }

[<CLIMutable>]
type UserEventCount =
    { user_id: int64
      username: string | null
      first_name: string | null
      count: int64 }

/// One row per overdue-taken coupon (not grouped) so the reminder DM can name each coupon.
[<CLIMutable>]
type OverdueTakenCoupon =
    { user_id: int64
      id: int
      value: decimal
      min_check: decimal
      expires_at: DateOnly }

[<CLIMutable>]
type EventTypeCountRow =
    { event_type: string
      count: int64 }

[<CLIMutable>]
type CouponOutcomes =
    { used_count: int64
      expired_count: int64
      active_count: int64
      voided_count: int64
      reported_count: int64
      total_count: int64 }

/// A coupon the caller currently holds ('taken'), enriched with the adder's identity
/// so /my can render "· добавил @username".
[<CLIMutable>]
type TakenCoupon =
    { id: int
      owner_id: int64
      photo_file_id: string
      value: decimal
      min_check: decimal
      expires_at: DateOnly
      barcode_text: string | null
      status: string
      taken_by: Nullable<int64>
      taken_at: Nullable<DateTime>
      created_at: DateTime
      valid_from: Nullable<DateOnly>
      owner_username: string | null
      owner_first_name: string | null }

/// Per-owner count of live (not-yet-reverted) 'reported' events, for the §8a community leaderboard.
[<CLIMutable>]
type ReportedCountRow =
    { user_id: int64
      count: int64 }

[<CLIMutable>]
type ChatMessageRow =
    { user_id: int64
      message_id: int64
      text: string | null
      has_photo: bool
      has_document: bool
      reply_to_message_id: Nullable<int64>
      created_at: DateTime }

[<CLIMutable>]
type MembershipCacheEntry =
    { revision: Guid
      is_member: Nullable<bool>
      checked_at: DateTime }

type DbService(connString: string, timeProvider: TimeProvider, maxTakenCoupons: int) =
    let utcNow () = timeProvider.GetUtcNow().UtcDateTime
    let todayUtc () = DateOnly.FromDateTime(utcNow ())

    let openConn() = task {
        let conn = new NpgsqlConnection(connString)
        do! conn.OpenAsync()
        return conn
    }

    /// subjectUserId is set only for "<type>_reverted" rows: userId is the admin who undid the
    /// action, subjectUserId is the user whose action was reverted. None for every other event.
    let insertEvent (conn: NpgsqlConnection) (tx: IDbTransaction) (couponId: int) (userId: int64) (eventType: string) (subjectUserId: int64 option) =
        //language=postgresql
        let sql =
            """
INSERT INTO coupon_event (coupon_id, user_id, event_type, subject_user_id)
VALUES (@coupon_id, @user_id, @event_type, @subject_user_id);
"""
        conn.ExecuteAsync(sql, {| coupon_id = couponId; user_id = userId; event_type = eventType; subject_user_id = Option.toNullable subjectUserId |}, tx) |> taskIgnore

    member _.IsQuarantined(userId: int64) =
        task {
            use! conn = openConn()
            return! conn.QuerySingleAsync<bool>(
                """SELECT EXISTS (SELECT 1 FROM "user" WHERE id = @userId AND quarantined)""", {| userId = userId |})
        }

    member _.SetQuarantine(userId: int64, quarantined: bool) =
        task {
            use! conn = openConn()
            let! rows = conn.ExecuteAsync(
                """UPDATE "user" SET quarantined = @quarantined WHERE id = @userId""",
                {| userId = userId; quarantined = quarantined |})
            return rows > 0
        }

    member _.GetMembershipEntry(chatId: int64, userId: int64) =
        task {
            use! conn = openConn()
            let key = {| chatId = chatId; userId = userId; now = utcNow () |}
            let! row = conn.QuerySingleOrDefaultAsync<MembershipCacheEntry>(
                """SELECT revision, is_member, checked_at FROM community_membership_cache
                   WHERE chat_id = @chatId AND user_id = @userId""", key)
            if obj.ReferenceEquals(row, null) then
                return! conn.QuerySingleAsync<MembershipCacheEntry>(
                    """INSERT INTO community_membership_cache (chat_id, user_id, checked_at)
                       VALUES (@chatId, @userId, @now)
                       ON CONFLICT (chat_id, user_id) DO UPDATE SET user_id = EXCLUDED.user_id
                       RETURNING revision, is_member, checked_at""", key)
            else
                return row
        }

    member _.TryCacheMembership(chatId: int64, userId: int64, revision: Guid, isMember: bool, checkedAt: DateTime) =
        task {
            use! conn = openConn()
            let! rows = conn.ExecuteAsync(
                """UPDATE community_membership_cache
                   SET is_member = @isMember, checked_at = @checkedAt, revision = gen_random_uuid()
                   WHERE chat_id = @chatId AND user_id = @userId AND revision = @revision""",
                {| chatId = chatId; userId = userId; revision = revision; isMember = isMember; checkedAt = checkedAt |})
            return rows = 1
        }

    member _.InvalidateMembership(chatId: int64, userId: int64) =
        task {
            use! conn = openConn()
            do! conn.ExecuteAsync(
                "DELETE FROM community_membership_cache WHERE chat_id = @chatId AND user_id = @userId",
                {| chatId = chatId; userId = userId |}) |> taskIgnore
        }

    member _.ClearMembershipCache() =
        task {
            use! conn = openConn()
            do! conn.ExecuteAsync("DELETE FROM community_membership_cache") |> taskIgnore
        }

    member _.PruneMembershipCache(maxAge: TimeSpan) =
        task {
            use! conn = openConn()
            do! conn.ExecuteAsync("DELETE FROM community_membership_cache WHERE checked_at <= @cutoff",
                                  {| cutoff = utcNow () - maxAge |}) |> taskIgnore
        }

    member _.SaveCouponOcr(photoFileId: string, rawResponse: string) =
        task {
            use! conn = openConn()
            let sql = """
INSERT INTO coupon_ocr (photo_file_id, raw_response)
VALUES (@photoFileId, CAST(@rawResponse AS jsonb))
ON CONFLICT (photo_file_id) DO UPDATE SET raw_response = EXCLUDED.raw_response;
"""
            do! conn.ExecuteAsync(sql, {| photoFileId = photoFileId; rawResponse = rawResponse |}) |> taskIgnore
        }

    member _.InvitedBy(id: int64) = task {
        use! conn = openConn()
        let! sponsor = conn.QuerySingleAsync<Nullable<int64>>("""SELECT invited_by FROM "user" WHERE id=@id""", {| id = id |})
        return Option.ofNullable sponsor
    }

    member _.UpsertUser(user: DbUser) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO "user" (id, username, first_name, last_name, created_at, updated_at)
VALUES (@id, @username, @first_name, @last_name, @created_at, @updated_at)
ON CONFLICT (id) DO UPDATE
SET username   = EXCLUDED.username,
    first_name = EXCLUDED.first_name,
    last_name  = EXCLUDED.last_name,
    updated_at = GREATEST(EXCLUDED.updated_at, "user".updated_at)
RETURNING *;
"""
            let! inserted = conn.QuerySingleAsync<DbUser>(sql, user)
            return inserted
        }

    member _.TryAddCoupon(ownerId, photoFileId, value, minCheck: decimal, expiresAt: DateOnly, barcodeText: string | null, ?validFrom: DateOnly) =
        task {
            let todayUtc = todayUtc ()
            if expiresAt < todayUtc then
                return AddCouponResult.Expired
            else
                use! conn = openConn()
                use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

                // Check duplicate by photo_file_id (always).
                //language=postgresql
                let dupPhotoSql =
                    """
SELECT id
FROM coupon
WHERE photo_file_id = @photo_file_id
LIMIT 1;
"""

                let! dupPhoto =
                    conn.QuerySingleOrDefaultAsync<int>(
                        dupPhotoSql,
                        {| photo_file_id = photoFileId |},
                        tx
                    )

                if dupPhoto <> 0 then
                    do! tx.RollbackAsync()
                    return AddCouponResult.DuplicatePhoto dupPhoto
                else
                    // Check duplicate by barcode only when barcode is known.
                    let hasBarcode = not (String.IsNullOrWhiteSpace barcodeText)
                    
                    // Query duplicate barcode id only when barcode is known; otherwise treat as no-dup (0).
                    // Status list must match coupon_barcode_active_uniq's predicate (V18__coupon_reported_status.sql)
                    // so this check doesn't reject re-adds the index would happily allow — e.g. a barcode whose
                    // only prior row was voided or used. NOTE: unlike the index (and the 23505 race-recovery
                    // lookup below), this check intentionally keeps `expires_at >= @today` instead of exact
                    // equality — it's a broader, deliberate guard against re-adding the same physical coupon
                    // under a different (e.g. mistyped) future expiry date, not a stand-in for the unique index.
                    //language=postgresql
                    let dupBarcodeSql =
                        """
SELECT id
FROM coupon
WHERE barcode_text = @barcode_text
  AND expires_at >= @today
  AND status IN ('available', 'taken', 'reported')
LIMIT 1;
"""

                    let! dupBarcode =
                        if hasBarcode then
                            conn.QuerySingleOrDefaultAsync<int>(
                                dupBarcodeSql,
                                {| barcode_text = barcodeText
                                   today = todayUtc |},
                                tx
                            )
                        else
                            Task.FromResult 0

                    if dupBarcode <> 0 then
                        do! tx.RollbackAsync()
                        return AddCouponResult.DuplicateBarcode dupBarcode
                    else

                        // Insert coupon.
                        //language=postgresql
                        let insertSql =
                            """
INSERT INTO coupon (owner_id, photo_file_id, value, min_check, expires_at, barcode_text, valid_from, status)
VALUES (@owner_id, @photo_file_id, @value, @min_check, @expires_at, @barcode_text, @valid_from, 'available')
RETURNING *;
"""
                        let validFromValue =
                            match validFrom with
                            | Some vf -> Nullable(vf)
                            | None -> Nullable()

                        try
                            let! coupon =
                                conn.QuerySingleAsync<Coupon>(
                                    insertSql,
                                    {| owner_id = ownerId
                                       photo_file_id = photoFileId
                                       value = value
                                       min_check = minCheck
                                       expires_at = expiresAt
                                       barcode_text = barcodeText
                                       valid_from = validFromValue |},
                                    tx
                                )
                            do! insertEvent conn tx coupon.id ownerId "added" None
                            do! tx.CommitAsync()
                            return AddCouponResult.Added coupon
                        with
                        | :? PostgresException as pgEx
                            when pgEx.SqlState = "23505"
                                 && pgEx.ConstraintName = "coupon_barcode_active_uniq" ->
                            do! tx.RollbackAsync()
                            // Race condition: another transaction inserted the same barcode concurrently.
                            // Look up the winning coupon by the exact constraint key to return its ID.
                            //language=postgresql
                            // Status list must match coupon_barcode_active_uniq's predicate exactly
                            // (V18__coupon_reported_status.sql) or this recovery path can return the
                            // wrong coupon id under a concurrent insert race.
                            let dupBarcodeByKeySql =
                                """
SELECT id
FROM coupon
WHERE barcode_text = @barcode_text
  AND expires_at = @expires_at
  AND status IN ('available', 'taken', 'reported')
ORDER BY id
LIMIT 1;
"""
                            let! existingId =
                                conn.QuerySingleOrDefaultAsync<int>(
                                    dupBarcodeByKeySql,
                                    {| barcode_text = barcodeText
                                       expires_at = expiresAt |}
                                )
                            if existingId = 0 then
                                // The winning row was not found — the concurrent transaction may have
                                // rolled back by the time we looked. Re-raise preserving the stack trace.
                                ExceptionDispatchInfo.Throw pgEx
                                return Unchecked.defaultof<AddCouponResult>
                            else
                                return AddCouponResult.DuplicateBarcode existingId
                        | :? PostgresException as pgEx
                            when pgEx.SqlState = "23505"
                                 && pgEx.ConstraintName = "coupon_photo_file_id_uniq" ->
                            do! tx.RollbackAsync()
                            // Race condition: another transaction inserted the same photo concurrently.
                            // Look up the winning coupon to return its ID.
                            let! existingId =
                                conn.QuerySingleOrDefaultAsync<int>(
                                    dupPhotoSql,
                                    {| photo_file_id = photoFileId |}
                                )
                            if existingId = 0 then
                                // The winning row was not found — the concurrent transaction may have
                                // rolled back by the time we looked. Re-raise preserving the stack trace.
                                ExceptionDispatchInfo.Throw pgEx
                                return Unchecked.defaultof<AddCouponResult>
                            else
                                return AddCouponResult.DuplicatePhoto existingId
        }

    member _.GetAvailableCoupons() =
        task {
            use! conn = openConn()
            let today = todayUtc ()
            //language=postgresql
            let sql =
                """
SELECT *
FROM coupon
WHERE status = 'available'
  AND expires_at >= @today
  AND (valid_from IS NULL OR valid_from <= @today)
ORDER BY expires_at, id;
"""
            let! coupons = conn.QueryAsync<Coupon>(sql, {| today = today |})
            return coupons |> Seq.toArray
        }

    member _.GetCouponById(couponId) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "SELECT * FROM coupon WHERE id = @coupon_id"
            let! coupons = conn.QueryAsync<Coupon>(sql, {| coupon_id = couponId |})
            return coupons |> Seq.tryHead
        }
        
    member _.GetUserById(userId) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = """SELECT * FROM "user" WHERE id = @user_id"""
            let! users = conn.QueryAsync<DbUser>(sql, {| user_id = userId |})
            return users |> Seq.tryHead
        }

    /// Case-insensitive; callers strip any leading '@' before calling.
    member _.GetUserByUsername(username: string) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = """SELECT * FROM "user" WHERE lower(username) = lower(@username)"""
            let! users = conn.QueryAsync<DbUser>(sql, {| username = username |})
            return users |> Seq.tryHead
        }

    /// All users, for the /whois fuzzy fallback's in-memory scoring (~70 rows, fine to load whole).
    member _.GetAllUsers() =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = """SELECT * FROM "user" """
            let! users = conn.QueryAsync<DbUser>(sql)
            return users |> Seq.toArray
        }

    member _.GetCouponsByOwner(ownerId) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT *
FROM coupon
WHERE owner_id = @owner_id
ORDER BY created_at DESC, id DESC;
"""
            let! coupons = conn.QueryAsync<Coupon>(sql, {| owner_id = ownerId |})
            return coupons |> Seq.toArray
        }

    member _.GetCouponsTakenBy(userId) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT c.*, u.username AS owner_username, u.first_name AS owner_first_name
FROM coupon c
LEFT JOIN "user" u ON u.id = c.owner_id
WHERE c.taken_by = @user_id
  AND c.status = 'taken'
ORDER BY c.taken_at DESC NULLS LAST, c.id DESC;
"""
            let! coupons = conn.QueryAsync<TakenCoupon>(sql, {| user_id = userId |})
            return coupons |> Seq.toArray
        }

    member _.GetUserStats(userId) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT event_type, COUNT(*)::bigint AS count
FROM coupon_event
WHERE COALESCE(subject_user_id, user_id) = @user_id
GROUP BY event_type;
"""
            let! rows = conn.QueryAsync<EventTypeCountRow>(sql, {| user_id = userId |})

            let counts =
                rows
                |> Seq.fold (fun acc r -> acc |> Map.add r.event_type r.count) Map.empty

            let get (eventType: string) =
                counts
                |> Map.tryFind eventType
                |> Option.defaultValue 0L

            // Net out admin /undo compensations so counts reflect reality.
            let net pos = max 0L (get pos - get (pos + "_reverted"))
            return get "added", net "taken", net "returned", net "used", net "voided", net "reported"
        }

    /// All-time give/take totals for /whois: 'added' = contributed a coupon to the pool,
    /// 'taken' = took one from it, net of returns — a user who took and returned nets to
    /// zero for that coupon (ReturnToAvailable writes 'returned' with user_id = the
    /// returner, same as 'taken', so no join to a separate take event is needed). Nets
    /// "<type>_reverted" the same way GetUserStats does, including 'returned_reverted'
    /// (an admin /undo of a return restores the take). 'reported' nets the take to zero
    /// the same way 'returned' does — TryReportCoupon relinquishes the take, no credit.
    member _.GetUserContributionStats(userId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT
    (COUNT(*) FILTER (WHERE e.event_type = 'added')
     - COUNT(*) FILTER (WHERE e.event_type = 'added_reverted'))::bigint AS added_count,
    COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'added'), 0)
     - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'added_reverted'), 0) AS added_value,
    (COUNT(*) FILTER (WHERE e.event_type = 'taken')
     - COUNT(*) FILTER (WHERE e.event_type = 'taken_reverted')
     - COUNT(*) FILTER (WHERE e.event_type = 'returned')
     + COUNT(*) FILTER (WHERE e.event_type = 'returned_reverted')
     - COUNT(*) FILTER (WHERE e.event_type = 'reported')
     + COUNT(*) FILTER (WHERE e.event_type = 'reported_reverted'))::bigint AS taken_count,
    COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'taken'), 0)
     - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'taken_reverted'), 0)
     - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'returned'), 0)
     + COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'returned_reverted'), 0)
     - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'reported'), 0)
     + COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'reported_reverted'), 0) AS taken_value
FROM coupon_event e
JOIN coupon c ON c.id = e.coupon_id
WHERE COALESCE(e.subject_user_id, e.user_id) = @user_id
  AND e.event_type IN ('added', 'added_reverted', 'taken', 'taken_reverted', 'returned', 'returned_reverted', 'reported', 'reported_reverted');
"""
            return! conn.QuerySingleAsync<UserContributionStats>(sql, {| user_id = userId |})
        }

    /// Last `limit` coupon_event rows for a user (any event_type), newest first, for /whois.
    member _.GetUserRecentActions(userId: int64, limit: int) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT TO_CHAR(ce.created_at, 'YYYY-MM-DD HH24:MI:SS') AS date,
       ce.event_type,
       ce.coupon_id,
       c.value,
       c.min_check
FROM coupon_event ce
LEFT JOIN coupon c ON c.id = ce.coupon_id
WHERE ce.user_id = @user_id
ORDER BY ce.created_at DESC
LIMIT @limit;
"""
            let! rows = conn.QueryAsync<UserActionRow>(sql, {| user_id = userId; limit = limit |})
            return rows |> Seq.toArray
        }

    /// Total distinct users, for /balances pagination math — recomputed every render.
    member _.GetUserCount() =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = """SELECT COUNT(*)::bigint FROM "user";"""
            return! conn.QuerySingleAsync<int64>(sql)
        }

    /// One /balances page: all-user added/taken aggregates (netting "<type>_reverted" like
    /// GetUserContributionStats, "taken" also net of "returned"/"reported" — see
    /// GetUserContributionStats' doc comment), plus two owner-attributed informational counts
    /// (voided/reported coupons this user ADDED). 'voided' events carry the ACTOR's user_id
    /// (owner or admin) with subject_user_id = owner_id only when an admin voided it, while 'reported'
    /// events carry the REPORTER's user_id (TryReportCoupon) — both are joined through
    /// coupon.owner_id here so the attribution is correct and symmetric regardless of which
    /// event type happens to already agree with it. sortMode is a DU matched to one of three
    /// fixed ORDER BY literals below — never built from a raw string.
    member _.GetUserBalances(sortMode: BalanceSortMode, limit: int, offset: int) =
        task {
            use! conn = openConn()
            let orderBy =
                match sortMode with
                | BalanceSortMode.Balance -> "(added_value - taken_value) ASC, user_id ASC"
                | BalanceSortMode.Added -> "added_value DESC, user_id ASC"
                | BalanceSortMode.Taken -> "taken_value DESC, user_id ASC"
            //language=postgresql
            let sql =
                $"""
WITH added AS (
    SELECT COALESCE(e.subject_user_id, e.user_id) AS user_id,
           (COUNT(*) FILTER (WHERE e.event_type = 'added')
            - COUNT(*) FILTER (WHERE e.event_type = 'added_reverted'))::bigint AS cnt,
           COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'added'), 0)
            - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'added_reverted'), 0) AS val
    FROM coupon_event e
    JOIN coupon c ON c.id = e.coupon_id
    WHERE e.event_type IN ('added', 'added_reverted')
    GROUP BY COALESCE(e.subject_user_id, e.user_id)
), taken AS (
    SELECT COALESCE(e.subject_user_id, e.user_id) AS user_id,
           (COUNT(*) FILTER (WHERE e.event_type = 'taken')
            - COUNT(*) FILTER (WHERE e.event_type = 'taken_reverted')
            - COUNT(*) FILTER (WHERE e.event_type = 'returned')
            + COUNT(*) FILTER (WHERE e.event_type = 'returned_reverted')
            - COUNT(*) FILTER (WHERE e.event_type = 'reported')
            + COUNT(*) FILTER (WHERE e.event_type = 'reported_reverted'))::bigint AS cnt,
           COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'taken'), 0)
            - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'taken_reverted'), 0)
            - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'returned'), 0)
            + COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'returned_reverted'), 0)
            - COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'reported'), 0)
            + COALESCE(SUM(c.value) FILTER (WHERE e.event_type = 'reported_reverted'), 0) AS val
    FROM coupon_event e
    JOIN coupon c ON c.id = e.coupon_id
    WHERE e.event_type IN ('taken', 'taken_reverted', 'returned', 'returned_reverted', 'reported', 'reported_reverted')
    GROUP BY COALESCE(e.subject_user_id, e.user_id)
), owner_flags AS (
    SELECT c.owner_id AS user_id,
           (COUNT(*) FILTER (WHERE e.event_type = 'voided')
            - COUNT(*) FILTER (WHERE e.event_type = 'voided_reverted'))::bigint AS voided_cnt,
           (COUNT(*) FILTER (WHERE e.event_type = 'reported')
            - COUNT(*) FILTER (WHERE e.event_type = 'reported_reverted'))::bigint AS reported_cnt
    FROM coupon_event e
    JOIN coupon c ON c.id = e.coupon_id
    WHERE e.event_type IN ('voided', 'voided_reverted', 'reported', 'reported_reverted')
    GROUP BY c.owner_id
), stats AS (
    SELECT
        u.id AS user_id,
        u.username,
        u.first_name,
        u.last_name,
        COALESCE(added.cnt, 0) AS added_count,
        COALESCE(added.val, 0) AS added_value,
        COALESCE(taken.cnt, 0) AS taken_count,
        COALESCE(taken.val, 0) AS taken_value,
        COALESCE(owner_flags.voided_cnt, 0) AS voided_count,
        COALESCE(owner_flags.reported_cnt, 0) AS reported_count
    FROM "user" u
    LEFT JOIN added ON added.user_id = u.id
    LEFT JOIN taken ON taken.user_id = u.id
    LEFT JOIN owner_flags ON owner_flags.user_id = u.id
)
SELECT * FROM stats
ORDER BY {orderBy}
LIMIT @limit OFFSET @offset;
"""
            let! rows = conn.QueryAsync<UserBalanceRow>(sql, {| limit = limit; offset = offset |})
            return rows |> Seq.toArray
        }

    member _.GetPersonalCouponOutcomes(userId: int64) =
        task {
            use! conn = openConn()
            let today = todayUtc ()
            //language=postgresql
            let sql =
                """
SELECT
    COUNT(*) FILTER (WHERE status = 'used')::bigint                                          AS used_count,
    COUNT(*) FILTER (WHERE status IN ('available','taken') AND expires_at < @today)::bigint  AS expired_count,
    COUNT(*) FILTER (WHERE status IN ('available','taken') AND expires_at >= @today)::bigint AS active_count,
    COUNT(*) FILTER (WHERE status = 'voided')::bigint                                        AS voided_count,
    COUNT(*) FILTER (WHERE status = 'reported')::bigint                                      AS reported_count,
    COUNT(*)::bigint                                                                         AS total_count
FROM coupon
WHERE owner_id = @user_id;
"""
            return! conn.QuerySingleAsync<CouponOutcomes>(sql, {| user_id = userId; today = today |})
        }

    member _.GetGlobalCouponStats() =
        task {
            use! conn = openConn()
            let today = todayUtc ()
            //language=postgresql
            let sql =
                """
SELECT
    COUNT(*) FILTER (WHERE status = 'used')::bigint                                          AS used_count,
    COUNT(*) FILTER (WHERE status IN ('available','taken') AND expires_at < @today)::bigint  AS expired_count,
    COUNT(*) FILTER (WHERE status IN ('available','taken') AND expires_at >= @today)::bigint AS active_count,
    COUNT(*) FILTER (WHERE status = 'voided')::bigint                                        AS voided_count,
    COUNT(*) FILTER (WHERE status = 'reported')::bigint                                      AS reported_count,
    COUNT(*)::bigint                                                                         AS total_count
FROM coupon;
"""
            return! conn.QuerySingleAsync<CouponOutcomes>(sql, {| today = today |})
        }

    member _.TryTakeCoupon(couponId, takerId) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)
            let today = todayUtc ()
            let takenAt = utcNow ()

            // Serialize concurrent take attempts for the same user to avoid race conditions on the coupons limit.
            //language=postgresql
            let lockUserSql =
                """
SELECT id
FROM "user"
WHERE id = @taker_id
FOR UPDATE;
"""
            let! _lockedUser =
                conn.QuerySingleOrDefaultAsync<int64>(
                    lockUserSql,
                    {| taker_id = takerId |},
                    tx
                )

            // Enforce max simultaneously taken coupons per user.
            //language=postgresql
            let countSql =
                """
SELECT COUNT(*)::int
FROM coupon
WHERE taken_by = @taker_id
  AND status = 'taken';
"""
            let! takenCount =
                conn.QuerySingleAsync<int>(
                    countSql,
                    {| taker_id = takerId |},
                    tx
                )

            if takenCount >= maxTakenCoupons then
                do! tx.RollbackAsync()
                return LimitReached
            else
            // Atomic: only one taker wins (status must be available)
            //language=postgresql
            let sql =
                """
UPDATE coupon
SET status = 'taken',
    taken_by = @taker_id,
    taken_at = @taken_at
WHERE id = @coupon_id
  AND status = 'available'
  AND expires_at >= @today
  AND (valid_from IS NULL OR valid_from <= @today)
RETURNING *;
"""
            let! updated =
                conn.QueryAsync<Coupon>(
                    sql,
                    {| coupon_id = couponId
                       taker_id = takerId
                       taken_at = takenAt
                       today = today |},
                    tx
                )

            match updated |> Seq.tryHead with
            | None ->
                do! tx.RollbackAsync()
                return NotFoundOrNotAvailable
            | Some coupon ->
                do! insertEvent conn tx coupon.id takerId "taken" None
                do! tx.CommitAsync()
                return Taken coupon
        }

    member _.MarkUsed(couponId, userId) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            //language=postgresql
            let sql =
                """
UPDATE coupon
SET status = 'used'
WHERE id = @coupon_id
AND status = 'taken'
AND taken_by = @user_id;
"""
            let! rows = conn.ExecuteAsync(sql, {| coupon_id = couponId; user_id = userId |}, tx)
            if rows = 1 then
                do! insertEvent conn tx couponId userId "used" None
                do! tx.CommitAsync()
                return true
            else
                do! tx.RollbackAsync()
                return false
        }

    member _.ReturnToAvailable(couponId, userId) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            //language=postgresql
            let sql =
                """
UPDATE coupon
SET status = 'available',
    taken_by = NULL,
    taken_at = NULL
WHERE id = @coupon_id
  AND status = 'taken'
  AND taken_by = @user_id;
"""
            let! rows = conn.ExecuteAsync(sql, {| coupon_id = couponId; user_id = userId |}, tx)
            if rows = 1 then
                do! insertEvent conn tx couponId userId "returned" None
                do! tx.CommitAsync()
                return true
            else
                do! tx.RollbackAsync()
                return false
        }

    member _.GetExpiringTodayAvailable() =
        task {
            use! conn = openConn()
            let today = todayUtc ()
            //language=postgresql
            let sql =
                """
SELECT *
FROM coupon
WHERE status = 'available'
AND expires_at = @today
ORDER BY id;
"""
            let! coupons = conn.QueryAsync<Coupon>(sql, {| today = today |})
            return coupons |> Seq.toArray
        }

    member _.GetUsersWithOverdueTakenCoupons(nowUtc: DateTime, minAge: TimeSpan) =
        task {
            use! conn = openConn()
            // "Today" is derived from the caller-supplied nowUtc (not the injected TimeProvider)
            // since this method — unlike sibling queries — already threads an explicit nowUtc
            // through for the taken_at comparison; the test harness's ?nowUtc= override on
            // /test/run-reminder bypasses the TimeProvider entirely, so todayUtc() would drift.
            let today = DateOnly.FromDateTime(nowUtc)
            //language=postgresql
            let sql =
                """
SELECT taken_by AS user_id, id, value, min_check, expires_at
FROM coupon
WHERE status = 'taken'
  AND taken_by IS NOT NULL
  AND taken_at IS NOT NULL
  AND taken_at <= (@now_utc - (@min_age_seconds * interval '1 second'))
  AND expires_at >= @today
ORDER BY taken_by, id;
"""
            let! rows =
                conn.QueryAsync<OverdueTakenCoupon>(
                    sql,
                    {| now_utc = nowUtc
                       min_age_seconds = int64 minAge.TotalSeconds
                       today = today |}
                )
            return rows |> Seq.toArray
        }

    member _.GetUserEventCounts(eventType: string, sinceUtc: DateTime option, untilUtc: DateTime) =
        task {
            use! conn = openConn()
            // Net out admin /undo compensations: subtract "<type>_reverted" in the same window.
            let revertedType = eventType + "_reverted"
            //language=postgresql
            let sql =
                """
SELECT COALESCE(e.subject_user_id, e.user_id) AS user_id,
       u.username,
       u.first_name,
       (COUNT(*) FILTER (WHERE e.event_type = @event_type)
        - COUNT(*) FILTER (WHERE e.event_type = @reverted_type))::bigint AS count
FROM coupon_event e
JOIN "user" u ON u.id = COALESCE(e.subject_user_id, e.user_id)
WHERE e.event_type IN (@event_type, @reverted_type)
  AND (NOT @has_since OR e.created_at >= @since_utc)
  AND e.created_at < @until_utc
GROUP BY COALESCE(e.subject_user_id, e.user_id), u.username, u.first_name
HAVING (COUNT(*) FILTER (WHERE e.event_type = @event_type)
        - COUNT(*) FILTER (WHERE e.event_type = @reverted_type)) > 0
ORDER BY count DESC, COALESCE(e.subject_user_id, e.user_id);
"""
            // @has_since gates the lower bound so the SQL text stays constant (preparable, and
            // Rider can still validate it). @since_utc is always a real timestamptz value — never
            // null — so when there is no bound we pass an unused placeholder (untilUtc) that the
            // @has_since guard short-circuits away.
            let! rows =
                conn.QueryAsync<UserEventCount>(
                    sql,
                    {| event_type = eventType
                       reverted_type = revertedType
                       has_since = Option.isSome sinceUtc
                       since_utc = (sinceUtc |> Option.defaultValue untilUtc)
                       until_utc = untilUtc |}
                )
            return rows |> Seq.toArray
        }

    /// Per-owner count of reports RECEIVED, for the §8a community leaderboard's social-pressure
    /// marker. Deliberately keyed on the coupon's owner_id, NOT coupon_event.user_id (the
    /// 'reported' event's user_id is the REPORTER) — reusing GetUserEventCounts("reported") here
    /// would credit the shame to the reporter and exonerate the adder who forgot to void.
    /// ReportFlowTests test 13 guards this. Nets out reported_reverted the same way
    /// GetUserEventCounts nets "<type>_reverted".
    member _.GetReportedCountsByOwner(sinceUtc: DateTime option, untilUtc: DateTime) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT c.owner_id AS user_id,
       (COUNT(*) FILTER (WHERE e.event_type = 'reported')
        - COUNT(*) FILTER (WHERE e.event_type = 'reported_reverted'))::bigint AS count
FROM coupon_event e
JOIN coupon c ON c.id = e.coupon_id
WHERE e.event_type IN ('reported', 'reported_reverted')
  AND (NOT @has_since OR e.created_at >= @since_utc)
  AND e.created_at < @until_utc
GROUP BY c.owner_id
HAVING (COUNT(*) FILTER (WHERE e.event_type = 'reported')
        - COUNT(*) FILTER (WHERE e.event_type = 'reported_reverted')) > 0;
"""
            let! rows =
                conn.QueryAsync<ReportedCountRow>(
                    sql,
                    {| has_since = Option.isSome sinceUtc
                       since_utc = (sinceUtc |> Option.defaultValue untilUtc)
                       until_utc = untilUtc |}
                )
            return rows |> Seq.toArray
        }

    /// Users who used a coupon within the last `lookbackDays` whole UTC days and added nothing
    /// since — someone who keeps forgetting is reminded on that many days in a row.
    member _.GetUsersWhoUsedButDidNotAdd(nowUtc: DateTime, lookbackDays: int) =
        task {
            use! conn = openConn()
            let today = DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc)
            let windowStart = today.AddDays(-(float lookbackDays))
            let windowEnd = today

            //language=postgresql
            let sql =
                """
SELECT DISTINCT u.user_id
FROM (
    SELECT user_id, MAX(created_at) AS last_used_at
    FROM coupon_event
    WHERE event_type = 'used'
      AND created_at >= @window_start
      AND created_at < @window_end
    GROUP BY user_id
) u
WHERE NOT EXISTS (
    SELECT 1
    FROM coupon_event e
    WHERE e.user_id = u.user_id
      AND e.event_type = 'added'
      AND e.created_at > u.last_used_at
)
ORDER BY u.user_id;
"""
            let! userIds =
                conn.QueryAsync<int64>(
                    sql,
                    {| window_start = windowStart
                       window_end = windowEnd |}
                )
            return userIds |> Seq.toArray
        }

    member _.GetPendingAddFlow(userId: int64) =
        task {
            use! conn = openConn()
            let nowUtc = utcNow ()
            // Expire after 1 hour of inactivity.
            //language=postgresql
            let expireSql =
                """
DELETE FROM pending_add
WHERE user_id = @user_id
  AND updated_at < (@now_utc - interval '1 hour');
"""
            let! _ = conn.ExecuteAsync(expireSql, {| user_id = userId; now_utc = nowUtc |})

            //language=postgresql
            let sql =
                """
SELECT *
FROM pending_add
WHERE user_id = @user_id;
"""
            let! row = conn.QuerySingleOrDefaultAsync<PendingAddFlow>(sql, {| user_id = userId |})
            if obj.ReferenceEquals(row, null) then
                return None
            else
                return Some row
        }

    member _.UpsertPendingAddFlow(flow: PendingAddFlow) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO pending_add (user_id, stage, photo_file_id, value, min_check, expires_at, barcode_text, valid_from, updated_at)
VALUES (@user_id, @stage, @photo_file_id, @value, @min_check, @expires_at, @barcode_text, @valid_from, @updated_at)
ON CONFLICT (user_id) DO UPDATE
SET stage = EXCLUDED.stage,
    photo_file_id = EXCLUDED.photo_file_id,
    value = EXCLUDED.value,
    min_check = EXCLUDED.min_check,
    expires_at = EXCLUDED.expires_at,
    barcode_text = EXCLUDED.barcode_text,
    valid_from = EXCLUDED.valid_from,
    updated_at = EXCLUDED.updated_at;
"""
            let! _ = conn.ExecuteAsync(sql, flow)
            return ()
        }

    member _.ClearPendingAddFlow(userId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "DELETE FROM pending_add WHERE user_id = @user_id;"
            let! _ = conn.ExecuteAsync(sql, {| user_id = userId |})
            return ()
        }

    member _.SetPendingFeedback(userId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO pending_feedback (user_id)
VALUES (@user_id)
ON CONFLICT (user_id) DO UPDATE
SET created_at = EXCLUDED.created_at;
"""
            let! _ = conn.ExecuteAsync(sql, {| user_id = userId |})
            return ()
        }

    /// Deletes pending flag and returns true if it existed and was not expired.
    member _.TryConsumePendingFeedback(userId: int64) =
        task {
            use! conn = openConn()
            let nowUtc = utcNow ()
            // Expire after 24 hours of inactivity.
            //language=postgresql
            let expireSql =
                """
DELETE FROM pending_feedback
WHERE user_id = @user_id
  AND created_at < (@now_utc - interval '24 hours');
"""
            let! _ = conn.ExecuteAsync(expireSql, {| user_id = userId; now_utc = nowUtc |})

            //language=postgresql
            let sql =
                """
DELETE FROM pending_feedback
WHERE user_id = @user_id
RETURNING user_id;
"""
            let! deleted = conn.QueryAsync<int64>(sql, {| user_id = userId |})
            return deleted |> Seq.isEmpty |> not
        }

    member _.ClearPendingFeedback(userId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "DELETE FROM pending_feedback WHERE user_id = @user_id;"
            let! _ = conn.ExecuteAsync(sql, {| user_id = userId |})
            return ()
        }

    member _.VoidCoupon(couponId: int, userId: int64, isAdmin: bool) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)
            let today = todayUtc ()

            // First, read the coupon to capture taken_by before we clear it.
            //language=postgresql
            let selectSql =
                """
SELECT *
FROM coupon
WHERE id = @coupon_id
  AND status IN ('available', 'taken', 'reported')
  AND expires_at >= @today
  AND (@is_admin OR owner_id = @user_id)
FOR UPDATE;
"""
            let! selectRows =
                conn.QueryAsync<Coupon>(
                    selectSql,
                    {| coupon_id = couponId
                       today = today
                       user_id = userId
                       is_admin = isAdmin |},
                    tx
                )

            match selectRows |> Seq.tryHead with
            | None ->
                do! tx.RollbackAsync()
                return VoidCouponResult.NotFoundOrNotAllowed
            | Some original ->
                let takenBy =
                    if original.status = "taken" && original.taken_by.HasValue then
                        Some original.taken_by.Value
                    else
                        None

                //language=postgresql
                let updateSql =
                    """
UPDATE coupon
SET status = 'voided',
    taken_by = NULL,
    taken_at = NULL
WHERE id = @coupon_id;
"""
                let! _ = conn.ExecuteAsync(updateSql, {| coupon_id = couponId |}, tx)

                // userId is the actor (owner self-voiding, or an admin); subject is only set
                // when an admin voids someone else's coupon, so the OWNER keeps the mark.
                let subjectUserId = if userId = original.owner_id then None else Some original.owner_id
                do! insertEvent conn tx couponId userId "voided" subjectUserId
                do! tx.CommitAsync()
                return VoidCouponResult.Voided ({ original with status = "voided"; taken_by = Nullable(); taken_at = Nullable() }, takenBy)
        }

    /// Holder reports a coupon as already used externally: taken -> reported, clearing
    /// taken_by/taken_at (mirrors VoidCoupon). Only the current holder may report.
    member _.TryReportCoupon(couponId: int, reporterId: int64) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            // Lock the row first so a concurrent /void or /used can't race the report
            // (same SELECT ... FOR UPDATE + validate-then-UPDATE-by-id pattern as VoidCoupon).
            //language=postgresql
            let selectSql = "SELECT * FROM coupon WHERE id = @coupon_id FOR UPDATE;"
            let! rows = conn.QueryAsync<Coupon>(selectSql, {| coupon_id = couponId |}, tx)

            match rows |> Seq.tryHead with
            | None ->
                do! tx.RollbackAsync()
                return ReportCouponResult.NotFound
            | Some original when original.status <> "taken" ->
                do! tx.RollbackAsync()
                return ReportCouponResult.NotActive
            | Some original when not original.taken_by.HasValue || original.taken_by.Value <> reporterId ->
                do! tx.RollbackAsync()
                return ReportCouponResult.NotHolder
            | Some _ ->
                //language=postgresql
                let updateSql =
                    """
UPDATE coupon
SET status = 'reported',
    taken_by = NULL,
    taken_at = NULL
WHERE id = @coupon_id;
"""
                let! _ = conn.ExecuteAsync(updateSql, {| coupon_id = couponId |}, tx)
                do! insertEvent conn tx couponId reporterId "reported" None
                let! updated = conn.QueryAsync<Coupon>("SELECT * FROM coupon WHERE id = @coupon_id;", {| coupon_id = couponId |}, tx)
                do! tx.CommitAsync()
                return ReportCouponResult.Reported (updated |> Seq.head)
        }

    /// The adder's own coupons currently sitting in 'reported' status (§4).
    member _.GetReportedCouponsByOwner(ownerId: int64) =
        task {
            use! conn = openConn()
            // Deliberately no expires_at filter: an expired reported coupon must stay visible
            // so the adder can still retroactively mark it "Использован", same call already
            // made for expired taken coupons in GetCouponsTakenBy.
            //language=postgresql
            let sql =
                """
SELECT *
FROM coupon
WHERE owner_id = @owner_id
  AND status = 'reported'
ORDER BY expires_at, id;
"""
            let! coupons = conn.QueryAsync<Coupon>(sql, {| owner_id = ownerId |})
            return coupons |> Seq.toArray
        }

    /// Owner-only path from 'reported' -> 'used' (distinct from MarkUsed, which is taker-only
    /// from 'taken').
    member _.MarkReportedUsed(couponId: int, ownerId: int64) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            //language=postgresql
            let sql =
                """
UPDATE coupon
SET status = 'used'
WHERE id = @coupon_id
  AND status = 'reported'
  AND owner_id = @owner_id;
"""
            let! rows = conn.ExecuteAsync(sql, {| coupon_id = couponId; owner_id = ownerId |}, tx)
            if rows = 1 then
                do! insertEvent conn tx couponId ownerId "used" None
                do! tx.CommitAsync()
                return true
            else
                do! tx.RollbackAsync()
                return false
        }

    /// Admin-only rewind: reverses the latest *live* (not-yet-reverted) action on a coupon
    /// and appends a compensating "<type>_reverted" event. Repeated calls peel back further.
    member _.UndoLastEvent(couponId: int, adminId: int64) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            // Lock the coupon row for the duration of the undo.
            //language=postgresql
            let selectCouponSql = "SELECT * FROM coupon WHERE id = @coupon_id FOR UPDATE;"
            let! couponRows = conn.QueryAsync<Coupon>(selectCouponSql, {| coupon_id = couponId |}, tx)

            match couponRows |> Seq.tryHead with
            | None ->
                do! tx.RollbackAsync()
                return UndoResult.CouponNotFound
            | Some _ ->
                // Full event stream, newest first.
                //language=postgresql
                let eventsSql =
                    """
SELECT id, coupon_id, user_id, event_type, created_at
FROM coupon_event
WHERE coupon_id = @coupon_id
ORDER BY created_at DESC, id DESC;
"""
                let! eventRows = conn.QueryAsync<CouponEvent>(eventsSql, {| coupon_id = couponId |}, tx)
                let events = eventRows |> Seq.toArray

                // Pick the latest live action. Reverts are strictly LIFO, so a skip counter
                // pairs each "*_reverted" with the action it cancelled.
                let isRevert (et: string) = et.EndsWith("_reverted", StringComparison.Ordinal)
                let target =
                    let mutable skip = 0
                    let mutable found = None
                    let mutable i = 0
                    while found.IsNone && i < events.Length do
                        let ev = events[i]
                        if isRevert ev.event_type then skip <- skip + 1
                        elif skip > 0 then skip <- skip - 1
                        else found <- Some ev
                        i <- i + 1
                    found

                match target with
                | None ->
                    do! tx.RollbackAsync()
                    return UndoResult.NothingToUndo
                | Some ev ->
                    // Apply a guarded revert (WHERE status = expected post-state), append the
                    // compensating event, and return the post-undo snapshot.
                    let finish (updateSql: string) (parms: 'p) (pocketChange: UndoPocketChange) =
                        task {
                            let! rows = conn.ExecuteAsync(updateSql, parms, tx)
                            if rows <> 1 then
                                do! tx.RollbackAsync()
                                return UndoResult.StateChanged
                            else
                                do! insertEvent conn tx couponId adminId (ev.event_type + "_reverted") (Some ev.user_id)
                                let! updated = conn.QueryAsync<Coupon>("SELECT * FROM coupon WHERE id = @coupon_id;", {| coupon_id = couponId |}, tx)
                                do! tx.CommitAsync()
                                return UndoResult.Undone(updated |> Seq.head, ev.event_type, pocketChange)
                        }

                    match ev.event_type with
                    | "used" ->
                        // taken_by/taken_at were never cleared on use; just flip status back.
                        //language=postgresql
                        let sql = "UPDATE coupon SET status = 'taken' WHERE id = @coupon_id AND status = 'used';"
                        return! finish sql {| coupon_id = couponId |} (UndoPocketChange.BackToPocket ev.user_id)
                    | "taken" ->
                        //language=postgresql
                        let sql = "UPDATE coupon SET status = 'available', taken_by = NULL, taken_at = NULL WHERE id = @coupon_id AND status = 'taken';"
                        return! finish sql {| coupon_id = couponId |} (UndoPocketChange.RemovedFromPocket ev.user_id)
                    | "returned" ->
                        // Restore the holder; recover taken_at from the most recent prior take.
                        //language=postgresql
                        let sql =
                            """
UPDATE coupon
SET status = 'taken',
    taken_by = @taken_by,
    taken_at = COALESCE((SELECT MAX(created_at) FROM coupon_event WHERE coupon_id = @coupon_id AND event_type = 'taken'), @now)
WHERE id = @coupon_id AND status = 'available';
"""
                        return! finish sql {| coupon_id = couponId; taken_by = ev.user_id; now = utcNow () |} (UndoPocketChange.BackToPocket ev.user_id)
                    | "voided" ->
                        // Back to the common pool; prior holder is not restored.
                        //language=postgresql
                        let sql = "UPDATE coupon SET status = 'available', taken_by = NULL, taken_at = NULL WHERE id = @coupon_id AND status = 'voided';"
                        return! finish sql {| coupon_id = couponId |} UndoPocketChange.Untouched
                    | "reported" ->
                        // Restore the reporter's pocket; recover taken_at from the most recent prior take
                        // (mirrors the "returned" case above). Reporter is recovered from the 'reported'
                        // event's user_id — no separate column stores it (see plan §1).
                        //language=postgresql
                        let sql =
                            """
UPDATE coupon
SET status = 'taken',
    taken_by = @taken_by,
    taken_at = COALESCE((SELECT MAX(created_at) FROM coupon_event WHERE coupon_id = @coupon_id AND event_type = 'taken'), @now)
WHERE id = @coupon_id AND status = 'reported';
"""
                        return! finish sql {| coupon_id = couponId; taken_by = ev.user_id; now = utcNow () |} (UndoPocketChange.BackToPocket ev.user_id)
                    | other ->
                        // "added" (terminal — use /void) or anything unrecognised.
                        do! tx.RollbackAsync()
                        return UndoResult.NotUndoable other
        }

    member _.GetVoidableCouponsByOwner(ownerId: int64) =
        task {
            use! conn = openConn()
            let today = todayUtc ()
            //language=postgresql
            let sql =
                """
SELECT *
FROM coupon
WHERE owner_id = @owner_id
  AND status IN ('available', 'taken', 'reported')
  AND expires_at >= @today
ORDER BY expires_at, id;
"""
            let! coupons = conn.QueryAsync<Coupon>(sql, {| owner_id = ownerId; today = today |})
            return coupons |> Seq.toArray
        }

    member _.GetCouponEventHistory(couponId: int) =
        task {
            use! conn = openConn()
            // For "<type>_reverted" rows ce.user_id is the admin and ce.subject_user_id is
            // the user whose action was undone; render "Admin → Victim" for those rows only.
            //language=postgresql
            let sql = """
SELECT TO_CHAR(ce.created_at, 'YYYY-MM-DD HH24:MI:SS') AS date,
       CASE
           WHEN ce.subject_user_id IS NOT NULL THEN
               COALESCE(actor.username, COALESCE(actor.first_name, '') || COALESCE(actor.last_name, '')) || ' → ' ||
               COALESCE(subject.username, COALESCE(subject.first_name, '') || COALESCE(subject.last_name, ''))
           ELSE
               COALESCE(actor.username, COALESCE(actor.first_name, '') || COALESCE(actor.last_name, ''))
       END AS "user",
       ce.event_type
FROM coupon_event ce
         JOIN public."user" actor ON actor.id = ce.user_id
         LEFT JOIN public."user" subject ON subject.id = ce.subject_user_id
WHERE ce.coupon_id = @couponId
ORDER BY ce.created_at;
"""
            let! rows = conn.QueryAsync<CouponEventHistoryRow>(sql, {| couponId = couponId |})
            return rows |> Seq.toArray
        }

    // ── Chat message monitoring ──────────────────────────────────────

    member _.SaveChatMessage(chatId: int64, messageId: int64, userId: int64, text: string | null, hasPhoto: bool, hasDocument: bool, replyToMessageId: Nullable<int64>) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO chat_message (chat_id, message_id, user_id, text, has_photo, has_document, reply_to_message_id)
VALUES (@chat_id, @message_id, @user_id, @text, @has_photo, @has_document, @reply_to_message_id)
ON CONFLICT (chat_id, message_id) DO NOTHING;
"""
            let! _ = conn.ExecuteAsync(sql,
                {| chat_id = chatId
                   message_id = messageId
                   user_id = userId
                   text = text
                   has_photo = hasPhoto
                   has_document = hasDocument
                   reply_to_message_id = replyToMessageId |})
            return ()
        }

    member _.DeleteOldChatMessages(olderThan: DateTime) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "DELETE FROM chat_message WHERE created_at < @older_than;"
            let! deleted = conn.ExecuteAsync(sql, {| older_than = olderThan |})
            return deleted
        }

    member _.GetRecentChatMessages(chatId: int64, since: DateTime) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT cm.user_id, cm.message_id, cm.text, cm.has_photo, cm.has_document,
       cm.reply_to_message_id, cm.created_at
FROM chat_message cm
WHERE cm.chat_id = @chat_id
  AND cm.created_at >= @since
ORDER BY cm.created_at;
"""
            let! rows = conn.QueryAsync<ChatMessageRow>(sql, {| chat_id = chatId; since = since |})
            return rows |> Seq.toArray
        }

    // ── User feedback ────────────────────────────────────────────────

    member _.SaveUserFeedback(userId: int64, feedbackText: string | null, hasMedia: bool, telegramMessageId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO user_feedback (user_id, feedback_text, has_media, telegram_message_id)
VALUES (@user_id, @feedback_text, @has_media, @telegram_message_id)
RETURNING id;
"""
            let! id = conn.QuerySingleAsync<int64>(sql,
                {| user_id = userId
                   feedback_text = feedbackText
                   has_media = hasMedia
                   telegram_message_id = telegramMessageId |})
            return id
        }

    member _.UpdateFeedbackGitHubIssue(feedbackId: int64, issueNumber: int) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "UPDATE user_feedback SET github_issue_number = @issue_number WHERE id = @id;"
            let! _ = conn.ExecuteAsync(sql, {| id = feedbackId; issue_number = issueNumber |})
            return ()
        }

    /// One row per admin a feedback message was forwarded to — resolves a later /reply
    /// (Telegram reply to that forwarded copy) back to the feedback row.
    member _.SaveFeedbackDelivery(feedbackId: int64, adminChatId: int64, adminMessageId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO feedback_delivery (feedback_id, admin_chat_id, admin_message_id)
VALUES (@feedback_id, @admin_chat_id, @admin_message_id);
"""
            let! _ = conn.ExecuteAsync(sql,
                {| feedback_id = feedbackId
                   admin_chat_id = adminChatId
                   admin_message_id = adminMessageId |})
            return ()
        }

    /// Resolves the target of a /reply: the admin's chat id + the message id they replied to
    /// must match a forwarded feedback copy in feedback_delivery.
    member _.GetFeedbackDeliveryTarget(adminChatId: int64, adminMessageId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
SELECT fd.feedback_id, uf.user_id, uf.telegram_message_id
FROM feedback_delivery fd
JOIN user_feedback uf ON uf.id = fd.feedback_id
WHERE fd.admin_chat_id = @admin_chat_id AND fd.admin_message_id = @admin_message_id;
"""
            let! rows = conn.QueryAsync<FeedbackReplyTarget>(sql, {| admin_chat_id = adminChatId; admin_message_id = adminMessageId |})
            return rows |> Seq.tryHead
        }

    /// The forwarded-copy message id for a given admin, so a reply notification can be sent
    /// as a reply to THEIR own copy rather than unanchored.
    member _.GetFeedbackDeliveryForAdmin(feedbackId: int64, adminChatId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "SELECT admin_message_id FROM feedback_delivery WHERE feedback_id = @feedback_id AND admin_chat_id = @admin_chat_id;"
            let! rows = conn.QueryAsync<int64>(sql, {| feedback_id = feedbackId; admin_chat_id = adminChatId |})
            return rows |> Seq.tryHead
        }

    /// Records an admin's /reply attempt, including delivery failures (blocked bot, etc.).
    member _.SaveFeedbackReply(feedbackId: int64, adminId: int64, replyText: string, delivered: bool) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
INSERT INTO feedback_reply (feedback_id, admin_id, reply_text, delivered)
VALUES (@feedback_id, @admin_id, @reply_text, @delivered);
"""
            let! _ = conn.ExecuteAsync(sql,
                {| feedback_id = feedbackId
                   admin_id = adminId
                   reply_text = replyText
                   delivered = delivered |})
            return ()
        }

    // ── Album upload batches ─────────────────────────────────────────────

    /// Atomic per-user "create-or-find batch + abandon any other active batches"
    /// sequence. Both DB writes happen in one transaction guarded by a per-user
    /// advisory lock so concurrent webhooks from the same user can't both create
    /// a batch and then each abandon the other (the bug we hit when two
    /// truly-simultaneous webhooks landed within the same millisecond).
    ///
    /// Returns:
    ///   batchId   — the batch row for (user, media_group_id) — newly inserted or
    ///               reused.
    ///   isNew     — true if we just inserted; false if an active batch with the
    ///               same media_group_id already existed (e.g. subsequent photos
    ///               of the same album).
    ///   abandoned — the rows DELETEd for this user's OTHER active media_group_ids
    ///               (always empty when isNew = false). The caller iterates this
    ///               to edit each old batch's bulk-confirm message.
    ///
    /// Also reaps stale 'open' batches (>1h old) opportunistically.
    member _.CreateBatchAtomically(userId: int64, mediaGroupId: string, chatId: int64) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            // Album operations serialize by user ID in the bigint advisory-lock namespace.
            let! _ = conn.ExecuteAsync("SELECT pg_advisory_xact_lock(@u)", {| u = userId |}, tx)

            // A new album supersedes any single-photo wizard in progress. Doing
            // the wipe inside this transaction (under the advisory lock) means
            // a concurrent /add command cannot leave its UpsertPendingAddFlow
            // row standing alongside the freshly-created batch — either /add
            // wins the lock first (and album then wipes it) or album wins first
            // (and /add's later AbandonOpenBatchesExcept, also lock-protected,
            // kills the batch the user just abandoned by typing /add).
            let! _ =
                conn.ExecuteAsync(
                    "DELETE FROM pending_add WHERE user_id = @u",
                    {| u = userId |},
                    tx)

            // Housekeeping: reap stale rows (any user) before competing for a new slot.
            //   - 'open' batches > 1h old: the user never finished uploading and we
            //     never finalized. Fair to delete.
            //   - 'awaiting_user' batches > 1h old with bulk_message_id IS NULL:
            //     the bot crashed between TryFlipBatchToAwaiting and the SendMessage
            //     that delivers the bulk-confirm UI. The user has no message to
            //     interact with, so this row leaks forever otherwise — recovery
            //     skips awaiting_user, and only the user uploading another album
            //     would abandon it.
            //language=postgresql
            let reapSql =
                """
DELETE FROM pending_add_batch
WHERE (status = 'open'
       OR (status = 'awaiting_user' AND bulk_message_id IS NULL))
  AND updated_at < (@now_utc - interval '1 hour');
"""
            let! reapedCount = conn.ExecuteAsync(reapSql, {| now_utc = utcNow () |}, tx)

            //language=postgresql
            let insertSql =
                """
INSERT INTO pending_add_batch (user_id, media_group_id, bulk_chat_id)
VALUES (@user_id, @media_group_id, @chat_id)
ON CONFLICT (user_id, media_group_id) WHERE status IN ('open','awaiting_user')
DO NOTHING
RETURNING id;
"""
            let! newId =
                conn.QuerySingleOrDefaultAsync<Nullable<int64>>(
                    insertSql,
                    {| user_id = userId; media_group_id = mediaGroupId; chat_id = chatId |},
                    tx)

            if newId.HasValue then
                // New batch — abandon any other active batches for this user
                // (different media_group_id). The advisory lock guarantees no
                // other webhook for this user is between create and abandon.
                //language=postgresql
                let abandonSql =
                    """
DELETE FROM pending_add_batch
WHERE user_id = @user_id
  AND status IN ('open', 'awaiting_user')
  AND id <> @except_id
RETURNING *;
"""
                let! abandonedRows =
                    conn.QueryAsync<PendingAddBatch>(
                        abandonSql,
                        {| user_id = userId; except_id = newId.Value |},
                        tx)
                let abandoned = abandonedRows |> Seq.toArray
                do! tx.CommitAsync()
                return newId.Value, true, abandoned, reapedCount
            else
                //language=postgresql
                let findSql =
                    """
SELECT id
FROM pending_add_batch
WHERE user_id = @user_id
  AND media_group_id = @media_group_id
  AND status IN ('open', 'awaiting_user')
LIMIT 1;
"""
                let! existingId =
                    conn.QuerySingleAsync<int64>(
                        findSql,
                        {| user_id = userId; media_group_id = mediaGroupId |},
                        tx)
                do! tx.CommitAsync()
                return existingId, false, [||], reapedCount
        }

    /// Deletes all of the user's active batches except `exceptId` (if provided).
    /// Returns the deleted rows so the caller can edit their bulk-confirm messages.
    ///
    /// Takes the per-user advisory lock so this serialises with
    /// CreateBatchAtomically. Without that, a command like `/add` arriving
    /// concurrently with an album webhook can interleave: /add sees no batch
    /// to abandon and inserts pending_add; the album webhook then commits a
    /// fresh batch; user ends up in BOTH flows simultaneously.
    member _.AbandonOpenBatchesExcept(userId: int64, exceptId: int64 option) =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)
            let! _ = conn.ExecuteAsync("SELECT pg_advisory_xact_lock(@u)", {| u = userId |}, tx)
            //language=postgresql
            let sql =
                """
DELETE FROM pending_add_batch
WHERE user_id = @user_id
  AND status IN ('open', 'awaiting_user')
  AND (@except_id IS NULL OR id <> @except_id)
RETURNING *;
"""
            let exceptParam =
                match exceptId with
                | Some v -> Nullable v
                | None -> Nullable()
            let! rows = conn.QueryAsync<PendingAddBatch>(sql, {| user_id = userId; except_id = exceptParam |}, tx)
            let arr = rows |> Seq.toArray
            do! tx.CommitAsync()
            return arr
        }

    /// Sets bulk_message_id on a batch row. Returns true if the row was found
    /// and updated; false if the row no longer exists (the batch was abandoned
    /// during the SendMessage RPC that produced this messageId). Callers MUST
    /// inspect the result — on false, the just-sent message is an orphan and
    /// should be deleted to avoid a "Получил, обрабатываю купоны..." or
    /// bulk-confirm message lingering in the user's chat with no batch behind it.
    member _.SetBatchBulkMessageId(batchId: int64, messageId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "UPDATE pending_add_batch SET bulk_message_id = @msg_id, updated_at = @now_utc WHERE id = @id;"
            let! affected = conn.ExecuteAsync(sql, {| id = batchId; msg_id = messageId; now_utc = utcNow () |})
            return affected > 0
        }

    member _.ClearBatch(batchId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "DELETE FROM pending_add_batch WHERE id = @id;"
            let! _ = conn.ExecuteAsync(sql, {| id = batchId |})
            return ()
        }

    /// Atomic flip 'awaiting_user' -> 'processing' scoped to (batchId, userId).
    /// Returns Some batch if THIS caller won the claim — i.e. it's exclusively
    /// allowed to run BulkBatchConfirm or BulkBatchCancel for this batch.
    /// Returns None if another callback beat us to it (or the batch was already
    /// gone / belongs to a different user / never reached awaiting_user).
    ///
    /// This is what serialises a confirm-click and a cancel-click that arrive
    /// within microseconds of each other from the same user: only one of the
    /// two callback handlers sees a row back; the other answers "уже устарел".
    /// 'processing' is a transient terminal state — BulkBatchConfirm /
    /// BulkBatchCancel always end with ClearBatch (DELETE), so 'processing'
    /// only outlives the winning callback handler if the bot crashes mid-action,
    /// in which case the 1h TTL reaper in CreateBatchAtomically cleans it up.
    member _.TryClaimAwaitingBatch(batchId: int64, userId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch
SET status = 'processing', updated_at = @now_utc
WHERE id = @id AND user_id = @user_id AND status = 'awaiting_user'
RETURNING *;
"""
            let! row =
                conn.QuerySingleOrDefaultAsync<PendingAddBatch>(
                    sql,
                    {| id = batchId; user_id = userId; now_utc = utcNow () |})
            if obj.ReferenceEquals(row, null) then return None
            else return Some row
        }

    /// Atomic flip 'open' -> 'awaiting_user'. Returns true if THIS caller won the
    /// flip (i.e. it's our job to render the bulk-confirm UI). Returns false if
    /// another finalize handler beat us to it, or the batch was abandoned.
    member _.TryFlipBatchToAwaiting(batchId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch
SET status = 'awaiting_user', updated_at = @now_utc
WHERE id = @id AND status = 'open'
RETURNING id;
"""
            let! flipped =
                conn.QuerySingleOrDefaultAsync<Nullable<int64>>(
                    sql,
                    {| id = batchId; now_utc = utcNow () |})
            return flipped.HasValue
        }

    /// Atomically reclassify any items still 'pending' at this instant as
    /// 'needs_input' with reason 'timeout'. Returns the count for logging/metrics.
    /// Late OCR writes will no-op because OCR's UPDATE is guarded WHERE status='pending'.
    member _.ClaimPendingItemsAsTimeout(batchId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch_item
SET status = 'needs_input', failure_note = 'timeout'
WHERE batch_id = @batch_id AND status = 'pending'
RETURNING id;
"""
            let! ids = conn.QueryAsync<int64>(sql, {| batch_id = batchId |})
            return ids |> Seq.length
        }

    /// Inserts a new item under a batch. Locks the batch row to serialize seq
    /// assignment under concurrent webhook arrivals. Redelivery is checked BEFORE the open-status
    /// lock, so it reports DuplicatePhoto even after finalize; status='open' only (not 'awaiting_user').
    member _.AddBatchItem(batchId: int64, photoFileId: string, photoMessageId: int64) : Task<AddBatchItemResult> =
        task {
            use! conn = openConn()
            use tx = conn.BeginTransaction(IsolationLevel.ReadCommitted)

            //language=postgresql
            let dupSql = "SELECT id FROM pending_add_batch_item WHERE batch_id = @batch_id AND photo_file_id = @photo_file_id;"
            let! existingId =
                conn.QuerySingleOrDefaultAsync<Nullable<int64>>(
                    dupSql,
                    {| batch_id = batchId; photo_file_id = photoFileId |},
                    tx)
            if existingId.HasValue then
                do! tx.CommitAsync()
                return AddBatchItemResult.DuplicatePhoto
            else

            //language=postgresql
            let lockSql =
                """
SELECT id FROM pending_add_batch
WHERE id = @id AND status = 'open'
FOR UPDATE;
"""
            let! lockedId =
                conn.QuerySingleOrDefaultAsync<Nullable<int64>>(lockSql, {| id = batchId |}, tx)
            if not lockedId.HasValue then
                do! tx.RollbackAsync()
                return AddBatchItemResult.BatchNotOpen
            else
                //language=postgresql
                let insertSql =
                    """
INSERT INTO pending_add_batch_item (batch_id, seq, photo_file_id, photo_message_id, status)
SELECT @batch_id,
       COALESCE((SELECT MAX(seq) FROM pending_add_batch_item WHERE batch_id = @batch_id), 0) + 1,
       @photo_file_id,
       @photo_message_id,
       'pending'
ON CONFLICT (batch_id, photo_file_id) DO NOTHING
RETURNING id;
"""
                let! newId =
                    conn.QuerySingleOrDefaultAsync<Nullable<int64>>(
                        insertSql,
                        {| batch_id = batchId
                           photo_file_id = photoFileId
                           photo_message_id = photoMessageId |},
                        tx)
                if newId.HasValue then
                    // Bump batch updated_at so the TTL reaper doesn't pick it up mid-album.
                    //language=postgresql
                    let touchSql = "UPDATE pending_add_batch SET updated_at = @now_utc WHERE id = @id;"
                    let! _ = conn.ExecuteAsync(touchSql, {| id = batchId; now_utc = utcNow () |}, tx)
                    do! tx.CommitAsync()
                    return AddBatchItemResult.ItemAdded newId.Value
                else
                    // Lost a race against a concurrent insert of the same
                    // photo_file_id that landed between our dup-check and here.
                    do! tx.RollbackAsync()
                    return AddBatchItemResult.DuplicatePhoto
        }

    /// Conditional OCR-success write: only updates if the row is still 'pending'.
    /// Returns true if the update landed (i.e. finalize hasn't already claimed it).
    member _.UpdateBatchItemOcrOk(
            itemId: int64,
            value: Nullable<decimal>,
            minCheck: Nullable<decimal>,
            expiresAt: Nullable<DateOnly>,
            barcodeText: string | null,
            validFrom: Nullable<DateOnly>) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch_item
SET status = 'ok',
    value = @value,
    min_check = @min_check,
    expires_at = @expires_at,
    barcode_text = @barcode_text,
    valid_from = @valid_from
WHERE id = @id AND status = 'pending';
"""
            let! affected =
                conn.ExecuteAsync(
                    sql,
                    {| id = itemId
                       value = value
                       min_check = minCheck
                       expires_at = expiresAt
                       barcode_text = barcodeText
                       valid_from = validFrom |})
            return affected > 0
        }

    member _.UpdateBatchItemNeedsInput(itemId: int64, reason: string) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch_item
SET status = 'needs_input', failure_note = @reason
WHERE id = @id AND status = 'pending';
"""
            let! affected = conn.ExecuteAsync(sql, {| id = itemId; reason = reason |})
            return affected > 0
        }

    member _.MarkBatchItemInserted(itemId: int64, couponId: int) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch_item
SET status = 'inserted', failure_note = @note
WHERE id = @id;
"""
            let! _ = conn.ExecuteAsync(sql, {| id = itemId; note = $"coupon_id={couponId}" |})
            return ()
        }

    member _.MarkBatchItemFailed(itemId: int64, note: string) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql =
                """
UPDATE pending_add_batch_item
SET status = 'failed', failure_note = @note
WHERE id = @id;
"""
            let! _ = conn.ExecuteAsync(sql, {| id = itemId; note = note |})
            return ()
        }

    member _.GetBatchById(batchId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "SELECT * FROM pending_add_batch WHERE id = @id;"
            let! row = conn.QuerySingleOrDefaultAsync<PendingAddBatch>(sql, {| id = batchId |})
            if obj.ReferenceEquals(row, null) then
                return None
            else
                return Some row
        }

    member _.GetBatchItems(batchId: int64) =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "SELECT * FROM pending_add_batch_item WHERE batch_id = @id ORDER BY seq;"
            let! rows = conn.QueryAsync<PendingAddBatchItem>(sql, {| id = batchId |})
            return rows |> Seq.toArray
        }

    /// Snapshot of all 'open' batches (incomplete at the time of bot startup).
    /// Used by BatchRecoveryService to re-OCR pending items and re-arm finalize.
    member _.GetOpenBatchesForRecovery() =
        task {
            use! conn = openConn()
            //language=postgresql
            let sql = "SELECT * FROM pending_add_batch WHERE status = 'open' ORDER BY id;"
            let! rows = conn.QueryAsync<PendingAddBatch>(sql)
            return rows |> Seq.toArray
        }
