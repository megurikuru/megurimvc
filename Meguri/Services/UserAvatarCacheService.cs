using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meguri.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Meguri.Services {
    public class UserAvatarCacheService : IUserAvatarCacheService {
        private const int LockStripes = 64;
        private static readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes)
            .Select(_ => new SemaphoreSlim(1, 1))
            .ToArray();
        private static long _cacheVersion;

        private readonly ApplicationDbContext _context;
        private readonly IMemoryCache _cache;

        public UserAvatarCacheService(ApplicationDbContext context, IMemoryCache cache) {
            _context = context;
            _cache = cache;
        }

        private static string GetCacheKey(string userId) => $"UserAvatar:{userId}";

        private static SemaphoreSlim GetLock(string userId) {
            var index = (uint)StringComparer.Ordinal.GetHashCode(userId) % LockStripes;
            return _locks[index];
        }

        public async Task<long?> GetAvatarImageIdAsync(string userId) {
            if (string.IsNullOrEmpty(userId)) {
                return null;
            }

            var key = GetCacheKey(userId);
            if (_cache.TryGetValue(key, out long? cachedAvatarId)) {
                return cachedAvatarId;
            }

            var stripeLock = GetLock(userId);
            await stripeLock.WaitAsync();
            try {
                if (_cache.TryGetValue(key, out cachedAvatarId)) {
                    return cachedAvatarId;
                }

                var versionBeforeQuery = Interlocked.Read(ref _cacheVersion);

                var avatarId = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => u.ActiveAvatarImageId)
                    .FirstOrDefaultAsync();

                if (Interlocked.Read(ref _cacheVersion) == versionBeforeQuery) {
                    _cache.Set(key, avatarId, new MemoryCacheEntryOptions {
                        SlidingExpiration = TimeSpan.FromMinutes(10),
                        AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30)
                    });
                }

                return avatarId;
            } finally {
                stripeLock.Release();
            }
        }

        public void Invalidate(string userId) {
            if (!string.IsNullOrEmpty(userId)) {
                Interlocked.Increment(ref _cacheVersion);
                _cache.Remove(GetCacheKey(userId));
            }
        }
    }
}
