// Clean-room MIT PS Vita trophy bridge for SUPERHOT (SPHT00001_00, Steam app 322500).
//
// Maps all 24 PlayStation-obtainable GameAchievements.AchievementID entries (1:1 with
// trophies.lock, IDs 1..24; ID 0 is SUPERHOT Platinum, auto-awarded by SceNpTrophy) to
// Radical's native SceNpTrophy icalls (Radical.Trophy.Unlock / Radical.Trophy.Available).
//
// Hooked by recovered/passes/Platform.cs (OfflineAchievements):
//   - SteamSystemAchievements / GOGSystemAchievements.SyncWithLocalState -> SHCompat.VitaTrophies.SyncState
//   - SteamSystemAchievements / GOGSystemAchievements.OnAchievementStateChanged -> SHCompat.VitaTrophies.OnStateChanged
//
// All Radical.Trophy icalls are wrapped in try/catch and gated by Available() so PC runs
// without RADICAL_TROPHIES_TEST=1 and .NET Framework offline tests never throw or spam logs.

using System.Runtime.CompilerServices;
using GameAchievements;

namespace Radical
{
    public static class Trophy
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool Unlock(int trophyId);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool Available();
    }
}

namespace SHCompat
{
    public static class VitaTrophies
    {
        // 1:1 with trophies.lock (ID 0 is SUPERHOT Platinum, awarded automatically by SceNpTrophy).
        // Omitted: ACH_REPLAY_UPLOADED (Killstagram suppressed on Vita) and ACH_HALLOWEEN (seasonal/ps4=0).
        public static int MapAchievementId(AchievementID id)
        {
            switch (id)
            {
                case AchievementID.ACH_KILL_KATANA_100: return 1;
                case AchievementID.ACH_THROW_KATANA_2: return 2;
                case AchievementID.ACH_KILL_PISTOL_100: return 3;
                case AchievementID.ACH_KILL_SHOTGUN_100: return 4;
                case AchievementID.ACH_KILL_RIFLE_100: return 5;
                case AchievementID.ACH_KILL_MELEE_100: return 6;
                case AchievementID.ACH_HEADSHOTS_100: return 7;
                case AchievementID.ACH_KILL_ENDLESS_1001: return 8;
                case AchievementID.ACH_SHOTGUN_SHOT_3: return 9;
                case AchievementID.ACH_BULLET_SHOT: return 10;
                case AchievementID.ACH_BULLET_CUT: return 11;
                case AchievementID.ACH_RIFLE_SHOOT_3: return 12;
                case AchievementID.ACH_JUMP_KILL: return 13;
                case AchievementID.ACH_GET_BACK: return 14;
                case AchievementID.ACH_HALL_OF_FAME: return 15;
                case AchievementID.ACH_ALL_ENDLESS: return 16;
                case AchievementID.ACH_GAME_COMPLETED: return 17;
                case AchievementID.ACH_HACKING_READ: return 18;
                case AchievementID.ACH_SECRETS_FOUND: return 19;
                case AchievementID.ACH_SUBWAY: return 20;
                case AchievementID.ACH_APPS: return 21;
                case AchievementID.ACH_HERCULES: return 22;
                case AchievementID.ACH_RED_STANDARD: return 23;
                case AchievementID.ACH_RED_RT: return 24;
                default: return -1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool AvailableCore()
        {
            return Radical.Trophy.Available();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool UnlockCore(int trophyId)
        {
            return Radical.Trophy.Unlock(trophyId);
        }

        public static bool Available()
        {
            try
            {
                return AvailableCore();
            }
            catch
            {
                return false;
            }
        }

        public static bool Unlock(int trophyId)
        {
            if (trophyId <= 0 || !Available()) return false;
            try
            {
                return UnlockCore(trophyId);
            }
            catch
            {
                return false;
            }
        }

        public static bool Unlock(AchievementID id)
        {
            int trophyId = MapAchievementId(id);
            if (trophyId <= 0) return false;
            return Unlock(trophyId);
        }

        // Hooked into SteamSystemAchievements / GOGSystemAchievements.OnAchievementStateChanged for every live unlock.
        public static void OnStateChanged(AchievementState state, AchievementStateChangeType changeType)
        {
            try
            {
                if (changeType == AchievementStateChangeType.Reset) return;
                if (changeType == AchievementStateChangeType.Achieve || state.Achieved)
                    Unlock(state.ID);
            }
            catch
            {
                // Never break achievement updates if trophy dispatch throws.
            }
        }

        // Hooked into SteamSystemAchievements / GOGSystemAchievements.SyncWithLocalState for save-load catch-up and
        // legacy save migration. Radical's native SceNpTrophy worker deduplicates against
        // sceNpTrophyGetTrophyUnlockState, so already-unlocked Vita trophies do not re-toast.
        public static void SyncState(AchievementState localState)
        {
            try
            {
                if (!localState.Achieved || !Available()) return;
                Unlock(localState.ID);
            }
            catch
            {
                // Never break save loading if trophy sync throws.
            }
        }
    }
}
