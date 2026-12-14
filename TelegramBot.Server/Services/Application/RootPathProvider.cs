using TelegramBot.Data;
using TelegramBot.Core.Models;

namespace TelegramBot.Server.Services.Application;

/// <summary>Владеет текущим корневым UNC-путём Server и сериализует его загрузку и смену.</summary>
public sealed class RootPathProvider(
    RootPathDataService rootPathDataService,
    ILogger<RootPathProvider> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _rootPath = string.Empty;

    public async Task<string> GetRootPathAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                _rootPath = await rootPathDataService.GetRootPathAsync(cancellationToken) ?? string.Empty;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load runtime root path");
            }

            return _rootPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> CanConfigureRootPathAsync(long userId, CancellationToken cancellationToken = default)
    {
        try
        {
            var administratorUserId = await GetRootPathAdministratorUserIdAsync(cancellationToken);
            return administratorUserId == userId;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Root path administrator unavailable; refusing configuration");
            return false;
        }
    }

    /// <summary>Строже CanConfigure: пока администратор не назначен, ответ — нет.</summary>
    public async Task<bool> IsAdministratorAsync(long userId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetRootPathAdministratorUserIdAsync(cancellationToken) == userId;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Root path administrator unavailable; refusing admin action");
            return false;
        }
    }

    /// <summary>Первый написавший боту занимает место администратора, пока оно свободно.</summary>
    public Task<bool> TryClaimAdministrationAsync(long userId, CancellationToken cancellationToken = default)
    {
        return rootPathDataService.TryClaimAdministrationAsync(userId, cancellationToken);
    }

    public async Task<RootPathUpdateResult> SetRootPathAsync(string rootPath, long updatedByUserId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var result = await rootPathDataService.SetRootPathAsync(rootPath, updatedByUserId, cancellationToken);
            if (result != RootPathUpdateResult.Updated)
            {
                return result;
            }

            _rootPath = rootPath;
            logger.LogInformation("Runtime root path changed: user={UserId}", updatedByUserId);
            return RootPathUpdateResult.Updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PendingRootPathChange?> GetPendingRootPathChangeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await rootPathDataService.GetPendingRootPathChangeAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load pending runtime root path change");
            return null;
        }
    }

    public async Task<PendingRootPathChangeDecisionResult> DecidePendingRootPathChangeAsync(
        Guid changeId,
        long userId,
        string? verifiedRootPath,
        string? expectedUncPath,
        bool apply,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var result = await rootPathDataService.DecidePendingRootPathChangeAsync(
                changeId, userId, verifiedRootPath, expectedUncPath, apply, cancellationToken);
            if (result == PendingRootPathChangeDecisionResult.Applied)
            {
                _rootPath = verifiedRootPath!;
                logger.LogInformation("Pending runtime root path applied: user={UserId}, request={RequestId}", userId, changeId);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<long?> GetRootPathAdministratorUserIdAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Без кеша: отзыв администратора в БД/конфиге виден без перезапуска.
            return await rootPathDataService.GetRootPathAdministratorUserIdAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
