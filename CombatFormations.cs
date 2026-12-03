using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models.Monsters;

namespace CrookedPenny;

internal static class CombatFormations
{
    [HarmonyPatch]
    private static class SegmentHealth
    {
        private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(
            AccessTools.Method(typeof(DecimillipedeSegment), nameof(DecimillipedeSegment.AfterAddedToRoom)));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.Method(typeof(ICombatState), nameof(ICombatState.GetTeammatesOf)),
                AccessTools.Method(typeof(SegmentHealth), nameof(GetHealthGroup)));

        // The native health allocation requires different even HP totals and only has room for one formation.
        private static IReadOnlyList<Creature> GetHealthGroup(ICombatState state, Creature enemy) =>
            CombatScene.OpeningGroup(enemy) is { } group ? group : state.GetTeammatesOf(enemy);
    }

    [HarmonyPatch(typeof(Queen), nameof(Queen.AfterAddedToRoom))]
    private static class BindQueenToHerAmalgam
    {
        private static readonly Action<Queen, Creature> SetPartner = AccessTools.MethodDelegate<Action<Queen, Creature>>(
            AccessTools.PropertySetter(typeof(Queen), "Amalgam"));
        private static readonly Action<Queen, bool> SetPartnerDead = AccessTools.MethodDelegate<Action<Queen, bool>>(
            AccessTools.PropertySetter(typeof(Queen), "HasAmalgamDied"));

        private static bool Prefix(Queen __instance, ref Task __result)
        {
            if (CombatScene.OpeningGroup(__instance.Creature) is not { } group || group.Exists(enemy => enemy.Monster is TorchHeadAmalgam))
                return true;

            SetPartnerDead(__instance, true);
            __result = Task.CompletedTask;
            return false;
        }

        private static void Postfix(Queen __instance, ref Task __result)
        {
            if (CombatScene.OpeningGroup(__instance.Creature)?.Find(enemy => enemy.Monster is TorchHeadAmalgam) is { } partner)
                __result = Bind(__result, __instance, partner);
        }

        private static async Task Bind(Task native, Queen queen, Creature partner)
        {
            await native;
            SetPartner(queen, partner);
        }
    }

    [HarmonyPatch(typeof(Queen), nameof(Queen.AfterDeath))]
    private static class HandlePartnerDeath
    {
        private static bool Prefix(Queen __instance, Creature creature, ref Task __result)
        {
            if (creature.Monster is not TorchHeadAmalgam || CombatScene.OpeningGroup(__instance.Creature) is not { } group ||
                group.Contains(creature))
                return true;

            __result = Task.CompletedTask;
            return false;
        }
    }
}
