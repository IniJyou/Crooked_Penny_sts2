using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace CrookedPenny;

internal sealed class CombatScene(CombatManager manager, CombatRoom room, NCombatRoom view, ulong? host)
{
    private const string SaveKey = "CrookedPenny.CombatMultiplier";
    private static readonly ConditionalWeakTable<CombatRoom, Outcome> Outcomes = new();
    private static readonly ConditionalWeakTable<CombatRoom, CombatScene> Decisions = new();
    private static readonly ConditionalWeakTable<MonsterModel, MonsterModel> SpawnModels = new();
    private static readonly ConditionalWeakTable<Creature, List<Creature>> Groups = new();

    private sealed record Outcome(int Multiplier);

    private readonly ulong? _host = host;
    private Control? _coinArea;
    private Button? _button;
    private int? _requestedMultiplier;
    private bool _enqueued;
    private int _addedEnemies;

    internal static int? Multiplier(AbstractRoom? room) => room is CombatRoom combat && Outcomes.TryGetValue(combat, out var outcome)
        ? outcome.Multiplier : null;

    internal static List<Creature>? OpeningGroup(Creature enemy) => Groups.TryGetValue(enemy, out var group) ? group : null;

    private static CombatScene? Current => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is CombatRoom room &&
        Decisions.TryGetValue(room, out var scene) ? scene : null;

    private void Open()
    {
        if (_host != RunManager.Instance.NetService.NetId || !CoinSettings.CombatMultiplierEnabled ||
            !GodotObject.IsInstanceValid(view) || !view.IsInsideTree() || room.IsPreFinished)
            return;

        _coinArea = new Control
        {
            AnchorLeft = .81f, AnchorRight = .81f, AnchorTop = .12f, AnchorBottom = .12f,
            MouseFilter = Control.MouseFilterEnum.Ignore, ZIndex = 30
        };
        view.AddChild(_coinArea);
        _button = CoinUi.AddFlipButton(_coinArea, CoinScene.Combat);
        _button.Pressed += RequestFlip;
        manager.CombatEnded += Close;
        _coinArea.TreeExiting += () => manager.CombatEnded -= Close;
    }

    private void Close(CombatRoom ended)
    {
        if (ReferenceEquals(room, ended))
            _coinArea?.QueueFree();
    }

    private void RequestFlip()
    {
        if (_requestedMultiplier.HasValue || Multiplier(room).HasValue || room.IsPreFinished ||
            (!manager.IsStarting && !manager.IsInProgress) || manager.IsEnding || !CoinSettings.CombatMultiplierEnabled)
            return;

        _requestedMultiplier = CoinNetwork.RollCombatMultiplier();
        _button!.Disabled = true;
        _button.TooltipText = CoinUi.Text("弯币已排队，等待当前行动或敌方回合结束。", "Flip queued. Waiting for the current action or enemy turn to finish.");
        EnqueueIfReady();
    }

