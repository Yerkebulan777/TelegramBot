namespace TelegramBot.Data;

internal static partial class SqlQueries
{
    internal static class Schedules
    {
        internal const string Insert = @"
            INSERT INTO Schedules (Kind, ActionKind, DaysOfWeek, LocalDueTime, NextDueAt, CreatedByUserId)
            VALUES (@Kind, @ActionKind, @DaysOfWeek, @LocalDueTime, @NextDueAt, @CreatedByUserId)
            RETURNING ScheduleId;";

        // Физическое удаление — исключение из ADR-004: расписание — конфигурация, а не история (ADR-018).
        internal const string Delete = @"
            DELETE FROM Schedules WHERE ScheduleId = @ScheduleId;";

        internal const string List = @"
            SELECT ScheduleId, Kind, ActionKind, DaysOfWeek, LocalDueTime, NextDueAt, LastFiredAt, PostponeCount, CreatedByUserId, CreatedAt
            FROM Schedules
            ORDER BY NextDueAt, ScheduleId;";

        // Блокирует взятые строки: другая реплика Server не увидит их до commit.
        internal const string ClaimDue = @"
            SELECT ScheduleId, Kind, ActionKind, DaysOfWeek, LocalDueTime, NextDueAt, LastFiredAt, PostponeCount, CreatedByUserId, CreatedAt
            FROM Schedules
            WHERE NextDueAt <= NOW()
            ORDER BY NextDueAt, ScheduleId
            LIMIT 20
            FOR UPDATE SKIP LOCKED;";

        // Перенос из-за работающих за компьютером: попытка повторится через PostponeInterval.
        internal const string Postpone = @"
            UPDATE Schedules
            SET PostponeCount = PostponeCount + 1, NextDueAt = @NextDueAt
            WHERE ScheduleId = @ScheduleId;";

        internal const string Advance = @"
            UPDATE Schedules
            SET LastFiredAt = NextDueAt, NextDueAt = @NextDueAt, PostponeCount = 0
            WHERE ScheduleId = @ScheduleId;";
    }
}
