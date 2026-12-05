using System.Collections.Generic;
using System.Threading.Tasks;
using Meguri.Models;

namespace Meguri.Services {
    public interface IFandomCacheService {
        Task<List<Fandom>> GetAllAsync();
        Task<List<Fandom>> GetTopFandomsAsync();
        Task<List<Fandom>> GetAncestorsAsync(int fandomId);
        Task<HashSet<int>> GetDescendantIdsIncludingSelfAsync(int fandomId);
        void Invalidate();
    }
}
