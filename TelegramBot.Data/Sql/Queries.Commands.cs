using TelegramBot.Core.Constants;

namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class Commands
    {
        internal const string GetActiveFilePaths = @"
            SELECT DISTINCT FilePath
            FROM Commands
            WHERE Status IN ('pending', 'processing')
              AND FilePath = ANY(@FilePaths);";

        internal const string GetUserReadyDataFilePaths = @"
            SELECT DISTINCT c.FilePath
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.CommandText = 'DATA'
              AND c.Status = 'Done'
              AND c.ExportFolder IS NOT NULL
              AND s.UserId = @UserId
              AND s.Status != 'Deleted'
              AND c.FilePath = ANY(@FilePaths);";

        internal const string GetActiveConflicts = @"
            SELECT c.CommandText AS Command, c.FilePath, c.CommandId, c.SessionId, c.Status, c.CreatedAt
            FROM Commands c
            JOIN unnest(@CommandTexts::text[], @FilePaths::text[]) AS requested(CommandText, FilePath)
              ON c.CommandText = requested.CommandText AND c.FilePath = requested.FilePath
            WHERE c.Status IN ('pending', 'processing')
              AND c.SessionId != @SessionId;";

        // Общий Partition у CLASH: Navisworks запускается один на всю очередь, а не один на проект.
        internal const string InsertBatch = @"
            INSERT INTO Commands (SessionId, CommandText, FilePath, RootPath, ExecutionOrder, Priority, ModelPaths, Partition)
            SELECT @SessionId,
                   data.CommandText,
                   data.FilePath,
                   @RootPath,
                   data.ExecutionOrder,
                   data.Priority,
                   data.ModelPaths,
                   CASE WHEN data.CommandText = 'CLASH' THEN 'command:CLASH'
                        ELSE 'file:' || md5(lower(COALESCE(NULLIF(data.FilePath, ''), data.CommandText)))
                   END
            FROM unnest(
                @CommandTexts::text[],
                @FilePaths::text[],
                @Orders::int[],
                @Priorities::int[],
                @ModelPaths::text[]
            ) AS data(CommandText, FilePath, ExecutionOrder, Priority, ModelPaths)
            ON CONFLICT (CommandText, FilePath) WHERE Status IN ('pending', 'processing') DO NOTHING
            RETURNING CommandText, FilePath";

        // Выгрузка уже была в этом задании — та же строка возвращается в очередь (idx_commands_unique).
        internal const string RequeueNwc = @"
            INSERT INTO Commands (SessionId, CommandText, FilePath, RootPath, ExecutionOrder, Priority, Partition)
            SELECT clash.SessionId, 'NWC', data.FilePath, clash.RootPath, clash.ExecutionOrder, @Priority,
                   'file:' || md5(lower(data.FilePath))
            FROM Commands clash
            CROSS JOIN unnest(@FilePaths::text[]) AS data(FilePath)
            WHERE clash.CommandId = @CommandId
              AND NOT EXISTS (
                SELECT 1
                FROM Commands active
                WHERE active.CommandText = 'NWC'
                  AND active.FilePath = data.FilePath
                  AND active.Status IN ('pending', 'processing')
            )
            ON CONFLICT (SessionId, CommandText, FilePath) DO UPDATE
            SET Status = 'pending',
                RetryCount = 0,
                NextRetryAt = NULL,
                ErrorMessage = NULL,
                StartedAt = NULL,
                CompletedAt = NULL,
                Lease = NULL,
                ProcessId = NULL,
                ExportFolder = NULL,
                IsUpToDate = FALSE;";

        internal const string GetBySession = @"
            SELECT c.CommandText AS Command, c.FilePath AS FileName, c.Status, c.CommandId, c.ErrorMessage, c.RootPath, c.IsUpToDate
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.SessionId = @SessionId
              AND s.UserId = @UserId
              AND c.Status != 'Deleted'
            ORDER BY c.ExecutionOrder, c.CommandId;";

        internal const string GetByIdForOwner = @"
            SELECT c.CommandText AS Command, c.FilePath AS FileName, c.Status, c.CommandId, c.ErrorMessage, c.RootPath, c.IsUpToDate
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.CommandId = @CommandId
              AND (@SessionId::integer IS NULL OR c.SessionId = @SessionId)
              AND s.UserId = @UserId
              AND c.Status != 'Deleted';";

        internal const string CountActive = @"
            SELECT COUNT(*)
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.SessionId = @SessionId
              AND c.Status != 'Deleted';";

        internal const string SoftDelete = @"
            UPDATE Commands c
            SET Status = 'Deleted'
            FROM Sessions s
            WHERE c.CommandId = @CommandId
              AND s.SessionId = c.SessionId
              AND s.UserId = @UserId
              AND c.Status NOT IN ('Deleted', 'processing');";

        internal const string SoftDeleteBySession = @"
            UPDATE Commands SET Status = 'Deleted'
            WHERE SessionId = @SessionId
              AND Status NOT IN ('Deleted', 'processing');";

        internal const string SoftDeleteBySessionAndType = @"
            UPDATE Commands c
            SET Status = 'Deleted'
            FROM Sessions s
            WHERE c.SessionId = @SessionId
              AND s.SessionId = c.SessionId
              AND s.UserId = @UserId
              AND c.CommandText = @CommandType
              AND c.Status NOT IN ('Deleted', 'processing');";

        internal const string SoftDeleteLegacyCancelled =
            "UPDATE Commands SET Status = 'Deleted' WHERE Status = 'Cancelled';";

        internal const string GetSessionIdByCommandId = @"
            SELECT c.SessionId
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.CommandId = @CommandId
              AND s.UserId = @UserId
              AND c.Status != 'Deleted'
              AND s.Status != 'Deleted'
            LIMIT 1;";

        internal const string GetRerunSnapshotsByIds = @"
            SELECT c.CommandId AS SourceCommandId, c.CommandText, c.FilePath, c.RootPath, c.Priority, c.ModelPaths, s.ProjectName
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.CommandId = ANY(@CommandIds)
              AND (@SessionId::integer IS NULL OR c.SessionId = @SessionId)
              AND (@CommandText::text IS NULL OR c.CommandText = @CommandText)
              AND c.Status IN ('Done', 'Failed')
              AND c.FilePath IS NOT NULL
              AND c.RootPath IS NOT NULL
              AND s.UserId = @UserId
              AND s.Status != 'Deleted'
            ORDER BY c.ExecutionOrder, c.CommandId;";

        internal const string GetRerunSnapshotsBySession = @"
            SELECT c.CommandId AS SourceCommandId, c.CommandText, c.FilePath, c.RootPath, c.Priority, c.ModelPaths, s.ProjectName
            FROM Commands c
            JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.SessionId = @SessionId
              AND (@CommandText::text IS NULL OR c.CommandText = @CommandText)
              AND c.Status IN ('Done', 'Failed')
              AND c.FilePath IS NOT NULL
              AND c.RootPath IS NOT NULL
              AND s.UserId = @UserId
              AND s.Status != 'Deleted'
            ORDER BY c.ExecutionOrder, c.CommandId;";

        internal const string UpdateStatus = @"
            UPDATE Commands
            SET Status = @Status,
                CompletedAt = CASE
                    WHEN @Status IN ('Done', 'Failed') THEN NOW()
                    ELSE CompletedAt
                END,
                ProcessId = @ProcessId,
                ErrorMessage = @ErrorMessage,
                ExportFolder = @ExportFolder,
                IsUpToDate = @IsUpToDate,
                OutputFiles = @OutputFiles,
                SummaryMessage = @SummaryMessage,
                Lease = NULL,
                NextRetryAt = NULL
            WHERE CommandId = @CommandId
              AND Status = 'processing'
              AND Lease = @ClaimedLease;";

        internal const string MarkProcessStartedAndNotifyOnce = @"
            WITH command_updated AS (
                UPDATE Commands
                SET ProcessId = @ProcessId
                WHERE CommandId = @CommandId
                  AND Status = 'processing'
                  AND Lease = @ClaimedLease
                RETURNING SessionId
            ),
            session_marked AS (
                UPDATE Sessions s
                SET StartNotified = TRUE,
                    UpdatedAt = NOW()
                FROM command_updated cu
                WHERE s.SessionId = cu.SessionId
                  AND s.StartNotified = FALSE
                  AND s.Status != 'Deleted'
                RETURNING s.SessionId, s.CorrelationId
            ),
            notified AS (
                INSERT INTO NotificationOutbox (EventType, SessionId, CorrelationId)
                SELECT 'session_started', SessionId, CorrelationId
                FROM session_marked
                ON CONFLICT DO NOTHING
                RETURNING OutboxId
            )
            SELECT EXISTS (SELECT 1 FROM command_updated);";

        // CLASH ждёт все активные выгрузки NWC своего проекта, в том числе из чужих заданий.
        internal static readonly string ClaimAndReturn = $@"
            WITH candidates AS (
                SELECT c.CommandId, c.SessionId, c.CommandText, c.FilePath, c.RootPath, c.ExecutionOrder,
                       s.UserId, s.Username, s.CorrelationId,
                       c.Partition,
                       c.Priority, c.RetryCount, c.CreatedAt
                FROM Commands c
                JOIN Sessions s ON s.SessionId = c.SessionId
                WHERE c.Status = 'pending'
                  AND s.Status != 'Deleted'
                  AND (c.NextRetryAt IS NULL OR c.NextRetryAt <= NOW())
                  AND c.Partition IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM Commands running
                      WHERE running.Status = 'processing'
                        AND running.Partition = c.Partition
                  )
                  AND (c.CommandText <> 'CLASH' OR NOT EXISTS (
                      SELECT 1
                      FROM Commands nwc
                      WHERE nwc.CommandText = 'NWC'
                        AND nwc.Status IN ('pending', 'processing')
                        AND starts_with(lower(nwc.FilePath), lower(c.FilePath || '\'))
                  ))
            ),
            one_per_partition AS (
                SELECT DISTINCT ON (Partition)
                       CommandId, SessionId, CommandText, FilePath, RootPath, ExecutionOrder,
                       UserId, Username, CorrelationId, Partition,
                       Priority, RetryCount, CreatedAt
                FROM candidates
                ORDER BY Partition, Priority ASC, CreatedAt ASC, CommandId ASC
            ),
            selected AS (
                SELECT p.CommandId, p.SessionId, p.CommandText, p.FilePath, p.RootPath, p.ExecutionOrder,
                       p.UserId, p.Username, p.CorrelationId, p.Partition,
                       p.Priority, p.RetryCount
                FROM one_per_partition p
                JOIN Commands lockc ON lockc.CommandId = p.CommandId
                WHERE lockc.Status = 'pending'
                  AND pg_try_advisory_xact_lock({AdvisoryLockIds.PartitionClaim}, hashtext(p.Partition))
                ORDER BY p.Priority ASC, p.CreatedAt ASC, p.CommandId ASC
                LIMIT @Limit
                FOR UPDATE OF lockc SKIP LOCKED
            )
            UPDATE Commands c
            SET Status = 'processing',
                Lease = @LeaseExpiry,
                ProcessId = NULL,
                StartedAt = NOW()
            FROM selected
            WHERE c.CommandId = selected.CommandId
              AND c.Status = 'pending'
            RETURNING selected.CommandId, selected.SessionId, selected.CommandText,
                      selected.FilePath, selected.RootPath, selected.ExecutionOrder, selected.UserId,
                      selected.Username, selected.CorrelationId,
                      selected.Partition,
                      selected.Priority, selected.RetryCount, c.Lease, c.ModelPaths, c.CreatedAt,
                      EXISTS (
                          SELECT 1
                          FROM Commands nwc
                          WHERE nwc.SessionId = c.SessionId
                            AND nwc.CommandText = 'NWC'
                            AND nwc.Status = 'Failed'
                      ) AS HasFailedNwc;";

        internal const string ReturnToPending = @"
            UPDATE Commands
            SET Status = 'pending',
                Lease = NULL,
                ProcessId = NULL,
                StartedAt = NULL,
                RetryCount = CASE WHEN @IncrementRetry THEN COALESCE(RetryCount, 0) + 1 ELSE RetryCount END,
                NextRetryAt = @NextRetryAt,
                ErrorMessage = @ErrorMessage
            WHERE CommandId = @CommandId
              AND Status = 'processing'
              AND Lease = @ClaimedLease
              AND (@ExpectedProcessId IS NULL OR ProcessId = @ExpectedProcessId)
              AND (@MaxRetries IS NULL OR RetryCount < @MaxRetries)
            RETURNING RetryCount;";

        internal const string TryAdvisoryLock = "SELECT pg_try_advisory_lock(@LockId);";

        internal const string ReleaseAdvisoryLock = "SELECT pg_advisory_unlock(@LockId);";

        internal const string ReleaseExpiredLeases = @"
            UPDATE Commands
            SET Status = CASE
                    -- Poison-command guard: при превышении MaxRetries считаем команду перманентно
                    -- невыполнимой (Worker падает, не записав статус) — фиксируем Failed, иначе цикл
                    -- «claim → crash → lease expiry → pending» длится бесконечно, а MaxRetries из обычного
                    -- retry-пути (ScheduleRetry) этого сценария не покрывает.
                    WHEN RetryCount + 1 >= @MaxRetries THEN 'Failed'
                    ELSE 'pending'
                END,
                RetryCount = RetryCount + 1,
                Lease = NULL,
                ProcessId = NULL,
                StartedAt = NULL,
                CompletedAt = CASE WHEN RetryCount + 1 >= @MaxRetries THEN NOW() ELSE CompletedAt END,
                ErrorMessage = 'Lease expired: worker crash or timeout'
            WHERE Status = 'processing'
              AND SessionId = @SessionId
              AND Lease IS NOT NULL
              AND Lease < @CurrentTimeSec;";

        internal const string GetExpiredLeaseSessions = @"
            SELECT DISTINCT c.SessionId, s.CorrelationId
            FROM Commands c JOIN Sessions s ON s.SessionId = c.SessionId
            WHERE c.Status = 'processing' AND c.Lease < @CurrentTimeSec
            ORDER BY c.SessionId;";

        // Worker в каждом cleanup-тике отпускает lease команд, чей BIM-процесс уже мёртв (жёсткий /end
        // или crash), не дожидаясь истечения 185-минутной аварийной аренды.
        internal const string GetProcessingLeases = @"
            SELECT CommandId, Lease, ProcessId
            FROM Commands
            WHERE Status = 'processing'
              AND ProcessId IS NOT NULL;";

        // Transaction-scoped lock namespace for one terminal transition and its session completion
        // notification.  It serializes completions in a session before the active-command count is read.
        internal static readonly string AcquireSessionCompletionLock =
            $"SELECT pg_advisory_xact_lock({AdvisoryLockIds.SessionCompletion}, @SessionId);";

        // Все не-Deleted строки сессии. Warning плагина — Status=Done и непустой ErrorMessage (см. SessionCompletionSummary.Warned).
        internal const string GetCommandsForCompletion = @"
            SELECT FilePath, RootPath, CommandText, Status, ErrorMessage, ExportFolder, IsUpToDate,
                   ModelPaths, OutputFiles, SummaryMessage
            FROM Commands
            WHERE SessionId = @SessionId
              AND Status != 'Deleted'
            ORDER BY ExecutionOrder, CommandId";

    }
}