    private void EnqueueIfReady()
    {
        var synchronizer = RunManager.Instance.ActionQueueSynchronizer;
        if (_requestedMultiplier is not { } multiplier || _enqueued || Multiplier(room).HasValue ||
            !manager.IsInProgress || manager.IsEnding || synchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
            return;

        _enqueued = true;
        synchronizer.RequestEnqueue(new FlipAction(_host!.Value, multiplier, this));
    }

    private VBoxContainer AddPanel(out Control panel)
    {
        var anchor = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore, ZIndex = 30 };
        view.AddChild(anchor);
        anchor.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        anchor.OffsetTop = 112;
        anchor.GrowVertical = Control.GrowDirection.End;
        var frame = new PanelContainer();
        CoinUi.StylePanel(frame);
        anchor.AddChild(frame);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 7);
        frame.AddChild(box);
        panel = anchor;
        return box;
    }

    private async Task Apply(int multiplier)
    {
        if (!manager.IsInProgress || manager.IsEnding || Multiplier(room).HasValue)
            return;

        var enemies = room.Enemies.Where(enemy => enemy.IsAlive).ToList();
        if (enemies.Count == 0)
            return;

        Outcomes.Add(room, new Outcome(multiplier));
        if (_button != null)
            CoinUi.ShowResult(_button, multiplier == 0 ? CoinResult.Lost : CoinResult.Won, multiplier);

        var banner = AddPanel(out var toast);
        banner.AddChild(CoinUi.CreateLabel(multiplier > 0
            ? CoinUi.Text($"战斗掷中 ×{multiplier}", $"Combat roll won ×{multiplier}")
            : CoinUi.Text("战斗掷空 · 每人 1 金币", "Combat roll lost · 1 gold per player"), accent: true));
        toast.CreateTween().TweenCallback(Callable.From(toast.QueueFree)).SetDelay(1.6);

        if (multiplier == 0)
            ClearEnemies();
        else if (multiplier > 1)
            await ExpandEnemies(enemies, multiplier);
    }

    private async Task ExpandEnemies(List<Creature> original, int multiplier)
    {
        var state = room.CombatState;
        var reinforcements = new List<Creature>();
        var opening = new List<Creature>(original);
        foreach (var enemy in original)
            Groups.Add(enemy, original);

        for (var group = 1; group < multiplier; group++)
        {
            var formation = new List<Creature>(original.Count);
            foreach (var source in original)
            {
                var model = source.Monster!;
                var fresh = SpawnModels.TryGetValue(model, out var initial)
                    ? (MonsterModel)initial.ClonePreservingMutability() : model.CanonicalInstance.ToMutable();
                var enemy = state.CreateCreature(fresh, CombatSide.Enemy, source.SlotName);
                state.AddCreature(enemy);
                manager.AddCreature(enemy);
                view.AddCreature(enemy);
                formation.Add(enemy);
                Groups.Add(enemy, formation);
                opening.Add(enemy);
                reinforcements.Add(enemy);
                _addedEnemies++;
            }
        }

        PlaceEnemies(opening);
        view.UpdateCreatureNavigation();
        foreach (var enemy in reinforcements)
        {
            await manager.AfterCreatureAdded(enemy);
            enemy.PrepareForNextTurn(state.Players.Select(player => player.Creature), rollNewMove: false);
            await Hook.AfterCreatureAddedToCombat(state, enemy);
        }
    }

    [HarmonyPatch(typeof(CombatState), nameof(CombatState.CreateCreature))]
    private static class CaptureSpawnModels
    {
        private static void Prefix(MonsterModel monster, CombatSide side)
        {
            // Capture the configured model before it acquires a creature and a move state machine.
            if (side == CombatSide.Enemy)
                SpawnModels.GetValue(monster, static model => (MonsterModel)model.ClonePreservingMutability());
        }
    }

    private void PlaceEnemies(List<Creature> enemies)
    {
        var size = view.Size;
        if (size.X <= 0f || size.Y <= 0f)
            size = view.GetViewportRect().Size;
        var area = new Rect2(size * new Vector2(.51f, .26f), size * new Vector2(.46f, .49f));
        var columns = Math.Min(enemies.Count, (int)MathF.Ceiling(MathF.Sqrt(enemies.Count * area.Size.Aspect())));
        var rows = (enemies.Count + columns - 1) / columns;
        var cell = area.Size / new Vector2(columns, rows);

        for (var i = 0; i < enemies.Count; i++)
        {
            var node = view.GetCreatureNode(enemies[i])!;
            var parent = (Control)node.GetParent();
            var transform = parent.GetGlobalTransform().AffineInverse() * view.GetGlobalTransform();
            var cellSize = transform.BasisXform(cell).Abs();
            var bounds = node.Visuals.Bounds;
            var scale = Math.Min(1f, Math.Min(cellSize.X * .80f / Math.Max(bounds.Size.X, 1f),
                cellSize.Y * .70f / Math.Max(bounds.Size.Y, 1f)));
            var column = i % columns;
            var row = i / columns;
            var center = area.Position + new Vector2((column + .5f) * cell.X, (row + .5f) * cell.Y);
            node.Scale = Vector2.One * scale;
            node.Position = transform * center - (bounds.Position + bounds.Size / 2f) * scale;
        }
    }

    [HarmonyPatch(typeof(EncounterModel), nameof(EncounterModel.CalculateGoldProportion))]
    private static class CountExtraEnemiesInEscapeRewards
    {
        private static void Postfix(EncounterModel __instance, CombatState combatState, ref float __result)
        {
            if (combatState.RunState.CurrentRoom is not CombatRoom combat ||
                !Decisions.TryGetValue(combat, out var scene) || scene._addedEnemies == 0 || combatState.EscapedCreatures.Count == 0)
                return;

            var total = Math.Max(__instance.SpawnedEnemies.Count, __instance.MonstersWithSlots.Count) + scene._addedEnemies;
            __result = Math.Max(0f, 1f - (float)combatState.EscapedCreatures.Count / total);
        }
    }

    private void ClearEnemies()
    {
        var state = room.CombatState;
        foreach (var enemy in state.Enemies.ToArray())
        {
            if (view.GetCreatureNode(enemy) is { } node)
            {
                view.RemoveCreatureNode(node);
                node.QueueFree();
            }
            manager.RemoveCreature(enemy);
            state.RemoveCreature(enemy);
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.AfterCombatRoomLoaded))]
    private static class AttachToCombat
    {
        private static void Prefix(CombatManager __instance)
        {
            var run = RunManager.Instance;
            if (run.DebugOnlyGetState()?.CurrentRoom is not CombatRoom { IsPreFinished: false, ShouldCreateCombat: true, ParentEventId: null } combat ||
                combat.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss) ||
                !combat.Encounter.ShouldGiveRewards || combat.Enemies.Count() == 0 || NCombatRoom.Instance is not { } node)
                return;

            if (run.NetService.Type is not (NetGameType.Singleplayer or NetGameType.Host or NetGameType.Client or NetGameType.Replay) ||
                Decisions.TryGetValue(combat, out _))
                return;

            var client = run.NetService as NetClientGameService;
            ulong? hostId = run.NetService.Type == NetGameType.Replay ? null : client?.HostNetId ?? run.NetService.NetId;
            var scene = new CombatScene(__instance, combat, node, hostId);
            Decisions.Add(combat, scene);
            Callable.From(scene.Open).CallDeferred();
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.SetCombatState))]
    private static class SubmitPendingFlip
    {
        private static void Postfix(ActionSynchronizerCombatState combatState)
        {
            if (combatState == ActionSynchronizerCombatState.PlayPhase)
                Current?.EnqueueIfReady();
        }
    }

    [HarmonyPatch(typeof(CombatManager), "IsCombatEnding")]
    private static class EndClearedCombat
    {
        private static void Postfix(CombatManager __instance, object __0, ref bool __result)
        {
            if (!__result && __instance.IsInProgress && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is CombatRoom room &&
                Multiplier(room) == 0 && ReferenceEquals(Traverse.Create(__0).Property("State").GetValue<CombatState>(), room.CombatState))
                __result = true;
        }
    }

    internal sealed class FlipAction(ulong owner, int multiplier, CombatScene? origin = null) : GameAction
    {
        public override ulong OwnerId => owner;
        public override GameActionType ActionType => GameActionType.CombatPlayPhaseOnly;

        public override INetAction ToNetAction() => new NetCombatCoinFlip(multiplier);

        protected override Task ExecuteAction()
        {
            var scene = Current;
            return scene != null && (scene._host == owner || scene._host == null) ? scene.Apply(multiplier) : Task.CompletedTask;
        }

        protected override void CancelAction()
        {
            // Ending a player turn can cancel a queued flip. Keep the same result for the next play phase.
            if (origin != null)
                origin._enqueued = false;
        }
    }

    [HarmonyPatch(typeof(CombatRoom), nameof(CombatRoom.ToSerializable))]
    private static class SaveOutcome
    {
        private static void Postfix(CombatRoom __instance, SerializableRoom __result)
        {
            if (__instance.IsPreFinished && Multiplier(__instance) is { } multiplier)
                __result.EncounterState[SaveKey] = multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [HarmonyPatch(typeof(CombatRoom), nameof(CombatRoom.FromSerializable))]
    private static class LoadOutcome
    {
        private static void Postfix(SerializableRoom serializableRoom, CombatRoom __result)
        {
            if (serializableRoom.IsPreFinished && serializableRoom.EncounterState.TryGetValue(SaveKey, out var value) &&
                int.TryParse(value, out var multiplier) && multiplier is >= 0 and <= CoinRules.MaximumMultiplier)
                Outcomes.Add(__result, new Outcome(multiplier));
        }
    }
}

public struct NetCombatCoinFlip : INetAction
{
    private int _multiplier;

    internal NetCombatCoinFlip(int multiplier) => _multiplier = multiplier;

    public GameAction ToGameAction(Player player) => new CombatScene.FlipAction(player.NetId, _multiplier);
    public void Serialize(PacketWriter writer) => writer.WriteInt(_multiplier, 4);
    public void Deserialize(PacketReader reader) => _multiplier = Math.Clamp(reader.ReadInt(4), 0, CoinRules.MaximumMultiplier);
}
