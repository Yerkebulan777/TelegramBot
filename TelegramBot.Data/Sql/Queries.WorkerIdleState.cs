namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class WorkerIdleState
    {
        // Время — часы БД (NOW()), а не Worker и Server: они могут стоять на разных машинах.
        // NULL — Worker не смог определить ввод (не интерактивная сессия).
        internal const string Upsert = @"
            INSERT INTO WorkerIdleState (WorkerId, LastInputAtUtc)
            VALUES (1, CASE WHEN (@IdleSeconds)::DOUBLE PRECISION IS NULL THEN NULL
                           ELSE NOW() - ((@IdleSeconds)::DOUBLE PRECISION * INTERVAL '1 second') END)
            ON CONFLICT (WorkerId) DO UPDATE
            SET LastInputAtUtc = EXCLUDED.LastInputAtUtc, UpdatedAt = NOW();";

        // IsFresh: запись старше — Worker не работает. IdleSeconds: NULL, когда ввод не определён.
        internal const string Get = @"
            SELECT UpdatedAt > NOW() - (@MaxAgeSeconds * INTERVAL '1 second') AS IsFresh,
                   CASE WHEN LastInputAtUtc IS NULL THEN NULL
                        ELSE EXTRACT(EPOCH FROM NOW() - LastInputAtUtc)::DOUBLE PRECISION END AS IdleSeconds
            FROM WorkerIdleState
            WHERE WorkerId = 1;";
    }
}
