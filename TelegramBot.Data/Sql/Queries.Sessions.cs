using TelegramBot.Core.Constants;

namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class Sessions
    {
        internal const string Insert = @"
            INSERT INTO Sessions (UserId, Username, CorrelationId, ProjectName, FilesAmount)
            VALUES (@UserId, @Username, @CorrelationId, @ProjectName, @FilesAmount)
            RETURNING SessionId;";

        internal static readonly string AcquireUserQueueLock =
            $"SELECT pg_advisory_xact_lock({AdvisoryLockIds.UserQueue}, hashtext(CAST(@UserId AS text)));";

        internal const string UpdateFilesAmount = @"
            UPDATE Sessions SET FilesAmount = @FilesAmount WHERE SessionId = @SessionId;";

        internal const string GetListFiltered = @"
            WITH session_stats AS (
                SELECT
                    s.SessionId,
                    COUNT(c.CommandId) FILTER (WHERE c.Status = 'Done') AS DoneCount,
                    COUNT(c.CommandId) FILTER (WHERE c.Status = 'Failed') AS FailedCount,
                    COUNT(c.CommandId) FILTER (WHERE c.Status IN ('pending', 'processing')) AS ActiveCount
                FROM Sessions s
                LEFT JOIN Commands c ON c.SessionId = s.SessionId AND c.Status != 'Deleted'
                WHERE s.Status != 'Deleted'
                  AND s.UserId = @UserId
                GROUP BY s.SessionId
            )
            SELECT
                s.SessionId,
                s.Username,
                s.ProjectName,
                s.CreatedAt AS Date,
                COALESCE(stats.DoneCount, 0) + COALESCE(stats.FailedCount, 0) + COALESCE(stats.ActiveCount, 0) AS TotalCommands,
                COALESCE(stats.DoneCount, 0) AS DoneCommands,
                COALESCE(stats.FailedCount, 0) AS FailedCommands
            FROM Sessions s
            LEFT JOIN session_stats stats ON stats.SessionId = s.SessionId
            WHERE s.Status != 'Deleted'
              AND s.UserId = @UserId
              AND (@Filter = 'ALL'
                   OR (@Filter = 'ACTIVE' AND COALESCE(stats.ActiveCount, 0) > 0)
                   OR (@Filter = 'DONE' AND COALESCE(stats.ActiveCount, 0) = 0 AND COALESCE(stats.FailedCount, 0) = 0 AND COALESCE(stats.DoneCount, 0) > 0)
                   OR (@Filter = 'FAILED' AND COALESCE(stats.FailedCount, 0) > 0))
            ORDER BY s.CreatedAt DESC;";

        // Удалённые задания тоже считаются: иначе удаление в /status возвращает лимит.
        internal const string CountQueuedFilesByUserSince = @"
            SELECT COALESCE(SUM(FilesAmount), 0)::int
            FROM Sessions
            WHERE UserId = @UserId
              AND CreatedAt >= @SinceUtc;";

        internal const string GetStatus = @"
            SELECT s.ProjectName, s.CreatedAt
            FROM Sessions s
            WHERE s.SessionId = @SessionId
              AND s.UserId = @UserId
              AND s.Status != 'Deleted';";

        internal const string GetCompletionSummary = @"
            SELECT
                s.UserId,
                s.Username,
                s.ProjectName,
                COUNT(CASE WHEN c.Status != 'Deleted' THEN 1 END)::int AS TotalFiles,
                COUNT(CASE WHEN c.Status = 'Done' THEN 1 END)::int AS DoneFiles,
                COUNT(CASE WHEN c.Status = 'Failed' THEN 1 END)::int AS FailedFiles,
                EXTRACT(EPOCH FROM (MAX(c.CompletedAt) - MIN(c.StartedAt)))::int AS DurationSeconds
            FROM Sessions s
            LEFT JOIN Commands c ON c.SessionId = s.SessionId AND c.Status != 'Deleted'
            WHERE s.SessionId = @SessionId
            GROUP BY s.SessionId;";

        internal const string SoftDelete = @"
            UPDATE Sessions SET Status = 'Deleted'
            WHERE SessionId = @SessionId
              AND UserId = @UserId
              AND Status != 'Deleted'
              AND NOT EXISTS (
                  SELECT 1 FROM Commands c
                  WHERE c.SessionId = @SessionId
                    AND c.Status = 'processing'
              );";

        // @UserId IS NULL — все пользователи. Незавершённые задания (в них есть pending/processing)
        // и задания с недоставленным session_completed не трогает: итоговый отчёт должен видеть все файлы.
        internal const string SoftDeleteExcessCommands = @"
            WITH ranked AS (
                SELECT
                    c.CommandId,
                    c.SessionId,
                    ROW_NUMBER() OVER (
                        PARTITION BY s.UserId
                        ORDER BY c.CreatedAt DESC, c.CommandId DESC
                    ) AS rn
                FROM Commands c
                JOIN Sessions s ON s.SessionId = c.SessionId
                WHERE c.Status != 'Deleted'
                  AND s.Status != 'Deleted'
                  AND (@UserId IS NULL OR s.UserId = @UserId)
            )
            UPDATE Commands c
            SET Status = 'Deleted'
            FROM ranked r
            WHERE c.CommandId = r.CommandId
              AND r.rn > @KeepCount
              AND c.Status NOT IN ('Deleted', 'pending', 'processing')
              AND NOT EXISTS (
                  SELECT 1
                  FROM Commands active
                  WHERE active.SessionId = r.SessionId
                    AND active.Status IN ('pending', 'processing')
              )
              AND NOT EXISTS (
                  SELECT 1
                  FROM NotificationOutbox n
                  WHERE n.SessionId = r.SessionId
                    AND n.EventType = 'session_completed'
                    AND n.Status != 'sent'
              )
            RETURNING c.SessionId;";

        internal const string SoftDeleteSessionsWithoutCommands = @"
            WITH deleted_sessions AS (
                UPDATE Sessions s
                SET Status = 'Deleted',
                    UpdatedAt = NOW()
                WHERE s.SessionId = ANY(@SessionIds)
                  AND s.Status != 'Deleted'
                  AND NOT EXISTS (
                      SELECT 1
                      FROM Commands c
                      WHERE c.SessionId = s.SessionId
                        AND c.Status != 'Deleted'
                  )
                RETURNING s.SessionId
            ),
            due_messages AS (
                UPDATE TrackedMessages t
                SET DeleteAfter = LEAST(t.DeleteAfter, NOW()),
                    NextDeleteAttemptAt = NOW()
                FROM deleted_sessions ds
                WHERE t.SessionId = ds.SessionId
                RETURNING t.MessageId
            )
            SELECT COUNT(*)::int FROM deleted_sessions;";

        internal const string SoftDeleteInactiveOlderThan = @"
            WITH deleted_sessions AS (
                UPDATE Sessions s
                SET Status = 'Deleted',
                    UpdatedAt = NOW()
                WHERE s.Status != 'Deleted'
                  AND s.CreatedAt < @CutoffUtc
                  AND NOT EXISTS (
                      SELECT 1 FROM NotificationOutbox n WHERE n.SessionId = s.SessionId
                        AND n.EventType = 'session_completed' AND n.Status IN ('pending', 'processing')
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM Commands c
                      WHERE c.SessionId = s.SessionId
                        AND c.Status IN ('pending', 'processing')
                  )
                RETURNING s.SessionId
            ),
            deleted_commands AS (
                UPDATE Commands c
                SET Status = 'Deleted'
                FROM deleted_sessions ds
                WHERE c.SessionId = ds.SessionId
                  AND c.Status != 'Deleted'
                RETURNING c.CommandId
            ),
            due_messages AS (
                UPDATE TrackedMessages t
                SET DeleteAfter = LEAST(t.DeleteAfter, NOW()),
                    NextDeleteAttemptAt = NOW()
                FROM deleted_sessions ds
                WHERE t.SessionId = ds.SessionId
                RETURNING t.MessageId
            )
            SELECT COUNT(*)::int FROM deleted_sessions;";

        internal const string PurgeNotificationOutboxByDeletedSession = @"
            DELETE FROM NotificationOutbox
            WHERE SessionId IN (
                SELECT SessionId FROM Sessions WHERE Status = 'Deleted' AND CreatedAt < @CutoffUtc);";

        internal const string PurgeTrackedMessagesByDeletedSession = @"
            DELETE FROM TrackedMessages
            WHERE SessionId IN (
                SELECT SessionId FROM Sessions WHERE Status = 'Deleted' AND CreatedAt < @CutoffUtc);";

        internal const string PurgeCommandsByDeletedSession = @"
            DELETE FROM Commands
            WHERE SessionId IN (
                SELECT SessionId FROM Sessions WHERE Status = 'Deleted' AND CreatedAt < @CutoffUtc);";

        internal const string PurgeDeletedSessions = @"
            DELETE FROM Sessions
            WHERE Status = 'Deleted' AND CreatedAt < @CutoffUtc;";

        internal const string NotifyCompletionOnce = @"
            WITH marked AS (
                UPDATE Sessions
                SET CompletionNotified = TRUE,
                    UpdatedAt = NOW()
                WHERE SessionId = @SessionId
                  AND Status != 'Deleted'
                  AND EXISTS (SELECT 1 FROM Commands c WHERE c.SessionId = @SessionId AND c.Status IN ('Done', 'Failed'))
                  AND NOT EXISTS (SELECT 1 FROM Commands c WHERE c.SessionId = @SessionId AND c.Status IN ('pending', 'processing'))
                  AND NOT EXISTS (SELECT 1 FROM NotificationOutbox n WHERE n.SessionId = @SessionId AND n.EventType = 'session_completed')
                RETURNING SessionId
            ),
            outbox AS (
                INSERT INTO NotificationOutbox (EventType, SessionId, CorrelationId)
                SELECT 'session_completed', SessionId, @CorrelationId
                FROM marked
                ON CONFLICT DO NOTHING
                RETURNING OutboxId
            )
            SELECT COUNT(*)::int FROM outbox;";
    }
}
