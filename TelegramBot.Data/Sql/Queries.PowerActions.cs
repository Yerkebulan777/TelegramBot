namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class PowerActions
    {
        // Активное действие моложе срока действия не дублируется; отмена ставится всегда.
        internal const string Insert = @"
            INSERT INTO PowerActions (Kind, ScheduleId, UserId)
            SELECT @Kind::TEXT, @ScheduleId::BIGINT, @UserId::BIGINT
            WHERE @Kind::TEXT = @AbortKind::TEXT OR NOT EXISTS (
                SELECT 1 FROM PowerActions
                WHERE Status IN ('pending', 'processing')
                  AND CreatedAt > NOW() - (@MaxAgeSeconds * INTERVAL '1 second'))
            RETURNING ActionId;";

        // Отмена — вперёд: её нужно выполнить, пока идёт countdown.
        internal const string ClaimPending = @"
            WITH candidates AS (
                SELECT ActionId
                FROM PowerActions
                WHERE Status = 'pending'
                  AND CreatedAt > NOW() - (@MaxAgeSeconds * INTERVAL '1 second')
                ORDER BY (Kind = 'Abort') DESC, ActionId
                LIMIT 1
                FOR UPDATE SKIP LOCKED
            ),
            claimed AS (
                UPDATE PowerActions p
                SET Status = 'processing', StartedAt = NOW()
                FROM candidates c
                WHERE p.ActionId = c.ActionId
                RETURNING p.ActionId, p.Kind, p.ScheduleId, p.UserId, p.CreatedAt
            )
            SELECT * FROM claimed;";

        internal const string MarkDone = @"
            UPDATE PowerActions
            SET Status = 'Done', FinishedAt = NOW(), Message = @Message
            WHERE ActionId = @ActionId AND Status = 'processing';";

        internal const string MarkFailed = @"
            UPDATE PowerActions
            SET Status = 'Failed', FinishedAt = NOW(), Message = @Message
            WHERE ActionId = @ActionId AND Status = 'processing';";

        // Не выполнено и не завершено за срок действия: Worker молчит.
        internal const string ExpireStale = @"
            UPDATE PowerActions
            SET Status = 'Failed', FinishedAt = NOW(),
                Message = CASE WHEN Status = 'pending' THEN @PendingMessage ELSE @ProcessingMessage END
            WHERE Status IN ('pending', 'processing')
              AND CreatedAt <= NOW() - (@MaxAgeSeconds * INTERVAL '1 second');";

        internal const string GetUnreported = @"
            SELECT ActionId, Kind, Status, ScheduleId, UserId, Message, CreatedAt, FinishedAt
            FROM PowerActions
            WHERE Status IN ('Done', 'Failed') AND ReportedAt IS NULL
            ORDER BY ActionId
            LIMIT 10;";

        internal const string MarkReported = @"
            UPDATE PowerActions
            SET ReportedAt = NOW()
            WHERE ActionId = @ActionId AND ReportedAt IS NULL;";

        // Перезагрузка или выключение, которые Worker ещё выполняет или чей countdown идёт.
        internal const string GetAbortable = @"
            SELECT ActionId, Kind, Status, ScheduleId, UserId, Message, CreatedAt, FinishedAt
            FROM PowerActions
            WHERE Kind IN ('Reboot', 'Shutdown')
              AND (Status = 'processing'
                   OR (Status = 'Done' AND FinishedAt > NOW() - (@WindowSeconds * INTERVAL '1 second')))
            ORDER BY ActionId DESC
            LIMIT 1;";
    }
}
