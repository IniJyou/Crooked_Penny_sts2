using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace CrookedPenny;

internal static class CombatRewards
{
    private static readonly AccessTools.FieldRef<GoldReward, int> MinGold =
        AccessTools.FieldRefAccess<GoldReward, int>("_min");
    private static readonly AccessTools.FieldRef<GoldReward, int> MaxGold =
        AccessTools.FieldRefAccess<GoldReward, int>("_max");
    private static readonly Func<CardReward, CardCreationOptions> CardOptions =
        AccessTools.MethodDelegate<Func<CardReward, CardCreationOptions>>(
            AccessTools.PropertyGetter(typeof(CardReward), "RerollOptions"));
    private static readonly Func<CardReward, int> CardCount = AccessTools.MethodDelegate<Func<CardReward, int>>(
        AccessTools.PropertyGetter(typeof(CardReward), "OptionCount"));
    private static readonly Func<RewardsSet, Player, AbstractRoom, List<Reward>> GenerateRoomDrops =
        AccessTools.MethodDelegate<Func<RewardsSet, Player, AbstractRoom, List<Reward>>>(
            AccessTools.Method(typeof(RewardsSet), "GenerateRewardsFor"));

    [HarmonyPatch(typeof(RewardsSet), nameof(RewardsSet.WithRewardsFromRoom))]
    private static class SetCombatDrops
    {
        private static bool Prefix(RewardsSet __instance, AbstractRoom room, ref RewardsSet __result)
        {
            if (CombatScene.Multiplier(room) != 0)
                return true;

            __result = __instance.EmptyForRoom(room).WithCustomRewards([new GoldReward(1, __instance.Player)]);
            return false;
        }

        private static void Postfix(RewardsSet __instance, AbstractRoom room)
        {
            if (room is not CombatRoom combat || CombatScene.Multiplier(room) is not { } multiplier || multiplier < 1)
                return;

            var player = __instance.Player;
            combat.ExtraRewards.TryGetValue(player, out var extras);
            var drops = __instance.Rewards.Where(reward => extras?.Contains(reward) != true).ToArray();
            // The final boss normally ends with an empty rewards screen.
            if (drops.Length == 0 && room.RoomType == RoomType.Boss && player.RunState.CurrentActIndex == player.RunState.Acts.Count - 1)
            {
                drops = GenerateRoomDrops(__instance, player, room).ToArray();
                __instance.Rewards.AddRange(drops);
            }

            for (var group = 1; group < multiplier; group++)
            {
                foreach (var reward in drops)
                {
                    var fresh = reward switch
                    {
                        GoldReward gold => (Reward)new GoldReward(MinGold(gold), MaxGold(gold), player),
                        CardReward card => new CardReward(CardOptions(card), CardCount(card), player)
                        {
                            CanReroll = card.CanReroll,
                            CanSkip = card.CanSkip
                        },
                        RelicReward => new RelicReward(player),
                        PotionReward => new PotionReward(player),
                        _ => null
                    };
                    if (fresh != null)
                        __instance.Rewards.Add(fresh);
                }
            }
        }
    }

    [HarmonyPatch(typeof(RewardsSet), nameof(RewardsSet.GenerateWithoutOffering))]
    private static class KeepConsolationGold
    {
        private static bool Prefix(RewardsSet __instance, ref bool ____isGenerated, ref Task __result)
        {
            if (CombatScene.Multiplier(__instance.Room) != 0)
                return true;

            ____isGenerated = true;
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(Hook), nameof(Hook.BeforeCombatRewardOffered))]
    private static class SkipConsolationRewardModifiers
    {
        private static bool Prefix(RewardsSet __0, ref Task __result)
        {
            if (CombatScene.Multiplier(__0.Room) != 0)
                return true;

            __result = Task.CompletedTask;
            return false;
        }
    }
}
