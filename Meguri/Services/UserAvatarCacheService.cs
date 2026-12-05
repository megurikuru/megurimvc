using System;
using System.Linq;
using System.Threading.Tasks;
using Meguri.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Meguri.Services {
    public class UserAvatarCacheService : IUserAvatarCacheService {
        private readonly ApplicationDbContext _context;
        private readonly IMemoryCache _cache;

        public UserAvatarCacheService(ApplicationDbContext context, IMemoryCache cache) {
            _context = context;
            _cache = cache;
        }

        private static string GetCacheKey(string userId) => $"UserAvatar:{userId}";

        public async Task<long?> GetAvatarImageIdAsync(string userId) {
            if (string.IsNullOrEmpty(userId)) {
                return null;
            }

            var key = GetCacheKey(userId);
            if (_cache.TryGetValue(key, out long? cachedAvatarId)) {
                return cachedAvatarId;
            }

            var avatarId = await _context.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => u.ActiveAvatarImageId)
                .FirstOrDefaultAsync();

            _cache.Set(key, avatarId, new MemoryCacheEntryOptions {
                SlidingExpiration = TimeSpan.FromMinutes(10),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30)
            });

            return avatarId;
        }

        public void Invalidate(string userId) {
            if (!string.IsNullOrEmpty(userId)) {
                _cache.Remove(GetCacheKey(userId));
            }
        }
    }
}
