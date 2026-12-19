using Client.Extensions;
using Client.Models;
using EurekaDb.Context;
using EurekaDb.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Client.Services.Data_Service;

public class DataService(EurekaContext eurekaContext, IMemoryCache memoryCache) : IDataService
{
    private static readonly TimeSpan TodayCacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MidnightCacheGracePeriod = TimeSpan.FromMinutes(2);

    private sealed record CompletedDailyActivePlayersCache(
        DateOnly CachedThrough,
        IReadOnlyList<DailyActivePlayers> Days);
    public async Task<List<Player>> GetOnlinePlayers()
    {
        var threshold = DateTime.UtcNow.AddSeconds(-90);
        return await eurekaContext
            .Players
            .AsNoTracking()
            .Where(x => x.LastOnline >= threshold)
            .ToListAsync();
    }

    public async Task<int> GetRecentPlayerCount()
    {
        var date = DateOnly.FromDateTime(DateTime.Today.AddDays(-7));

        return await eurekaContext
            .PlayerSessions
            .Where(x => x.Date >= date)
            .Select(x => x.PlayerId)
            .Distinct()
            .CountAsync();
    }

    public Task<List<PlayerPlaytime>> GetDayTopPlayers(int limit)
    {
        return GetTopPlayers(limit, DateOnly.FromDateTime(DateTime.Today));
    }

    public Task<List<PlayerPlaytime>> GetWeekTopPlayers(int limit)
    {
        var weekStart = DateOnly.FromDateTime(DateTime.Today).StartOfWeek(DayOfWeek.Monday);

        return GetTopPlayers(limit, weekStart);
    }

