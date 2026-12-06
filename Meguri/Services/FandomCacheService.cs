using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Meguri.Services {
    public class FandomCacheService : IFandomCacheService {
        private const string CacheKey = "FandomTreeCache:v1";
        private static readonly SemaphoreSlim _snapshotLock = new(1, 1);
        private static long _cacheVersion;

        private readonly ApplicationDbContext _context;
        private readonly IMemoryCache _cache;

        private sealed class FandomTreeSnapshot {
            public required List<Fandom> All { get; init; }
            public required List<Fandom> Top { get; init; }
            public required Dictionary<int, Fandom> ById { get; init; }
            public required Dictionary<int, List<Fandom>> ChildrenByParent { get; init; }
        }

        public FandomCacheService(ApplicationDbContext context, IMemoryCache cache) {
            _context = context;
            _cache = cache;
        }

        private async Task<FandomTreeSnapshot> GetSnapshotAsync() {
            if (_cache.TryGetValue(CacheKey, out FandomTreeSnapshot? snapshot) && snapshot != null) {
                return snapshot;
            }

            await _snapshotLock.WaitAsync();
            try {
                if (_cache.TryGetValue(CacheKey, out snapshot) && snapshot != null) {
                    return snapshot;
                }

                var versionBeforeQuery = Interlocked.Read(ref _cacheVersion);

                var all = await _context.Fandoms
                    .AsNoTracking()
                    .OrderBy(f => f.Id)
                    .ToListAsync();

                var byId = all.ToDictionary(f => f.Id);
                var childrenByParent = all
                    .Where(f => f.ParentFandomId.HasValue)
                    .GroupBy(f => f.ParentFandomId!.Value)
                    .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Id).ToList());

                foreach (var f in all) {
                    f.ChildFandoms = childrenByParent.TryGetValue(f.Id, out var children)
                        ? children
                        : new List<Fandom>();
                }

                var top = all
                    .Where(f => f.ParentFandomId == null)
                    .OrderBy(f => f.Id)
                    .ToList();

                snapshot = new FandomTreeSnapshot {
                    All = all,
                    Top = top,
                    ById = byId,
                    ChildrenByParent = childrenByParent
                };

                if (Interlocked.Read(ref _cacheVersion) == versionBeforeQuery) {
                    _cache.Set(CacheKey, snapshot, new MemoryCacheEntryOptions {
                        SlidingExpiration = TimeSpan.FromMinutes(15),
                        AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
                    });
                }

                return snapshot;
            } finally {
                _snapshotLock.Release();
            }
        }

        public async Task<List<Fandom>> GetAllAsync() {
            var snapshot = await GetSnapshotAsync();
            return new List<Fandom>(snapshot.All);
        }

        public async Task<List<Fandom>> GetTopFandomsAsync() {
            var snapshot = await GetSnapshotAsync();
            return new List<Fandom>(snapshot.Top);
        }

        public async Task<List<Fandom>> GetAncestorsAsync(int fandomId) {
            var snapshot = await GetSnapshotAsync();
            var ancestors = new List<Fandom>();
            if (!snapshot.ById.TryGetValue(fandomId, out var current)) {
                return ancestors;
            }

            var parentId = current.ParentFandomId;
            var visited = new HashSet<int> { fandomId };
            while (parentId.HasValue && visited.Add(parentId.Value)) {
                if (!snapshot.ById.TryGetValue(parentId.Value, out var ancestor)) {
                    break;
                }
                ancestors.Insert(0, ancestor);
                parentId = ancestor.ParentFandomId;
            }

            return ancestors;
        }

        public async Task<HashSet<int>> GetDescendantIdsIncludingSelfAsync(int fandomId) {
            var snapshot = await GetSnapshotAsync();
            var result = new HashSet<int> { fandomId };
            var queue = new Queue<int>();
            queue.Enqueue(fandomId);

            while (queue.Count > 0) {
                var currentId = queue.Dequeue();
                if (snapshot.ChildrenByParent.TryGetValue(currentId, out var children)) {
                    foreach (var child in children) {
                        if (result.Add(child.Id)) {
                            queue.Enqueue(child.Id);
                        }
                    }
                }
            }

            return result;
        }

        public void Invalidate() {
            Interlocked.Increment(ref _cacheVersion);
            _cache.Remove(CacheKey);
        }
    }
}
