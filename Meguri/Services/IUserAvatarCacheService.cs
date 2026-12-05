using System.Threading.Tasks;

namespace Meguri.Services {
    public interface IUserAvatarCacheService {
        Task<long?> GetAvatarImageIdAsync(string userId);
        void Invalidate(string userId);
    }
}