    public Task<List<PlayerPlaytime>> GetMonthTopPlayers(int limit)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        return GetTopPlayers(limit, monthStart);
    }

    public Task<List<PlayerPlaytime>> GetMapTopPlayers(int limit, DateOnly currentMapStartDate)
    {
        return GetTopPlayers(limit, currentMapStartDate);
    }

    public async Task<IReadOnlyList<DailyActivePlayers>> GetDailyActivePlayers(DateOnly startDate)
    {
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        if (startDate > today) return [];

        var results = new List<DailyActivePlayers>();

        var yesterday = today.AddDays(-1);
        if (startDate <= yesterday)
        {
            var completedDays = await GetCompletedDailyActivePlayers(startDate, yesterday, now);
            results.AddRange(completedDays);
        }

        var todayCount = await GetTodayActivePlayerCount(today);
        results.Add(new DailyActivePlayers(today, todayCount));

        return results;
    }

    public async Task<PlayerQuery?> GetPlayerSessions(string playerName)
    {
        var player = await eurekaContext.Players
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Name == playerName);

        if (player is null) return null;

        var playerId = player.Id;

        var startDate = DateTime.Today.AddMonths(-1);
        var startDateOnly = DateOnly.FromDateTime(startDate);

        var sessions = await eurekaContext.PlayerSessions
            .AsNoTracking()
            .Where(x => x.PlayerId == playerId && x.Date >= startDateOnly)
            .Include(x => x.Player)
            .ToListAsync();

        var totalPlaytime = sessions.Sum(x => x.TimePlayedInSession ?? 0);

        var dates = sessions.Select(x => x.Date).ToHashSet();

        var today = DateOnly.FromDateTime(DateTime.Today);
        for (var date = startDateOnly; date < today; date = date.AddDays(1))
            if (!dates.Contains(date))
                sessions.Add(new PlayerSession
                {
                    Date = date,
                    TimePlayedInSession = 0
                });

        sessions = sessions.OrderBy(x => x.Date).ToList();

        return new PlayerQuery
        {
            PlayerSessions = sessions,
            TotalPlaytime = totalPlaytime
        };
    }

    public async Task UpdateLedger(MCStatus.Player[] playerData, int elapsedSeconds)
    {
        HashSet<DateOnly>? newSessionDates = null;

        foreach (var player in playerData)
        {
            var playerId = player.Uuid.ToString();
            await UpdatePlayers(player.Name, playerId, elapsedSeconds);
            var createdSessionDate = await UpdateSessions(playerId, elapsedSeconds);
            if (createdSessionDate is { } date)
            {
                newSessionDates ??= [];
                newSessionDates.Add(date);
            }
        }

        await eurekaContext.SaveChangesAsync();

        if (newSessionDates is not null)
        {
            foreach (var date in newSessionDates)
            {
                memoryCache.Remove(GetTodayCacheKey(date));
            }
        }
    }

    private async Task UpdatePlayers(string playerName, string playerId, int elapsedSeconds)
    {
        var player = await eurekaContext.Players
            .FirstOrDefaultAsync(x => x.Id == playerId);

        if (player is null)
        {
            await eurekaContext.AddAsync(new Player
            {
                Id = playerId,
                Name = playerName,
                LastOnline = DateTime.UtcNow,
                TotalPlayTime = elapsedSeconds
            });
        }
        else
        {
            player.LastOnline = DateTime.UtcNow;
            player.Name = playerName;
            player.TotalPlayTime = (player.TotalPlayTime ?? 0) + elapsedSeconds;
        }
    }

    private async Task<DateOnly?> UpdateSessions(string playerId, int elapsedSeconds)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var session = await eurekaContext
            .PlayerSessions
            .FirstOrDefaultAsync(x => x.PlayerId == playerId && x.Date == today);

        if (session is null)
        {
            await eurekaContext.PlayerSessions.AddAsync(new PlayerSession
            {
                PlayerId = playerId,
                Date = today,
                TimePlayedInSession = elapsedSeconds
            });

            return today;
        }

        session.TimePlayedInSession = (session.TimePlayedInSession ?? 0) + elapsedSeconds;
        return null;
    }

    private async Task<IReadOnlyList<DailyActivePlayers>> GetCompletedDailyActivePlayers(
        DateOnly startDate,
        DateOnly yesterday,
        DateTime now)
    {
        var cacheKey = GetCompletedCacheKey(startDate);
        var cacheableThrough = now.TimeOfDay >= MidnightCacheGracePeriod
            ? yesterday
            : yesterday.AddDays(-1);

        if (memoryCache.TryGetValue<CompletedDailyActivePlayersCache>(cacheKey, out var cached)
            && cached is not null)
        {
            if (cached.CachedThrough == yesterday)
            {
                return cached.Days;
            }

            if (cached.CachedThrough > yesterday)
            {
                return [..cached.Days.Where(d => d.Date <= yesterday)];
            }

            var missingDays = await QueryDailyActivePlayerCounts(cached.CachedThrough.AddDays(1), yesterday);
            var combined = new List<DailyActivePlayers>(cached.Days.Count + missingDays.Count);
            combined.AddRange(cached.Days);
            combined.AddRange(missingDays);

            if (cacheableThrough > cached.CachedThrough)
            {
                IReadOnlyList<DailyActivePlayers> daysToCache = cacheableThrough >= yesterday
                    ? combined
                    : [..combined.Where(d => d.Date <= cacheableThrough)];
                var cachedThrough = cacheableThrough >= yesterday ? yesterday : cacheableThrough;
                memoryCache.Set(cacheKey, new CompletedDailyActivePlayersCache(cachedThrough, daysToCache));
            }

            return combined;
        }

        var completedDays = await QueryDailyActivePlayerCounts(startDate, yesterday);
        if (startDate <= cacheableThrough)
        {
            IReadOnlyList<DailyActivePlayers> daysToCache = cacheableThrough >= yesterday
                ? completedDays
                : [..completedDays.Where(d => d.Date <= cacheableThrough)];
            var cachedThrough = cacheableThrough >= yesterday ? yesterday : cacheableThrough;
            memoryCache.Set(cacheKey, new CompletedDailyActivePlayersCache(cachedThrough, daysToCache));
        }

        return completedDays;
    }

    private async Task<int> GetTodayActivePlayerCount(DateOnly today)
    {
        var cacheKey = GetTodayCacheKey(today);
        if (memoryCache.TryGetValue(cacheKey, out int cachedCount))
        {
            return cachedCount;
        }

        var count = await eurekaContext.PlayerSessions
            .AsNoTracking()
            .CountAsync(x => x.Date == today);

        memoryCache.Set(cacheKey, count, TodayCacheDuration);
        return count;
    }

    private async Task<List<DailyActivePlayers>> QueryDailyActivePlayerCounts(DateOnly rangeStart, DateOnly rangeEnd)
    {
        var countsByDate = await eurekaContext.PlayerSessions
            .AsNoTracking()
            .Where(x => x.Date >= rangeStart && x.Date <= rangeEnd)
            .GroupBy(x => x.Date)
            .Select(g => new { Date = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Date, x => x.Count);

        var dayCount = rangeEnd.DayNumber - rangeStart.DayNumber + 1;
        var results = new List<DailyActivePlayers>(dayCount);
        for (var date = rangeStart; date <= rangeEnd; date = date.AddDays(1))
        {
            results.Add(new DailyActivePlayers(date, countsByDate.GetValueOrDefault(date)));
        }

        return results;
    }

    private static string GetCompletedCacheKey(DateOnly startDate) =>
        $"daily-active-players:completed:{startDate:yyyy-MM-dd}";

    private static string GetTodayCacheKey(DateOnly today) =>
        $"daily-active-players:today:{today:yyyy-MM-dd}";

    private async Task<List<PlayerPlaytime>> GetTopPlayers(int limit, DateOnly startDate)
    {
        var endDate = DateOnly.FromDateTime(DateTime.Today);

        return await eurekaContext.PlayerSessions
            .Where(x => x.Date >= startDate && x.Date <= endDate)
            .GroupBy(x => new { x.PlayerId, x.Player.Name })
            .Select(g => new PlayerPlaytime
            {
                PlayerId = g.Key.PlayerId,
                PlayerName = g.Key.Name,
                Playtime = g.Sum(x => x.TimePlayedInSession ?? 0)
            })
            .OrderByDescending(x => x.Playtime)
            .Take(limit)
            .ToListAsync();
    }
}