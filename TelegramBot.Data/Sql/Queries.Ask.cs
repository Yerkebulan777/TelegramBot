using TelegramBot.Core.Constants;

namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class Ask
    {
        internal const string CreateAskQuestionsTable = @"
            CREATE TABLE IF NOT EXISTS AskQuestions (
                QuestionId BIGSERIAL PRIMARY KEY,
                UserId BIGINT NOT NULL,
                FilePath TEXT NOT NULL,
                CreatedAt TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );";

        internal const string CreateAskQuestionIndexes = @"
            CREATE INDEX IF NOT EXISTS idx_ask_questions_user_created ON AskQuestions(UserId, CreatedAt DESC);";

        internal static readonly string AcquireAskLock =
            $"SELECT pg_advisory_xact_lock({AdvisoryLockIds.AskQuestion}, hashtext(CAST(@UserId AS text)));";

        internal const string InsertAskQuestion = @"
            INSERT INTO AskQuestions (UserId, FilePath)
            VALUES (@UserId, @FilePath)
            RETURNING QuestionId;";

        internal const string CountQuestionsByUserSince = @"
            SELECT COUNT(*)
            FROM AskQuestions
            WHERE UserId = @UserId
              AND CreatedAt >= @SinceUtc;";

        internal const string GetLatestDataExports = @"
            SELECT FilePath, ExportFolder, LastExportAt FROM (
                SELECT DISTINCT ON (c.FilePath) c.FilePath, c.ExportFolder, c.CompletedAt AS LastExportAt
                FROM Commands c
                JOIN Sessions s ON s.SessionId = c.SessionId
                WHERE c.CommandText = 'DATA'
                  AND c.Status = 'Done'
                  AND c.FilePath IS NOT NULL
                  AND c.ExportFolder IS NOT NULL
                  AND s.UserId = @UserId
                  AND s.Status != 'Deleted'
                ORDER BY c.FilePath, c.CompletedAt DESC
            ) latest
            ORDER BY LastExportAt DESC
            LIMIT @Limit;";
    }
}
